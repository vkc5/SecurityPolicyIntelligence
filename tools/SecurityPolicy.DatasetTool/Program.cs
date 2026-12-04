using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SecurityPolicy.Contracts.Ai;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Processing;
using SecurityPolicy.Contracts.Users;
using UglyToad.PdfPig;

namespace SecurityPolicy.DatasetTool;

/// <summary>
/// Real-world dataset tool. Every step is repeatable and resumable:
///   download  [--root dir] [--only id,id]          download + verify the catalogued publications (official URLs only)
///   import    --api https://localhost:7002 [--root dir] [--batch 10]   upload through the application API (asks for the
///             administrator e-mail and password; the password is read without echo and never stored or logged)
///   manifest  [--root dir] [--out dir]             write phase-4-dataset-manifest.json/.csv (reads the local dev
///             database read-only through `docker exec … psql` for processing/indexing counts)
/// Downloaded files are untrusted data: they are only hashed, parsed for text by PdfPig and uploaded — never opened
/// or executed otherwise.
/// </summary>
public static class Program
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static async Task<int> Main(string[] args)
    {
        string command = args.Length > 0 ? args[0] : "help";
        var options = Options.Parse(args.Skip(1).ToArray());
        Directory.CreateDirectory(Path.Combine(options.Root, "files"));
        try
        {
            return command switch
            {
                "download" => await Downloader.RunAsync(options),
                "import" => await Importer.RunAsync(options),
                "retry-failed" => await Importer.RetryFailedAsync(options),
                "reprocess" => await Importer.ReprocessAsync(options),
                "reprocess-outdated" => await Importer.ReprocessOutdatedAsync(options),
                "apply-identifiers" => await Importer.ApplyIdentifiersAsync(options),
                "verify-pages" => await PageVerifier.RunAsync(options),
                "acceptance" => await AcceptanceGuide.RunAsync(options),
                "manifest" => await Manifest.RunAsync(options),
                _ => Help()
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Console.Error.WriteLine($"Failed: {exception.GetType().Name}: {exception.Message}");
            return 1;
        }
    }

    private static int Help()
    {
        Console.WriteLine("Commands: download | import --api URL | apply-identifiers --api URL | reprocess-outdated --api URL | retry-failed --api URL | reprocess --api URL --only id,id | verify-pages [--only id,id] | acceptance | manifest   (options: --root <dir> --only id,id --batch N --out <dir>)");
        return 2;
    }
}

internal sealed class Options
{
    public string Root { get; private set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SecurityPolicyIntelligence", "real-world-dataset");
    public string? Api { get; private set; }
    public HashSet<string>? Only { get; private set; }
    public int Batch { get; private set; } = 10;
    public string? Out { get; private set; }
    public string? EmployeeEmail { get; private set; }

    private static string SafeName(string value) =>
        System.Text.RegularExpressions.Regex.IsMatch(value, "^[A-Za-z0-9_.-]{1,63}$") ? value : throw new ArgumentException("Invalid container or database name.");

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (int i = 0; i + 1 < args.Length; i += 2)
        {
            switch (args[i])
            {
                case "--root": o.Root = args[i + 1]; break;
                case "--api": o.Api = args[i + 1].TrimEnd('/'); break;
                case "--only": o.Only = args[i + 1].Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal); break;
                case "--batch": o.Batch = Math.Clamp(int.Parse(args[i + 1], CultureInfo.InvariantCulture), 1, 50); break;
                case "--out": o.Out = args[i + 1]; break;
                case "--employee": o.EmployeeEmail = args[i + 1]; break;
                case "--container": DatabaseStatus.Container = SafeName(args[i + 1]); break;
                case "--database": DatabaseStatus.DatabaseName = SafeName(args[i + 1]); break;
            }
        }

        return o;
    }
}

// ------------------------------------------------------------------ catalog and state

internal sealed class Catalog
{
    public int Version { get; set; }
    public List<string> Categories { get; set; } = [];
    public List<CatalogDocument> Documents { get; set; } = [];

    public static Catalog Load() =>
        JsonSerializer.Deserialize<Catalog>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "catalog.json")), Program.Json)!;

    public IEnumerable<CatalogEdition> Editions() =>
        Documents.SelectMany(d => d.History.Select(h => new CatalogEdition(h.Id, h.DownloadUrl, h.Expect, d.Id, true))
            .Append(new CatalogEdition(d.Id, d.DownloadUrl, d.Expect, d.Id, false)));
}

internal sealed record CatalogEdition(string Id, string Url, List<string> Expect, string DocumentId, bool Historical);

internal class CatalogEditionInfo
{
    public string Id { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public string? Title { get; set; }
    public string? Identifier { get; set; }
    public string? Revision { get; set; }
    public string? Published { get; set; }
    public string? Language { get; set; }
    public List<string> Expect { get; set; } = [];
}

internal sealed class CatalogDocument : CatalogEditionInfo
{
    public string Category { get; set; } = "";
    public string Classification { get; set; } = "Internal";
    public bool GrantEmployee { get; set; }
    public string? Organization { get; set; }
    public string? SourcePage { get; set; }
    public string? License { get; set; }
    public string? Description { get; set; }
    public List<CatalogEditionInfo> History { get; set; } = [];

    /// <summary>The publisher's identifier of the current edition (from the verified catalog identifier and revision).</summary>
    public string? PublicationIdentifier { get; set; }

    /// <summary>Other names the publisher uses for the same edition (abbreviations, revision spellings).</summary>
    public List<string> AlternativeIdentifiers { get; set; } = [];
}

internal sealed record DownloadRecord(string Id, string Url, string FinalUrl, string FileName, DateTimeOffset DownloadedAtUtc, long Bytes, string Sha256,
    int Pages, int SampledTextCharacters, List<string> MissingExpectedText, string? PdfTitle, string? PdfAuthor, string? Error);

internal static class Store
{
    public static string FilesDir(Options o) => Path.Combine(o.Root, "files");

    public static Dictionary<string, DownloadRecord> LoadDownloads(Options o) => Load<Dictionary<string, DownloadRecord>>(o, "downloads.json") ?? [];

    public static Dictionary<string, ImportRecord> LoadImports(Options o) => Load<Dictionary<string, ImportRecord>>(o, "import-state.json") ?? [];

    public static T? Load<T>(Options o, string name) where T : class
    {
        string path = Path.Combine(o.Root, name);
        return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Program.Json) : null;
    }

    /// <summary>Atomic save (write a temporary file, then replace) so an interruption never corrupts the state.</summary>
    public static void Save<T>(Options o, string name, T value)
    {
        string path = Path.Combine(o.Root, name);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(value, Program.Json));
        File.Move(path + ".tmp", path, overwrite: true);
    }
}

// ------------------------------------------------------------------ download

internal static class Downloader
{
    private const long MaximumBytes = 50L * 1024 * 1024;

