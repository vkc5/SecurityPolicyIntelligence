using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Users;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Users;
using SecurityPolicy.Infrastructure.Persistence;

namespace SecurityPolicy.IntegrationTests.Phase2;

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresServerFixture>
{
    public const string Name = "Isolated PostgreSQL";
}

/// <summary>One disposable PostgreSQL 17 container per test run; each test class gets its own fresh database.</summary>
public sealed class PostgresServerFixture : IAsyncLifetime
{
    private DisposablePostgres? server;

    public async Task InitializeAsync()
    {
        if (DisposablePostgres.IsDockerAvailable() || DisposablePostgres.DockerRequired)
        {
            server = await DisposablePostgres.StartAsync();
        }
    }

    public async Task<string> CreateDatabaseAsync() =>
        await (server ?? throw new InvalidOperationException("Docker is not available.")).CreateDatabaseAsync("spi_" + Guid.NewGuid().ToString("N")[..20]);

    public async Task DisposeAsync()
    {
        if (server is not null)
        {
            await server.DisposeAsync();
        }
    }
}

/// <summary>
/// The real API pipeline against an isolated database, with temporary private storage, isolated data-protection
/// keys and a capturing email sender. The "Testing" environment means developer User Secrets are never loaded.
/// </summary>
public sealed class PortalApiFactory(string connectionString, Action<IWebHostBuilder>? configure = null)
    : WebApplicationFactory<SecurityPolicy.Api.Program>
{
    public string Scratch { get; } = Path.Combine(Path.GetTempPath(), "spi-tests", Guid.NewGuid().ToString("N"));
    public string StorageRoot => Path.Combine(Scratch, "documents");
    public CapturingEmailSender Email { get; } = new();
    public CapturingLoggerProvider Logs { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Database", connectionString);
        builder.UseSetting("App:PublicBaseUrl", "https://localhost:7001");
        builder.UseSetting("DataProtection:KeysPath", Path.Combine(Scratch, "keys"));
        builder.UseSetting("DocumentStorage:RootPath", StorageRoot);
        builder.UseSetting("Email:DiagnosticsEnabled", "true");
        builder.UseSetting("RateLimiting:LoginPermitsPerMinute", "1000");
        builder.UseSetting("RateLimiting:PasswordResetPermitsPer15Minutes", "1000");
        builder.UseSetting("RateLimiting:AccountTokenPermitsPer15Minutes", "1000");
        builder.UseSetting("RateLimiting:MfaPermitsPer5Minutes", "1000");
        builder.UseSetting("RateLimiting:SearchPermitsPerMinute", "1000");
        builder.UseSetting("RateLimiting:DocumentOperationPermitsPerMinute", "1000");
        builder.UseSetting("RateLimiting:EvaluationPermitsPer10Minutes", "1000");
        // Phase 5: evaluation runs are executed explicitly by tests (IEvaluationRunner), not by the background worker.
        builder.UseSetting("Evaluation:WorkerEnabled", "false");
        // Phase 3: the background worker is off unless a test enables it, so earlier tests stay deterministic.
        builder.UseSetting("DocumentProcessing:Enabled", "false");
        builder.UseSetting("DocumentProcessing:PollIntervalSeconds", "1");
        builder.UseSetting("DocumentProcessing:LeaseDurationSeconds", "30");
        configure?.Invoke(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IEmailSender>();
            services.AddSingleton<IEmailSender>(Email);
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(Logs);
        });
    }

    public HttpClient Client(string? token = null)
    {
        HttpClient client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    public async Task MigrateAsync()
    {
        await using AsyncServiceScope scope = Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.MigrateAsync();
    }

    public async Task<T> WithDbAsync<T>(Func<ApplicationDbContext, Task<T>> action)
    {
        await using AsyncServiceScope scope = Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }

    public async Task<BootstrapResult> BootstrapAsync(string email, string password)
    {
        await using AsyncServiceScope scope = Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IAdministratorBootstrapper>()
            .BootstrapAsync(email, password, "Test", "Administrator", CancellationToken.None);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        // Each test database has its own connection pool; close its idle connections so a long run does not exhaust
        // the disposable server's connection limit (53300 "too many clients").
        using (var connection = new Npgsql.NpgsqlConnection(connectionString))
        {
            Npgsql.NpgsqlConnection.ClearPool(connection);
        }

        TestFolders.TryDelete(Scratch);
    }
}

/// <summary>Test double: never contacts a mail server. Records messages so tests can follow emailed links.</summary>
public sealed class CapturingEmailSender : IEmailSender
{
    private readonly ConcurrentQueue<EmailMessage> sent = new();

    public EmailFailureKind? FailWith { get; set; }
    public IReadOnlyCollection<EmailMessage> Sent => sent;

    public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        if (FailWith is { } failure)
        {
            return Task.FromResult(EmailSendResult.Failed(failure, "Simulated SMTP failure for testing."));
        }