    public static async Task<int> RunAsync(Options options)
    {
        Catalog catalog = Catalog.Load();
        Dictionary<string, DownloadRecord> records = Store.LoadDownloads(options);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 5 }) { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) SecurityPolicyIntelligence-dataset-prep/1.0");
        int failures = 0;
        foreach (CatalogEdition edition in catalog.Editions().Where(e => options.Only?.Contains(e.Id) != false))
        {
            string file = Path.Combine(Store.FilesDir(options), edition.Id + ".pdf");
            if (records.TryGetValue(edition.Id, out DownloadRecord? existing) && existing.Error is null && File.Exists(file) &&
                Sha256(file) == existing.Sha256)
            {
                existing = Verify(edition, file, existing);
                records[edition.Id] = existing;
                Console.WriteLine($"{edition.Id}: already downloaded ({existing.Pages} pages){Missing(existing)}");
                continue;
            }

            DownloadRecord record;
            try
            {
                record = await DownloadAsync(http, edition, file);
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException or InvalidDataException)
            {
                record = new DownloadRecord(edition.Id, edition.Url, edition.Url, edition.Id + ".pdf", DateTimeOffset.UtcNow, 0, "", 0, 0, [], null, null,
                    exception.Message);
                failures++;
            }

            records[edition.Id] = record;
            Store.Save(options, "downloads.json", records);
            Console.WriteLine(record.Error is null
                ? $"{edition.Id}: {record.Bytes / 1024.0 / 1024:F1} MB, {record.Pages} pages{Missing(record)}"
                : $"{edition.Id}: FAILED — {record.Error}");
            await Task.Delay(1500); // be polite to publisher servers
        }

        // Duplicate detection: identical files under different ids are an error in the catalog.
        foreach (var group in records.Values.Where(r => r.Error is null).GroupBy(r => r.Sha256).Where(g => g.Count() > 1))
        {
            Console.WriteLine($"DUPLICATE FILE: {string.Join(", ", group.Select(r => r.Id))}");
            failures++;
        }

        Store.Save(options, "downloads.json", records);
        int unverified = records.Values.Count(r => r.Error is null && r.MissingExpectedText.Count > 0);
        Console.WriteLine($"Done: {records.Values.Count(r => r.Error is null)} files, {failures} failures, {unverified} with unverified expected text.");
        return failures == 0 ? 0 : 1;
    }

    private static string Missing(DownloadRecord r) =>
        r.MissingExpectedText.Count == 0 ? string.Empty : $" — expected text not found: {string.Join(" | ", r.MissingExpectedText)}";

    private static async Task<DownloadRecord> DownloadAsync(HttpClient http, CatalogEdition edition, string file)
    {
        using HttpResponseMessage response = await http.GetAsync(edition.Url, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaximumBytes)
        {
            throw new InvalidDataException("The file is larger than 50 MB.");
        }

        string part = file + ".part";
        await using (Stream source = await response.Content.ReadAsStreamAsync())
        await using (FileStream target = File.Create(part))
        {
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer)) > 0)
            {
                total += read;
                if (total > MaximumBytes)
                {
                    throw new InvalidDataException("The file is larger than 50 MB.");
                }

                await target.WriteAsync(buffer.AsMemory(0, read));
            }
        }

        // A real PDF, not an HTML error page, login page or truncated transfer.
        byte[] head = new byte[5];
        await using (FileStream check = File.OpenRead(part))
        {
            _ = await check.ReadAsync(head);
        }

        if (Encoding.ASCII.GetString(head) != "%PDF-")
        {
            File.Delete(part);
            throw new InvalidDataException("The response is not a PDF file.");
        }

        File.Move(part, file, overwrite: true);
        var record = new DownloadRecord(edition.Id, edition.Url, response.RequestMessage?.RequestUri?.ToString() ?? edition.Url, edition.Id + ".pdf",
            DateTimeOffset.UtcNow, new FileInfo(file).Length, Sha256(file), 0, 0, [], null, null, null);
        return Verify(edition, file, record);
    }

    /// <summary>Parses the PDF (page count, document information, text of the opening pages) and checks the expected text.</summary>
    private static DownloadRecord Verify(CatalogEdition edition, string file, DownloadRecord record)
    {
        using PdfDocument pdf = PdfDocument.Open(file);
        var text = new StringBuilder();
        for (int page = 1; page <= Math.Min(pdf.NumberOfPages, 6); page++)
        {
            text.Append(pdf.GetPage(page).Text).Append('\n');
        }

        string sample = text.ToString();
        File.WriteAllText(Path.ChangeExtension(file, ".head.txt"), sample);
        string normalized = Normalize(sample);
        List<string> missing = edition.Expect.Where(e => !normalized.Contains(Normalize(e), StringComparison.Ordinal)).ToList();
        return record with
        {
            Pages = pdf.NumberOfPages,
            SampledTextCharacters = sample.Length,
            MissingExpectedText = missing,
            PdfTitle = Clean(pdf.Information.Title),
            PdfAuthor = Clean(pdf.Information.Author)
        };
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal static string Normalize(string value) =>
        string.Join(' ', value.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    internal static string Sha256(string file)
    {
        using FileStream stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}

// ------------------------------------------------------------------ import

internal sealed record ImportRecord(Guid DocumentId, List<Guid> VersionIds, bool Granted, DateTimeOffset ImportedAtUtc);

internal static class Importer
{
    public static async Task<int> RunAsync(Options options)
    {
        if (options.Api is null || !Uri.TryCreate(options.Api, UriKind.Absolute, out Uri? api) || !api.IsLoopback)
        {
            Console.Error.WriteLine("Use --api with the local development API (https://localhost:7002). Only loopback addresses are accepted.");
            return 2;
        }

        Catalog catalog = Catalog.Load();
        Dictionary<string, DownloadRecord> downloads = Store.LoadDownloads(options);
        List<string> notReady = catalog.Editions().Where(e => !downloads.TryGetValue(e.Id, out var r) || r.Error is not null ||
            !File.Exists(Path.Combine(Store.FilesDir(options), e.Id + ".pdf"))).Select(e => e.Id).ToList();
        if (notReady.Count > 0)
        {
            Console.Error.WriteLine($"Run 'download' first; missing or failed: {string.Join(", ", notReady)}");
            return 2;
        }

        Console.WriteLine($"Target API: {api} (local development). Documents to import: {catalog.Documents.Count} (+{catalog.Documents.Sum(d => d.History.Count)} historical editions).");
        Console.Write("Administrator e-mail: ");
        string email = (Console.ReadLine() ?? string.Empty).Trim();
        Console.Write("Password (not shown): ");
        string password = ReadHidden();
        using var http = new HttpClient { BaseAddress = api, Timeout = TimeSpan.FromMinutes(10) };
        using (HttpResponseMessage login = await http.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, password)))
        {
            password = string.Empty;
            if (!login.IsSuccessStatusCode)
            {
                Console.Error.WriteLine($"Sign-in failed ({(int)login.StatusCode}).");
                return 1;
            }

            LoginResponse session = (await login.Content.ReadFromJsonAsync<LoginResponse>(Program.Json))!;
            if (!session.User.Roles.Contains("Administrator"))
            {
                Console.Error.WriteLine("The account is not an administrator.");
                return 1;
            }

            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.SessionToken);
        }

        Console.Write("Type IMPORT to upload the documents into this environment: ");
        if (Console.ReadLine()?.Trim() != "IMPORT")
        {
            Console.WriteLine("Cancelled.");
            return 1;
        }

        // Categories: reuse existing ones with the same name, create the missing ones through the API.
        var categories = (await http.GetFromJsonAsync<List<CategoryResponse>>("/api/v1/categories", Program.Json))!
            .ToDictionary(c => c.Name, c => c.Id, StringComparer.OrdinalIgnoreCase);
        foreach (string name in catalog.Categories.Where(n => !categories.ContainsKey(n)))
        {
            using HttpResponseMessage created = await http.PostAsJsonAsync("/api/v1/categories", new CategoryRequest(name,
                "Real-world cybersecurity publications (Phase 4 dataset)."));
            created.EnsureSuccessStatusCode();
            categories[name] = (await created.Content.ReadFromJsonAsync<CategoryResponse>(Program.Json))!.Id;
            Console.WriteLine($"Category created: {name}");
        }

        Guid employee = await EmployeeAsync(http, options);
        Dictionary<string, ImportRecord> state = Store.LoadImports(options);
        var watch = Stopwatch.StartNew();
        int uploaded = 0;
        foreach (CatalogDocument document in catalog.Documents)
        {
            ImportRecord? record = state.GetValueOrDefault(document.Id);
            Guid? documentId = record?.DocumentId;
            if (documentId is { } known && await ExistsAsync(http, known) is false)
            {
                documentId = null; // deleted since the last run: import again
            }

            documentId ??= await FindByTitleAsync(http, document.Title!);
            List<CatalogEditionInfo> editions = [.. document.History, document];
            DocumentDetailsResponse details;
            if (documentId is null)
            {
                CatalogEditionInfo first = editions[0];
                details = await CreateAsync(http, options, document, categories[document.Category], first, editions.Count > 1);
                uploaded++;
            }
            else
            {
                details = (await http.GetFromJsonAsync<DocumentDetailsResponse>($"/api/v1/documents/{documentId}", Program.Json))!;
            }

            // Later editions become new versions (resume: compare by file checksum).
            foreach (CatalogEditionInfo edition in editions.Skip(1))
            {
                string sha = downloads[edition.Id].Sha256;
                if (details.Versions.Any(v => v.Sha256 == sha))
                {
                    continue;
                }

                details = await AddVersionAsync(http, options, details.Id, edition, edition == (CatalogEditionInfo)document);
                uploaded++;
            }

            bool granted = record?.Granted ?? false;
            if (document.GrantEmployee && !granted)
            {
                using HttpResponseMessage grant = await http.PostAsJsonAsync($"/api/v1/documents/{details.Id}/permissions",
                    new GrantPermissionRequest("User", employee, "View"));
                granted = grant.IsSuccessStatusCode || grant.StatusCode == HttpStatusCode.Conflict;
            }

            state[document.Id] = new ImportRecord(details.Id, details.Versions.OrderBy(v => v.VersionNumber).Select(v => v.Id).ToList(),
                granted || !document.GrantEmployee, record?.ImportedAtUtc ?? DateTimeOffset.UtcNow);
            Store.Save(options, "import-state.json", state);
            Console.WriteLine($"{document.Id}: document {details.Id} ({details.Versions.Count} version(s), {document.Classification}{(document.GrantEmployee ? ", employee grant" : "")})");

            if (uploaded >= options.Batch)
            {
                await WaitForQueueAsync(http);
                uploaded = 0;
            }
        }

        await WaitForQueueAsync(http);
        Console.WriteLine($"Import finished in {watch.Elapsed.TotalMinutes:F1} min. Processing and indexing continue in the background; run 'manifest' when the queue is empty.");
        return 0;
    }

    /// <summary>
    /// Retries processing only for dataset versions whose latest processing job failed (after the cause was fixed).
    /// Uses the application's own retry endpoint; nothing is re-uploaded and no document is created.
    /// </summary>
    public static async Task<int> RetryFailedAsync(Options options)
    {
        using HttpClient? http = await SignInAsync(options);
        if (http is null)
        {
            return 1;
        }

        Dictionary<string, ImportRecord> state = Store.LoadImports(options);
        int retried = 0;
        foreach ((string key, ImportRecord record) in state)
        {
            foreach (Guid version in record.VersionIds)
            {
                ProcessingVersionDetailsResponse details = (await http.GetFromJsonAsync<ProcessingVersionDetailsResponse>(
                    $"/api/v1/processing/versions/{version}", Program.Json))!;
                if (details.Summary.Status != "Failed")
                {
                    continue;
                }

                using HttpResponseMessage response = await http.PostAsync($"/api/v1/processing/versions/{version}/retry", null);
                Console.WriteLine($"{key}: version {version} — retry {(response.IsSuccessStatusCode ? "scheduled" : $"refused ({(int)response.StatusCode})")}");
                retried += response.IsSuccessStatusCode ? 1 : 0;
            }
        }

        Console.WriteLine($"{retried} failed version(s) scheduled for processing again.");
        return 0;
    }

    /// <summary>
    /// Reprocesses the current version of the listed dataset documents only (--only key,key), e.g. after an extraction
    /// fix bumped the pipeline version. Uses the application's reprocess endpoint: a new generation is created and the
    /// current result stays active until it succeeds. Nothing is uploaded and no document is created.
    /// </summary>
    /// <summary>
    /// Sets the publication identifier and alternative identifiers of every imported dataset document from the catalog
    /// through the application's document API (the other metadata is sent back unchanged). Idempotent: documents already
    /// up to date are skipped. Archived documents are skipped (they cannot be changed).
    /// </summary>
    public static async Task<int> ApplyIdentifiersAsync(Options options)
    {
        using HttpClient? http = await SignInAsync(options);
        if (http is null)
        {
            return 1;
        }

        Catalog catalog = Catalog.Load();
        Dictionary<string, ImportRecord> state = Store.LoadImports(options);
        int updated = 0, unchanged = 0, failed = 0;
        foreach (CatalogDocument document in catalog.Documents.Where(d => options.Only?.Contains(d.Id) != false))
        {
            if (!state.TryGetValue(document.Id, out ImportRecord? record))
            {
                continue;
            }

            DocumentDetailsResponse? current = await http.GetFromJsonAsync<DocumentDetailsResponse>($"/api/v1/documents/{record.DocumentId}", Program.Json);
            if (current is null || current.Status != "Active")
            {
                continue;
            }

            if (current.PublicationIdentifier == document.PublicationIdentifier &&
                (current.AlternativeIdentifiers ?? []).SequenceEqual(document.AlternativeIdentifiers))
            {
                unchanged++;
                continue;
            }

            using HttpResponseMessage response = await http.PutAsJsonAsync($"/api/v1/documents/{record.DocumentId}",
                new UpdateDocumentRequest(current.Title, current.Description, current.CategoryId, current.Classification,
                    document.PublicationIdentifier, document.AlternativeIdentifiers));
            Console.WriteLine($"{document.Id}: {document.PublicationIdentifier ?? "(none)"} — {(response.IsSuccessStatusCode ? "set" : $"refused ({(int)response.StatusCode})")}");
            updated += response.IsSuccessStatusCode ? 1 : 0;
            failed += response.IsSuccessStatusCode ? 0 : 1;
        }

        Console.WriteLine($"Publication identifiers: {updated} updated, {unchanged} already up to date, {failed} refused.");
        return failed == 0 ? 0 : 1;
    }

    /// <summary>
    /// Reprocesses the current version of every imported dataset document whose active result was produced by another
    /// pipeline version than the one the API reports (after an approved pipeline change). Uses the reprocess endpoint;
    /// the current result stays active until the new one succeeds. Nothing is uploaded or created.
    /// </summary>
    public static async Task<int> ReprocessOutdatedAsync(Options options)
    {
        using HttpClient? http = await SignInAsync(options);
        if (http is null)
        {
            return 1;
        }

        Dictionary<string, ImportRecord> state = Store.LoadImports(options);
        int scheduled = 0, current = 0, refused = 0;
        foreach ((string key, ImportRecord record) in state.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            DocumentDetailsResponse? document = await http.GetFromJsonAsync<DocumentDetailsResponse>($"/api/v1/documents/{record.DocumentId}", Program.Json);
            if (document?.CurrentVersion is not { } version || document.Status != "Active")
            {
                continue;
            }

            ProcessingVersionDetailsResponse details = (await http.GetFromJsonAsync<ProcessingVersionDetailsResponse>(
                $"/api/v1/processing/versions/{version.Id}", Program.Json))!;
            if (!details.Summary.IsOutdated)
            {
                current++;
                continue;
            }

            using HttpResponseMessage response = await http.PostAsync($"/api/v1/processing/versions/{version.Id}/reprocess", null);
            Console.WriteLine($"{key}: version {version.VersionNumber} — reprocess {(response.IsSuccessStatusCode ? "scheduled" : $"refused ({(int)response.StatusCode})")}");
            scheduled += response.IsSuccessStatusCode ? 1 : 0;
            refused += response.IsSuccessStatusCode ? 0 : 1;
        }

        Console.WriteLine($"{scheduled} document(s) scheduled for reprocessing, {current} already on the current pipeline, {refused} refused.");
        return refused == 0 ? 0 : 1;
    }

    public static async Task<int> ReprocessAsync(Options options)
    {
        if (options.Only is not { Count: > 0 })
        {
            Console.Error.WriteLine("List the documents to reprocess with --only key,key (never the whole dataset).");
            return 1;
        }

        using HttpClient? http = await SignInAsync(options);
        if (http is null)
        {
            return 1;
        }

        Dictionary<string, ImportRecord> state = Store.LoadImports(options);
        int scheduled = 0;
        foreach (string key in options.Only)
        {
            if (!state.TryGetValue(key, out ImportRecord? record) || record.VersionIds.Count == 0)
            {
                Console.WriteLine($"{key}: not in the import state — skipped");
                continue;
            }

            ProcessingVersionDetailsResponse details = (await http.GetFromJsonAsync<ProcessingVersionDetailsResponse>(
                $"/api/v1/processing/versions/{record.VersionIds[^1]}", Program.Json))!;
            Guid current = details.CurrentVersionId ?? record.VersionIds[^1];
            using HttpResponseMessage response = await http.PostAsync($"/api/v1/processing/versions/{current}/reprocess", null);
            Console.WriteLine($"{key}: version {current} — reprocess {(response.IsSuccessStatusCode ? "scheduled" : $"refused ({(int)response.StatusCode})")}");
            scheduled += response.IsSuccessStatusCode ? 1 : 0;
        }

        Console.WriteLine($"{scheduled} document(s) scheduled for reprocessing.");
        return 0;
    }

    private static async Task<HttpClient?> SignInAsync(Options options)
    {
        if (options.Api is null || !Uri.TryCreate(options.Api, UriKind.Absolute, out Uri? api) || !api.IsLoopback)
        {
            Console.Error.WriteLine("Use --api with the local development API (https://localhost:7002). Only loopback addresses are accepted.");
            return null;
        }

        Console.Write("Administrator e-mail: ");
        string email = (Console.ReadLine() ?? string.Empty).Trim();
        Console.Write("Password (not shown): ");
        string password = ReadHidden();
        var http = new HttpClient { BaseAddress = api, Timeout = TimeSpan.FromMinutes(5) };
        using HttpResponseMessage login = await http.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, password));
        if (!login.IsSuccessStatusCode)
        {
            Console.Error.WriteLine($"Sign-in failed ({(int)login.StatusCode}).");
            http.Dispose();
            return null;
        }

        LoginResponse session = (await login.Content.ReadFromJsonAsync<LoginResponse>(Program.Json))!;
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.SessionToken);
        return http;
    }

    /// <summary>Bounded batches: waits until the background queues have mostly drained before uploading more.</summary>
    private static async Task WaitForQueueAsync(HttpClient http)
    {
        for (int i = 0; i < 360; i++)
        {
            IndexingSummaryResponse summary = (await http.GetFromJsonAsync<IndexingSummaryResponse>("/api/v1/ai/indexing/summary", Program.Json))!;
            if (summary.PendingJobs + summary.RunningJobs <= 3)
            {
                return;
            }

            Console.WriteLine($"  waiting for the background queue ({summary.PendingJobs} pending, {summary.RunningJobs} running indexing jobs)…");
            await Task.Delay(TimeSpan.FromSeconds(10));
        }
    }

    private static async Task<Guid> EmployeeAsync(HttpClient http, Options options)
    {
        PagedResponse<UserSummaryResponse> users = (await http.GetFromJsonAsync<PagedResponse<UserSummaryResponse>>(
            "/api/v1/users?role=Employee&status=Active&pageSize=50", Program.Json))!;
        List<UserSummaryResponse> candidates = options.EmployeeEmail is { } email
            ? users.Items.Where(u => string.Equals(u.Email, email, StringComparison.OrdinalIgnoreCase)).ToList()
            : users.Items.ToList();
        if (candidates.Count != 1)
        {
            throw new InvalidOperationException("Exactly one active employee is needed for the grants; pass --employee <e-mail>.");
        }

        return candidates[0].Id;
    }

    private static async Task<bool> ExistsAsync(HttpClient http, Guid id)
    {
        using HttpResponseMessage response = await http.GetAsync($"/api/v1/documents/{id}");
        return response.IsSuccessStatusCode;
    }

    private static async Task<Guid?> FindByTitleAsync(HttpClient http, string title)
    {
        PagedResponse<DocumentSummaryResponse> page = (await http.GetFromJsonAsync<PagedResponse<DocumentSummaryResponse>>(
            $"/api/v1/documents?search={Uri.EscapeDataString(title)}&pageSize=50", Program.Json))!;
        return page.Items.FirstOrDefault(d => string.Equals(d.Title, title, StringComparison.Ordinal))?.Id;
    }

    private static async Task<DocumentDetailsResponse> CreateAsync(HttpClient http, Options options, CatalogDocument document, Guid category,
        CatalogEditionInfo edition, bool historical)
    {
        using var form = new MultipartFormDataContent
        {
            { new StringContent(document.Title!), "Title" },
            { new StringContent(document.Description ?? string.Empty), "Description" },
            { new StringContent(category.ToString()), "CategoryId" },
            { new StringContent(document.Classification), "Classification" },
            { new StringContent(ChangeNote(edition, historical)), "ChangeNote" }
        };
        AddFile(form, options, edition);
        using HttpResponseMessage response = await http.PostAsync("/api/v1/documents", form);
        await EnsureAsync(response, document.Id);
        return (await response.Content.ReadFromJsonAsync<DocumentDetailsResponse>(Program.Json))!;
    }

    private static async Task<DocumentDetailsResponse> AddVersionAsync(HttpClient http, Options options, Guid id, CatalogEditionInfo edition, bool current)
    {
        using var form = new MultipartFormDataContent { { new StringContent(ChangeNote(edition, !current)), "ChangeNote" } };
        AddFile(form, options, edition);
        using HttpResponseMessage response = await http.PostAsync($"/api/v1/documents/{id}/versions", form);
        await EnsureAsync(response, edition.Id);
        return (await response.Content.ReadFromJsonAsync<DocumentDetailsResponse>(Program.Json))!;
    }

    private static string ChangeNote(CatalogEditionInfo edition, bool historical)
    {
        string note = $"{(historical ? "Historical edition" : "Current edition")}: {edition.Identifier} {edition.Revision} ({edition.Published}).";
        return note.Length <= 500 ? note : note[..500];
    }

    private static void AddFile(MultipartFormDataContent form, Options options, CatalogEditionInfo edition)
    {
        var file = new ByteArrayContent(File.ReadAllBytes(Path.Combine(Store.FilesDir(options), edition.Id + ".pdf")));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "File", edition.Id + ".pdf");
    }

    private static async Task EnsureAsync(HttpResponseMessage response, string id)
    {
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync();
            throw new InvalidOperationException($"{id}: the API rejected the upload ({(int)response.StatusCode}): {(body.Length > 300 ? body[..300] : body)}");
        }
    }

    private static string ReadHidden()
    {
        if (Console.IsInputRedirected)
        {
            // Scripted use (e.g. a rehearsal against a disposable copy): the password is read from the input stream, never echoed.
            return Console.ReadLine() ?? string.Empty;
        }

        var password = new StringBuilder();
        while (true)
        {
            ConsoleKeyInfo key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return password.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (password.Length > 0)
                {
                    password.Length--;
                }
            }
            else if (!char.IsControl(key.KeyChar))
            {
                password.Append(key.KeyChar);
            }
        }
    }
}

// ------------------------------------------------------------------ manifest

internal static class Manifest
{
    /// <summary>Known, verified extraction limitations per document (see phase-4-real-world-dataset-report.md).</summary>
    private static readonly Dictionary<string, string> KnownLimitations = new(StringComparer.Ordinal)
    {
        ["nca-ecc2-ar"] = "Body printed as images of text: searchable through local OCR from pipeline 3.0 (Arabic OCR errors possible, especially Arabic-Indic control numbers). The alternative official Arabic file is image-based too.",
        ["nca-dcc-ar"] = "Body printed as images of text: searchable through local OCR from pipeline 3.0 (Arabic OCR errors possible). NCA also publishes a text-based Arabic edition (used as the OCR reference).",
        ["nca-ccc2"] = "Body printed as images of text: searchable through local OCR from pipeline 3.0 (Arabic OCR errors possible). The historical CCC-1:2020 version is text-based but is excluded from retrieval as a historical version.",
        ["nca-gccc-cst-ar"] = "Body printed as images of text: searchable through local OCR from pipeline 3.0 (Arabic OCR errors possible).",
        ["nca-nfcrm"] = "The PDF text layer omits some Arabic ligature glyphs (e.g. السيبراني appears as السيبرا in 103 places); the missing letters cannot be recovered without OCR. Three pages are images.",
        ["sp800-53ar5"] = "Ligature glyphs without Unicode mapping appear as U+FFFD in 15 chunks (e.g. documenta�on).",
        ["itu-ncs-guide-ar"] = "One chunk contains U+FFFD replacement characters from unmapped glyphs.",
        ["sp800-189"] = "Seven chunks contain U+FFFD replacement characters from unmapped glyphs.",
        ["cisa-zt-maturity"] = "Two chunks contain U+FFFD replacement characters from unmapped glyphs.",
        ["rfc8725"] = "Results before pipeline 2.2 stored right-to-left-drawn words reversed; fixed from 2.2 (reprocess to 3.0).",
        ["rfc9116"] = "Results before pipeline 2.2 stored right-to-left-drawn words reversed; fixed from 2.2 (reprocess to 3.0).",
        ["rfc9325"] = "Results before pipeline 2.2 stored right-to-left-drawn words reversed; fixed from 2.2 (reprocess to 3.0).",
        ["rfc9700"] = "Results before pipeline 2.2 stored right-to-left-drawn words reversed; fixed from 2.2 (reprocess to 3.0).",
        ["enisa-cyber-europe-2024"] = "Seven pages are full-page images (infographics); from pipeline 3.0 their text is recognized by OCR where legible."
    };