        sent.Enqueue(message);
        return Task.FromResult(EmailSendResult.Accepted());
    }

    public async Task<EmailMessage> WaitForAsync(string recipient, string category, TimeSpan? timeout = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (DateTime.UtcNow < deadline)
        {
            EmailMessage? match = sent.LastOrDefault(m => m.Category == category && string.Equals(m.ToAddress, recipient, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"No '{category}' email for {recipient} was captured.");
    }

    public static (Guid UserId, string Token) ParseLink(EmailMessage message)
    {
        Match match = Regex.Match(message.TextBody, @"https://localhost:7001/Account/\w+\?userId=(?<id>[0-9a-f-]{36})&token=(?<token>[^\s]+)");
        Assert.True(match.Success, "The email did not contain an HTTPS action link to the MVC site.");
        return (Guid.Parse(match.Groups["id"].Value), Uri.UnescapeDataString(match.Groups["token"].Value));
    }
}

public static class Api
{
    public const string Password = "Correct-Horse-42!";
    public const string OtherPassword = "Another-Battery-77#";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public static async Task<LoginResponse> LoginAsync(this PortalApiFactory factory, string email, string password = Password)
    {
        using HttpClient client = factory.Client();
        using HttpResponseMessage response = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, password));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<LoginResponse>(Json))!;
    }

    public static async Task<HttpClient> AdminAsync(this PortalApiFactory factory, string email = "admin@example.test")
    {
        await factory.BootstrapAsync(email, Password);
        return factory.Client((await factory.LoginAsync(email)).SessionToken);
    }

    /// <summary>Invites a user through the API and accepts the emailed invitation, returning a signed-in client.</summary>
    public static async Task<(Guid Id, HttpClient Client)> CreateActiveUserAsync(this PortalApiFactory factory, HttpClient admin,
        string email, string role = "Employee")
    {
        using HttpResponseMessage created = await admin.PostAsJsonAsync("/api/v1/users", new CreateUserRequest(email, "Test", "Employee", role));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var (userId, token) = CapturingEmailSender.ParseLink(await factory.Email.WaitForAsync(email, "invitation"));
        using HttpClient anonymous = factory.Client();
        using HttpResponseMessage accepted = await anonymous.PostAsJsonAsync("/api/v1/auth/invitations/accept",
            new AcceptInvitationRequest(userId, token, Password));
        Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
        return (userId, factory.Client((await factory.LoginAsync(email)).SessionToken));
    }

    public static async Task<T> ReadAsync<T>(this HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<T>(Json))!;

    public static async Task<string?> ProblemCodeAsync(this HttpResponseMessage response)
    {
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.TryGetProperty("code", out JsonElement code) ? code.GetString() : null;
    }
}

/// <summary>Fictional sample documents generated in memory.</summary>
public static class SampleFiles
{
    public static byte[] Pdf(string marker = "Fictional security policy", int padTo = 0)
    {
        string body = $"%PDF-1.7\n1 0 obj << /Type /Catalog >> endobj\n% {marker}\ntrailer << /Root 1 0 R >>\n";
        if (padTo > body.Length)
        {
            body += "%" + new string('x', padTo - body.Length) + "\n";
        }

        return Encoding.ASCII.GetBytes(body + "%%EOF\n");
    }

    public static byte[] Docx(bool macroEnabled = false, bool includeDocument = true)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            string main = macroEnabled
                ? "application/vnd.ms-word.document.macroEnabled.main+xml"
                : "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";
            Write(zip, "[Content_Types].xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                $"<Override PartName=\"/word/document.xml\" ContentType=\"{main}\"/></Types>");
            if (includeDocument)
            {
                Write(zip, "word/document.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>Fictional guideline</w:t></w:r></w:p></w:body></w:document>");
            }

            if (macroEnabled)
            {
                Write(zip, "word/vbaProject.bin", "not really a macro");
            }
        }

        return buffer.ToArray();
    }

    public static MultipartFormDataContent Upload(byte[] content, string fileName, string contentType, params (string Name, string Value)[] fields)
    {
        var form = new MultipartFormDataContent();
        foreach (var (name, value) in fields)
        {
            form.Add(new StringContent(value), name);
        }

        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(file, "File", fileName);
        return form;
    }

    private static void Write(ZipArchive zip, string name, string content)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}

/// <summary>Captures every formatted log message so tests can prove that document text never reaches the logs.</summary>
public sealed class CapturingLoggerProvider : Microsoft.Extensions.Logging.ILoggerProvider
{
    private readonly ConcurrentQueue<string> messages = new();

    public IReadOnlyCollection<string> Messages => messages;

    public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Logger(categoryName, messages);

    public void Dispose()
    {
    }

    private sealed class Logger(string category, ConcurrentQueue<string> sink) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            sink.Enqueue($"{logLevel} {category}: {formatter(state, exception)} {exception?.GetType().Name} {exception?.Message}");
    }
}