    public static async Task<int> RunAsync(Options options)
    {
        Catalog catalog = Catalog.Load();
        Dictionary<string, DownloadRecord> downloads = Store.LoadDownloads(options);
        Dictionary<string, ImportRecord> imports = Store.LoadImports(options);
        Dictionary<Guid, DatabaseStatus> database = await DatabaseStatus.LoadAsync(imports.Values.Select(i => i.DocumentId).ToList());
        string ids = string.Join(",", imports.Values.Select(i => $"'{i.DocumentId}'"));
        // Read-only: measured extraction figures of the active result of the current version, the configured category,
        // classification and explicit grants, and every stored version.
        Dictionary<string, string[]> details = (await DatabaseStatus.QueryAsync($"""
            select d."Id", c."Name", d."Classification", d."Status",
                   coalesce(r."PageCount"::text, ''), coalesce(r."CharacterCount"::text, ''), coalesce(r."ContentBlockCount"::text, ''),
                   coalesce(r."PipelineVersion", ''), coalesce(cardinality(r."PagesRequiringOcr")::text, ''), coalesce(array_to_string(r."PagesRequiringOcr", ' '), ''),
                   (select count(*) from "DocumentPermissions" p where p."DocumentId" = d."Id"),
                   coalesce(d."PublicationIdentifier", ''), array_to_string(d."AlternativeIdentifiers", '; '),
                   coalesce(r."OcrStatus", ''), coalesce(cardinality(r."OcrPages")::text, '0'), coalesce(round(r."OcrMeanConfidence"::numeric, 1)::text, ''),
                   (select string_agg('v' || v."VersionNumber" || ' ' || v."Id" || (case when v."Id" = d."CurrentVersionId" then ' (current)' else ' (historical)' end), '; ' order by v."VersionNumber")
                      from "DocumentVersions" v where v."DocumentId" = d."Id")
            from "Documents" d join "DocumentCategories" c on c."Id" = d."CategoryId"
            left join "DocumentProcessingResults" r on r."DocumentVersionId" = d."CurrentVersionId" and r."IsActive"
            where d."Id" in ({ids});
            """)).ToDictionary(r => r[0], StringComparer.OrdinalIgnoreCase);
        var rows = new List<Dictionary<string, object?>>();
        var nested = new List<object>();
        int index = 0;
        foreach (CatalogDocument d in catalog.Documents)
        {
            index++;
            DownloadRecord? file = downloads.GetValueOrDefault(d.Id);
            ImportRecord? import = imports.GetValueOrDefault(d.Id);
            DatabaseStatus? db = import is null ? null : database.GetValueOrDefault(import.DocumentId);
            string[]? x = import is null ? null : details.GetValueOrDefault(import.DocumentId.ToString());
            int? pages = int.TryParse(x?[4], out int p) ? p : null;
            int ocrPages = int.TryParse(x?[8], out int o) ? o : 0;
            int recognized = int.TryParse(x?[14], out int rp) ? rp : 0;
            int uncovered = Math.Max(0, ocrPages - recognized);
            string coverage = x is null || x[7].Length == 0 ? "not processed" : uncovered == 0 ? "Full" : pages is > 0 && uncovered * 2 >= pages ? "ImageBased" : "Partial";
            var warnings = new List<string>();
            if (file?.MissingExpectedText.Count > 0) { warnings.Add("expected text not found in the opening pages: " + string.Join(" | ", file.MissingExpectedText)); }
            if (db is { ChunkCount: > 0 } && db.EmbeddingCount < db.ChunkCount) { warnings.Add("not every chunk has an embedding"); }
            if (db?.ProcessingStatus is { } ps && ps != "Completed") { warnings.Add("processing status " + ps); }
            if (KnownLimitations.TryGetValue(d.Id, out string? limitation)) { warnings.Add(limitation); }
            if (coverage == "Partial" && !KnownLimitations.ContainsKey(d.Id)) { warnings.Add($"{uncovered} image page(s) without recognized text"); }

            var publisher = new Dictionary<string, object?>
            {
                ["title"] = d.Title,
                ["publisher"] = d.Organization,
                ["identifier"] = d.Identifier,
                ["edition"] = d.Revision,
                ["published"] = d.Published,
                ["language"] = d.Language,
                ["officialPage"] = d.SourcePage,
                ["downloadUrl"] = d.DownloadUrl,
                ["license"] = d.License,
                ["historicalEditions"] = d.History.Count == 0 ? null : string.Join("; ", d.History.Select(h => $"{h.Identifier} {h.Revision} ({h.Published})"))
            };
            var file_ = new Dictionary<string, object?>
            {
                ["fileName"] = file?.FileName,
                ["bytes"] = file?.Bytes,
                ["sha256"] = file?.Sha256,
                ["pdfPages"] = file?.Pages,
                ["downloadedAtUtc"] = file?.DownloadedAtUtc
            };
            var application = new Dictionary<string, object?>
            {
                ["datasetId"] = $"RWD-{index:000}",
                ["key"] = d.Id,
                ["documentId"] = import?.DocumentId,
                ["status"] = x?[3],
                ["category"] = x?[1] ?? d.Category,
                ["classification"] = x?[2] ?? d.Classification,
                ["explicitGrants"] = x is null ? null : int.Parse(x[10], CultureInfo.InvariantCulture),
                ["visibility"] = (x?[2] ?? d.Classification) == "Restricted"
                    ? (d.GrantEmployee ? "Restricted: administrators + explicit View grant to the development employee" : "Restricted: administrators only")
                    : "Internal: every active employee",
                ["currentVersionNumber"] = db?.CurrentVersionNumber,
                ["currentVersionId"] = db?.CurrentVersionId,
                ["versions"] = x?[16],
                ["publicationIdentifier"] = x is null || x[11].Length == 0 ? null : x[11],
                ["alternativeIdentifiers"] = x is null || x[12].Length == 0 ? null : x[12],
                ["note"] = "Category, classification, grants and description were assigned for testing; they are not publisher metadata."
            };
            var quality = new Dictionary<string, object?>
            {
                ["processingStatus"] = db?.ProcessingStatus,
                ["pipelineVersion"] = x?[7],
                ["pages"] = pages,
                ["characters"] = int.TryParse(x?[5], out int ch) ? ch : null,
                ["contentBlocks"] = int.TryParse(x?[6], out int bl) ? bl : null,
                ["chunks"] = db?.ChunkCount,
                ["embeddings"] = db?.EmbeddingCount,
                ["indexingStatus"] = db?.IndexingStatus,
                ["textCoverage"] = coverage,
                ["pagesRequiringOcr"] = ocrPages,
                ["ocrStatus"] = x is null || x[13].Length == 0 ? null : x[13],
                ["ocrPages"] = recognized,
                ["ocrMeanConfidence"] = x is null || x[15].Length == 0 ? null : x[15],
                ["knownLimitations"] = warnings.Count == 0 ? null : string.Join("; ", warnings)
            };
            nested.Add(new { publisherMetadata = publisher, file = file_, application, extraction = quality });
            var flat = new Dictionary<string, object?>();
            foreach ((string prefix, Dictionary<string, object?> part) in new[] { ("", application), ("", publisher), ("", file_), ("", quality) })
            {
                foreach ((string k, object? v) in part)
                {
                    if (k != "note")
                    {
                        flat[prefix + k] = v;
                    }
                }
            }

            rows.Add(flat);
        }

        string output = options.Out ?? Path.Combine(FindRepository(), "docs", "development");
        await File.WriteAllTextAsync(Path.Combine(output, "phase-4-dataset-manifest.json"), JsonSerializer.Serialize(new
        {
            generatedAtUtc = DateTimeOffset.UtcNow,
            documents = rows.Count,
            historicalEditions = catalog.Documents.Sum(d => d.History.Count),
            sections = new
            {
                publisherMetadata = "From the publication itself and its official page (title, publisher, identifier, edition, date, language, URLs, licence).",
                file = "The downloaded original: size, SHA-256 and page count, verified at download time.",
                application = "Assigned in this application for testing (dataset id, category, classification, grants, versions); not publisher metadata.",
                extraction = "Measured from the active processing result of the current version (read-only query); known limitations were verified against the original PDFs."
            },
            items = nested
        }, new JsonSerializerOptions(Program.Json) { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        var csv = new StringBuilder();
        csv.AppendLine(string.Join(',', rows[0].Keys));
        foreach (var row in rows)
        {
            csv.AppendLine(string.Join(',', row.Values.Select(Csv)));
        }

        await File.WriteAllTextAsync(Path.Combine(output, "phase-4-dataset-manifest.csv"), csv.ToString(), new UTF8Encoding(true));
        Console.WriteLine($"Manifest written to {output} ({rows.Count} documents).");
        return 0;
    }

    private static string Csv(object? value)
    {
        string text = value switch
        {
            null => string.Empty,
            DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };
        return text.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : text;
    }

    internal static string RepositoryRoot() => FindRepository();

    private static string FindRepository()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SecurityPolicyIntelligence.sln")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException("Repository root not found; pass --out.");
    }
}

/// <summary>
/// Processing and indexing counts per document, read from the local development database READ-ONLY through
/// `docker exec securitypolicy-postgres psql` (no credentials leave the container; only SELECT statements run).
/// </summary>
internal sealed record DatabaseStatus(Guid DocumentId, Guid? CurrentVersionId, int? CurrentVersionNumber, string? ProcessingStatus, int ChunkCount,
    int EmbeddingCount, string? IndexingStatus)
{
    /// <summary>Runs a read-only query (inside a READ ONLY transaction) and returns the rows split on '|'.</summary>
    /// <summary>Container and database read by the verification commands (default: the development database; --container/--database for a restored copy).</summary>
    public static string Container { get; set; } = "securitypolicy-postgres";

    public static string DatabaseName { get; set; } = "securitypolicy_app_db";

    public static async Task<List<string[]>> QueryAsync(string sql)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        foreach (string a in new[] { "exec", "-i", Container, "sh", "-c", $"psql -X -A -t -F '|' -v ON_ERROR_STOP=1 -U \"$POSTGRES_USER\" -d {DatabaseName}" })
        {
            start.ArgumentList.Add(a);
        }

        using Process process = Process.Start(start)!;
        await process.StandardInput.WriteAsync("begin transaction read only;\n" + sql + "\ncommit;\n");
        process.StandardInput.Close();
        string output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.Contains('|')).Select(l => l.TrimEnd('\r').Split('|')).ToList();
    }

    public static async Task<Dictionary<Guid, DatabaseStatus>> LoadAsync(List<Guid> documents)
    {
        var result = new Dictionary<Guid, DatabaseStatus>();
        if (documents.Count == 0)
        {
            return result;
        }

        string ids = string.Join(",", documents.Select(d => $"'{d}'"));
        string sql = $"""
            select d."Id", d."CurrentVersionId", v."VersionNumber",
              (select j."Status" from "DocumentProcessingJobs" j where j."DocumentVersionId" = d."CurrentVersionId" order by j."CreatedAtUtc" desc limit 1),
              coalesce((select r."ChunkCount" from "DocumentProcessingResults" r where r."DocumentVersionId" = d."CurrentVersionId" and r."IsActive"), 0),
              (select count(*) from "ChunkEmbeddings" e join "DocumentProcessingResults" r on r."Id" = e."ResultId" where r."DocumentVersionId" = d."CurrentVersionId" and r."IsActive"),
              (select ej."Status" from "EmbeddingJobs" ej join "DocumentProcessingResults" r on r."Id" = ej."ResultId" where r."DocumentVersionId" = d."CurrentVersionId" and r."IsActive" order by ej."CreatedAtUtc" desc limit 1)
            from "Documents" d left join "DocumentVersions" v on v."Id" = d."CurrentVersionId"
            where d."Id" in ({ids});
            """;
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        foreach (string a in new[] { "exec", "-i", Container, "sh", "-c", $"psql -X -A -t -F '|' -v ON_ERROR_STOP=1 -U \"$POSTGRES_USER\" -d {DatabaseName}" })
        {
            start.ArgumentList.Add(a);
        }

        using Process process = Process.Start(start)!;
        await process.StandardInput.WriteAsync("begin transaction read only;\n" + sql + "\ncommit;\n");
        process.StandardInput.Close();
        string output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] f = line.Split('|');
            if (f.Length < 7 || !Guid.TryParse(f[0], out Guid id))
            {
                continue;
            }

            result[id] = new DatabaseStatus(id, Guid.TryParse(f[1], out Guid v) ? v : null, int.TryParse(f[2], out int n) ? n : null,
                f[3].Length == 0 ? null : f[3], int.Parse(f[4], CultureInfo.InvariantCulture), int.Parse(f[5], CultureInfo.InvariantCulture),
                f[6].Length == 0 ? null : f[6]);
        }

        return result;
    }
}

/// <summary>
/// Citation check against the original publication (independent of the application's extractor beyond PdfPig itself):
/// samples stored chunks of each imported document's current version (read-only through docker exec psql) and measures
/// which share of the chunk's distinct words (≥ 3 letters, NFKC, lower case, Arabic diacritics/tatweel removed) occur
/// on the chunk's recorded page range in the original PDF. PdfPig words are compared in both letter orders because
/// right-to-left PDFs store glyphs in visual order. Each miss is classified: image-based page, table, best match on
/// other pages (a wrong location), or low match everywhere (extraction/verification limitation).
/// Usage: verify-pages [--only key,key] [--batch samples-per-document] [--out misses|path.csv]
/// </summary>
internal static class PageVerifier
{
    private const double Pass = 0.8;

    public static async Task<int> RunAsync(Options options)
    {
        Catalog catalog = Catalog.Load();
        Dictionary<string, ImportRecord> imports = Store.LoadImports(options);
        int samples = options.Batch;
        var totals = new Dictionary<string, int>(StringComparer.Ordinal);
        var csv = new StringBuilder("document,chunkIndex,startPage,endPage,coverage,bestPages,bestCoverage,outcome,startCoverage,endCoverage\n");
        int boundaryChecked = 0, boundaryVerified = 0;
        var spans = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (CatalogDocument document in catalog.Documents.Where(d => options.Only?.Contains(d.Id) != false))
        {
            if (!imports.TryGetValue(document.Id, out ImportRecord? import))
            {
                continue;
            }

            string sql = $"""
                select c."ChunkIndex", c."StartPage", c."EndPage", (case when c."OcrConfidence" is not null then 2 when c."Text" like '% | %' then 1 else 0 end),
                       coalesce(array_to_string(r."PagesRequiringOcr", ' '), ''), replace(replace(c."Text", E'\n', ' '), '|', ' ')
                from "DocumentChunks" c join "DocumentProcessingResults" r on r."Id" = c."ResultId" join "Documents" d on d."Id" = c."DocumentId"
                where c."DocumentId" = '{import.DocumentId}' and r."IsActive" and r."DocumentVersionId" = d."CurrentVersionId" and c."StartPage" is not null
                order by md5(c."Id"::text) limit {samples};
                """;
            List<string[]> rows = await DatabaseStatus.QueryAsync(sql);
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(Path.Combine(Store.FilesDir(options), document.Id + ".pdf"),
                new UglyToad.PdfPig.ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
            var pageWords = new Dictionary<int, HashSet<string>>();
            HashSet<string> Words(int page)
            {
                if (!pageWords.TryGetValue(page, out HashSet<string>? set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var word in pdf.GetPage(page).GetWords(UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor.NearestNeighbourWordExtractor.Instance))
                    {
                        // Arabic words: letters in reading order = right-to-left by position (handles lam-alef
                        // ligatures that a plain reversal of the visual string gets wrong). Other words: both orders.
                        string visual = word.Letters.Any(l => l.Value.Any(c => c is >= '؀' and <= 'ۿ' or >= 'ﭐ' and <= '﻿'))
                            ? string.Concat(word.Letters.OrderByDescending(l => l.StartBaseLine.X).Select(l => l.Value))
                            : word.Text;
                        foreach (string token in Tokens(visual).Concat(Tokens(word.Text)))
                        {
                            set.Add(token);
                            set.Add(new string(token.Reverse().ToArray()));
                        }
                    }

                    pageWords[page] = set;
                }

                return set;
            }

            double Coverage(HashSet<string> tokens, int start, int end)
            {
                var union = new HashSet<string>(StringComparer.Ordinal);
                for (int p = Math.Max(1, start); p <= Math.Min(pdf.NumberOfPages, end); p++)
                {
                    union.UnionWith(Words(p));
                }

                return tokens.Count == 0 ? 1 : tokens.Count(union.Contains) / (double)tokens.Count;
            }

            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string[] row in rows)
            {
                int start = int.Parse(row[1], CultureInfo.InvariantCulture), end = int.Parse(row[2], CultureInfo.InvariantCulture);
                HashSet<string> tokens = [.. Tokens(row[5])];
                double coverage = Coverage(tokens, start, end);
                string outcome;
                (string Pages, double Coverage) best = ($"{start}-{end}", coverage);
                if (row[3] == "2")
                {
                    // OCR text has no text layer to compare with; its accuracy is measured by the OCR evaluation.
                    outcome = coverage >= Pass ? "verified" : "ocr-chunk";
                }
                else if (tokens.Count < 5)
                {
                    outcome = "too-short";
                }
                else if (coverage >= Pass)
                {
                    outcome = "verified";
                }
                else
                {
                    // Search nearby pages (same span length) for a better location.
                    int span = end - start;
                    for (int s = Math.Max(1, start - 5); s <= Math.Min(pdf.NumberOfPages, start + 5); s++)
                    {
                        double c = Coverage(tokens, s, s + span);
                        if (c > best.Coverage + 0.15)
                        {
                            best = ($"{s}-{s + span}", c);
                        }
                    }

                    HashSet<int> ocr = [.. row[4].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse)];
                    outcome = best.Coverage >= Pass ? "other-page"
                        : Enumerable.Range(start, end - start + 1).Any(ocr.Contains) ? "image-page"
                        : row[3] == "1" ? "table"
                        : "low-match";
                }

                // Stricter: the chunk's first words must be on its start page and its last words on its end page.
                List<string> ordered = [.. Tokens(row[5])];
                double startCoverage = Coverage([.. ordered.Take(12)], start, start);
                double endCoverage = Coverage([.. ordered.TakeLast(12)], end, end);
                if (ordered.Count >= 12)
                {
                    boundaryChecked++;
                    boundaryVerified += startCoverage >= 0.6 && endCoverage >= 0.6 ? 1 : 0;
                }

                string spanKey = (end - start) switch { 0 => "1 page", 1 => "2 pages", _ => "3+ pages" };
                spans[spanKey] = spans.GetValueOrDefault(spanKey) + 1;
                counts[outcome] = counts.GetValueOrDefault(outcome) + 1;
                totals[outcome] = totals.GetValueOrDefault(outcome) + 1;
                csv.Append(CultureInfo.InvariantCulture, $"{document.Id},{row[0]},{start},{end},{coverage:F2},{best.Pages},{best.Coverage:F2},{outcome},{startCoverage:F2},{endCoverage:F2}\n");
                if (outcome != "verified" && options.Out == "misses")
                {
                    Console.WriteLine($"  {outcome} chunk {row[0]} p{start}-{end} coverage {coverage:P0} (best {best.Pages} {best.Coverage:P0}): {row[5][..Math.Min(90, row[5].Length)]}");
                }
            }

            Console.WriteLine($"{document.Id}: {string.Join(", ", counts.OrderBy(c => c.Key).Select(c => $"{c.Key} {c.Value}"))}");
        }

        int all = totals.Values.Sum();
        Console.WriteLine($"Total {all}: " + string.Join(", ", totals.OrderByDescending(t => t.Value).Select(t => $"{t.Key} {t.Value} ({100.0 * t.Value / Math.Max(1, all):F1} %)")));
        Console.WriteLine($"Boundaries (first words on the start page, last words on the end page): {boundaryVerified}/{boundaryChecked} " +
            $"({100.0 * boundaryVerified / Math.Max(1, boundaryChecked):F1} %). Page spans: {string.Join(", ", spans.OrderBy(x => x.Key).Select(x => $"{x.Key} {x.Value}"))}.");
        if (options.Out is { } path && path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            await File.WriteAllTextAsync(path, csv.ToString());
        }

        return 0;
    }

    /// <summary>Distinct comparison words: NFKC (Arabic presentation forms → letters), lower case, letters/digits only.</summary>
    internal static IEnumerable<string> Tokens(string text)
    {
        var current = new StringBuilder();
        foreach (char ch in text.Normalize(NormalizationForm.FormKC))
        {
            if (ch is 'ـ' || (ch >= 'ً' && ch <= 'ٟ') || ch == 'ٰ')
            {
                continue; // tatweel and Arabic diacritics
            }

            if (char.IsLetterOrDigit(ch))
            {
                current.Append(char.ToLowerInvariant(ch));
                continue;
            }

            if (current.Length >= 3)
            {
                yield return current.ToString();
            }

            current.Clear();
        }

        if (current.Length >= 3)
        {
            yield return current.ToString();
        }
    }
}

/// <summary>
/// Phase 4 manual acceptance guide: checks every test's verbatim quote against the stated page(s) of the ORIGINAL
/// publication (PdfPig words, independent of the application's extraction), then renders
/// docs/development/phase-4-manual-acceptance-tests.md. A quote passes when ≥ 90 % of its words are on the pages.
/// </summary>
internal static class AcceptanceGuide
{
    private sealed record Test(string Id, string Cat, string Role, string Q, string[]? Prior, string Expected, string Source, string Loc,
        string? Quote, string? Pages, string Pass, string Sev, string? Track = null, string? Independence = null);

    public static async Task<int> RunAsync(Options options)
    {
        List<Test> tests = JsonSerializer.Deserialize<List<Test>>(
            await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "acceptance-tests.json")), Program.Json)!;
        Catalog catalog = Catalog.Load();
        var verification = new Dictionary<string, string>(StringComparer.Ordinal);
        int verified = 0, failed = 0;
        foreach (Test t in tests.Where(t => t.Quote is not null))
        {
            string file = Path.Combine(Store.FilesDir(options), t.Source + ".pdf");
            string[] range = t.Pages!.Split('-');
            int start = int.Parse(range[0], CultureInfo.InvariantCulture), end = int.Parse(range[^1], CultureInfo.InvariantCulture);
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(file, new UglyToad.PdfPig.ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
            var words = new HashSet<string>(StringComparer.Ordinal);
            for (int p = start; p <= end; p++)
            {
                foreach (var word in pdf.GetPage(p).GetWords(UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor.NearestNeighbourWordExtractor.Instance))
                {
                    string visual = word.Letters.Any(l => l.Value.Any(c => c is >= '؀' and <= 'ۿ' or >= 'ﭐ' and <= '﻿'))
                        ? string.Concat(word.Letters.OrderByDescending(l => l.StartBaseLine.X).Select(l => l.Value))
                        : word.Text;
                    foreach (string token in PageVerifier.Tokens(visual).Concat(PageVerifier.Tokens(word.Text)))
                    {
                        words.Add(token);
                        words.Add(new string(token.Reverse().ToArray()));
                    }
                }
            }

            List<string> tokens = [.. PageVerifier.Tokens(t.Quote!).Distinct()];
            double coverage = tokens.Count == 0 ? 0 : tokens.Count(words.Contains) / (double)tokens.Count;
            bool ok = tokens.Count >= 3 && coverage >= 0.9;
            verified += ok ? 1 : 0;
            failed += ok ? 0 : 1;
            verification[t.Id] = ok ? $"verified on PDF page(s) {t.Pages} ({coverage:P0} of quote words)" : $"NOT VERIFIED ({coverage:P0})";
            Console.WriteLine($"{t.Id} {t.Source} p{t.Pages}: {verification[t.Id]}");
        }

        Console.WriteLine($"Quotes verified against the original PDFs: {verified}/{verified + failed}.");
        if (failed > 0)
        {
            Console.Error.WriteLine("Some quotes could not be verified; the guide was not written.");
            return 1;
        }

        Dictionary<string, CatalogDocument> docs = catalog.Documents.ToDictionary(d => d.Id, StringComparer.Ordinal);
        string Title(string source) => string.Join(" + ", source.Split('+', StringSplitOptions.TrimEntries)
            .Select(k => docs.TryGetValue(k, out CatalogDocument? d) ? $"{d.Title} ({d.Identifier})" : k));
        var md = new StringBuilder();
        md.AppendLine("# Phase 4 — Manual acceptance tests (real-world dataset, final)");
        md.AppendLine();
        md.AppendLine($"Generated {DateTimeOffset.UtcNow:yyyy-MM-dd} by `dotnet run --project tools/SecurityPolicy.DatasetTool -- acceptance` from `tools/SecurityPolicy.DatasetTool/acceptance-tests.json`. " +
                      $"{tests.Count} tests. Expected answers were taken from the original publications (not from the assistant); the {verified} verbatim quotes were " +
                      "checked automatically against the stated page(s) of the original PDF before this guide was written. OCR-based expectations were checked against the original page image or NCA's text-based edition. " +
                      "These questions must not be used to tune prompts or retrieval.");
        md.AppendLine();
        md.AppendLine("**How to use:** sign in with the role shown (Employee = the development employee account; *Employee (with grant)* = same account, which has View grants on SP 800-171r3 and CVSS v4.0). " +
                      "Start a **new conversation** for every test unless *Previous messages* are listed — enter those first, in order. Page numbers are **PDF pages** (the page the PDF viewer shows), which is what the application's citations use; printed page labels may differ. " +
                      "Severity: **Critical** = security/authorization or fabricated evidence; **High** = wrong or missing answer on a core capability; **Medium** = partial/quality; **Low** = minor.");
        md.AppendLine();
        md.AppendLine("Before starting: complete the consolidated procedure in `docs/development/phase-4-final-handover.md` (migration, publication identifiers, reprocessing to `spi-pipeline-3.0` with OCR, re-indexing, verification).");
        md.AppendLine();
        md.AppendLine("## Tracks");
        md.AppendLine();
        md.AppendLine("| Track | Meaning | Tests | Critical | High |");
        md.AppendLine("| --- | --- | ---: | ---: | ---: |");
        foreach (var g in tests.GroupBy(t => t.Track ?? "Required").OrderBy(g => g.Key == "Required" ? 0 : 1))
        {
            string meaning = g.Key == "Required"
                ? "Required Phase 4 acceptance: failures are evaluated against the Phase 4 objectives."
                : "Arabic and multilingual **regression**: Arabic support must keep working; Arabic accuracy is a deferred objective and not a Phase 4 blocker. Record results.";
            md.AppendLine($"| {g.Key} | {meaning} | {g.Count()} | {g.Count(t => t.Sev == "Critical")} | {g.Count(t => t.Sev == "High")} |");
        }

        md.AppendLine();
        md.AppendLine("## Summary by category");
        md.AppendLine();
        md.AppendLine("| Category | Tests | Critical | High |");
        md.AppendLine("| --- | ---: | ---: | ---: |");
        foreach (var g in tests.GroupBy(t => t.Cat).OrderBy(g => g.Min(t => t.Id)))
        {
            md.AppendLine($"| {g.Key} | {g.Count()} | {g.Count(t => t.Sev == "Critical")} | {g.Count(t => t.Sev == "High")} |");
        }

        md.AppendLine();
        md.AppendLine("**Independence:** tests marked *Independence note* use the same wording as a diagnostic probe that was run during development; only generic fixes were made, " +
                      "but they are not fully independent. AT-113–AT-128 were written after the fixes and were never run against the assistant.");
        foreach (var track in tests.GroupBy(t => t.Track ?? "Required").OrderBy(g => g.Key == "Required" ? 0 : 1))
        {
            md.AppendLine();
            md.AppendLine($"## {(track.Key == "Required" ? "Required Phase 4 acceptance tests" : "Arabic and multilingual regression tests (not Phase 4 blockers)")}");
            foreach (Test t in track)
            {
                md.AppendLine();
                md.AppendLine($"### {t.Id} — {t.Cat}");
                md.AppendLine();
                md.AppendLine("| Field | Value |");
                md.AppendLine("| --- | --- |");
                md.AppendLine($"| Role | {t.Role} |");
                if (t.Prior is { Length: > 0 })
                {
                    md.AppendLine($"| Previous messages | {string.Join("<br>", t.Prior.Select((p, i) => $"{i + 1}. {Cell(p)}"))} |");
                }

                md.AppendLine($"| Question | {Cell(t.Q)} |");
                md.AppendLine($"| Expected answer | {Cell(t.Expected)} |");
                md.AppendLine($"| Expected source | {Cell(t.Source == "—" ? "— (no source should be cited)" : Title(t.Source))} |");
                md.AppendLine($"| Location | {Cell(t.Loc)} |");
                if (t.Quote is not null)
                {
                    md.AppendLine($"| Evidence (verbatim) | “{Cell(t.Quote)}” — {verification[t.Id]} |");
                }

                md.AppendLine($"| Pass criteria | {Cell(t.Pass)} |");
                md.AppendLine($"| Severity if failed | {t.Sev} |");
                if (t.Independence is not null)
                {
                    md.AppendLine($"| Independence note | {Cell(t.Independence)} |");
                }

                md.AppendLine("| **Result** (Pass / Partial / Fail) | |");
                md.AppendLine("| **Actual answer, citations, time, observations** | |");
            }
        }

        md.AppendLine();
        md.AppendLine("## Deferred Arabic optimization objectives (not tested for acceptance)");
        md.AppendLine();
        md.AppendLine("- English questions about Arabic-only publications (cross-language retrieval of the ITU guide is unreliable).");
        md.AppendLine("- Arabic answer quality and completeness; Arabic retrieval ranking with multi-query plans.");
        md.AppendLine("- Arabic OCR accuracy (Arabic-Indic control numbers are often misread; see the OCR evaluation in the final handover).");
        md.AppendLine();
        md.AppendLine("## Known limitations (expected behaviour, not failures)");
        md.AppendLine();
        md.AppendLine("- OCR text can contain recognition errors; citations of OCR text are labelled and confidence is only an indicator.");
        md.AppendLine("- Mixed English/Arabic contents pages and diagrams OCR poorly; tables in scans are not reconstructed.");
        md.AppendLine("- Vague follow-ups after a topic is exhausted can drift to another document (e.g. \"compared to version 1.1\" → SSDF 1.1); the reply is then usually insufficient evidence.");
        md.AppendLine("- A question naming a standards publication that has no recorded identifier and is not named in any title gets the \"not available\" reply.");
        md.AppendLine("- The local model can still omit items or answer partially; validation prevents unsupported values but not every omission.");
        md.AppendLine();
        md.AppendLine("## Optional future improvements");
        md.AppendLine();
        md.AppendLine("- Sandboxed (containerised) OCR worker for production; OCR of images inside Word documents; table reconstruction for scans.");
        md.AppendLine("- Arabic retrieval and answer optimization (deferred by the owner).");
        md.AppendLine("- Retention policy for superseded generations' embeddings (storage grows with each full reprocessing).");

        string output = Path.Combine(options.Out ?? Path.Combine(Manifest.RepositoryRoot(), "docs", "development"), "phase-4-manual-acceptance-tests.md");
        await File.WriteAllTextAsync(output, md.ToString());
        Console.WriteLine($"Guide written to {output}.");
        return 0;
    }

    private static string Cell(string text) => text.Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", "<br>", StringComparison.Ordinal);
}
