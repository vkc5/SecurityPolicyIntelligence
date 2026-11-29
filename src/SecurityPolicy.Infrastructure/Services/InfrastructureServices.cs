using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Identity;
using SecurityPolicy.Infrastructure.Persistence;

namespace SecurityPolicy.Infrastructure.Services;

/// <summary>Writes each audit record through its own short-lived context, independent of the caller's changes.</summary>
internal sealed class AuditStore(IDbContextFactory<ApplicationDbContext> factory) : IAuditStore
{
    public async Task AppendAsync(AuditLog record, CancellationToken cancellationToken)
    {
        await using ApplicationDbContext context = await factory.CreateDbContextAsync(cancellationToken);
        context.AuditLogs.Add(record);
        await context.SaveChangesAsync(cancellationToken);
    }
}

public sealed class DocumentStorageOptions
{
    public const string SectionName = "DocumentStorage";

    /// <summary>Absolute path outside the web root. Defaults to the user's local application data folder.</summary>
    public string RootPath { get; set; } = string.Empty;

    public string ResolveRoot() => string.IsNullOrWhiteSpace(RootPath)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SecurityPolicyIntelligence", "documents")
        : Path.GetFullPath(RootPath);
}

/// <summary>
/// Private file-system storage. Paths are derived only from server-generated 32-hex identifiers, never from
/// client input, so path traversal is impossible. Files are written to a staging area, hashed while copying
/// and moved into place atomically.
/// </summary>
internal sealed class LocalDocumentStorage : IDocumentStorage
{
    private readonly string root;
    private readonly string staging;
    private readonly ILogger<LocalDocumentStorage> logger;

    public LocalDocumentStorage(IOptions<DocumentStorageOptions> options, ILogger<LocalDocumentStorage> logger)
    {
        this.logger = logger;
        root = options.Value.ResolveRoot();
        staging = Path.Combine(root, ".staging");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(staging);
    }

    public async Task<StagedFile> StageAsync(Stream content, long maxBytes, CancellationToken cancellationToken)
    {
        string identifier = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        string path = Path.Combine(staging, identifier + ".upload");
        long total = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            await using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                byte[] buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    total += read;
                    if (total > maxBytes)
                    {
                        throw new FileTooLargeException(maxBytes);
                    }

                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }

            return new StagedFile(identifier, path, total, Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
        catch
        {
            TryDelete(path);
            throw;
        }
    }

    public Task CommitAsync(StagedFile file, CancellationToken cancellationToken)
    {
        string destination = PathFor(file.StoredFileIdentifier);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Move(file.StagingPath, destination, overwrite: false);
        return Task.CompletedTask;
    }

    public Task DiscardAsync(StagedFile file)
    {
        TryDelete(file.StagingPath);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string storedFileIdentifier)
    {
        TryDelete(PathFor(storedFileIdentifier));
        return Task.CompletedTask;
    }

    public Task<Stream?> OpenReadAsync(string storedFileIdentifier, CancellationToken cancellationToken)
    {
        string path = PathFor(storedFileIdentifier);
        return Task.FromResult<Stream?>(File.Exists(path)
            ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan)
            : null);
    }

    private string PathFor(string identifier)
    {
        if (identifier.Length != 32 || !identifier.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
        {
            throw new ArgumentException("Invalid stored file identifier.", nameof(identifier));
        }

        return Path.Combine(root, identifier[..2], identifier + ".bin");
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            logger.LogWarning("A temporary or orphaned document file could not be removed.");
        }
        catch (UnauthorizedAccessException)
        {
            logger.LogWarning("A temporary or orphaned document file could not be removed (access denied).");
        }
    }
}

/// <summary>Bounded in-process queue for notifications whose timing must not reveal information.</summary>
internal sealed class EmailQueue : IEmailQueue
{
    private readonly Channel<EmailMessage> channel = Channel.CreateBounded<EmailMessage>(
        new BoundedChannelOptions(500) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    public ChannelReader<EmailMessage> Reader => channel.Reader;

    public bool TryEnqueue(EmailMessage message) => channel.Writer.TryWrite(message);
}

/// <summary>
/// Delivers queued messages and records the real outcome in the audit log. Queued messages are lost if the
/// process stops before delivery; this is documented as a limitation (no durable outbox yet).
/// </summary>
internal sealed class EmailDispatchWorker(EmailQueue queue, IServiceScopeFactory scopes, ILogger<EmailDispatchWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (EmailMessage message in queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                EmailSendResult result = await scope.ServiceProvider.GetRequiredService<IEmailSender>().SendAsync(message, stoppingToken);
                await scope.ServiceProvider.GetRequiredService<IAuditService>().RecordAsync(AuditActions.EmailDispatched,
                    result.Succeeded ? AuditOutcome.Success : AuditOutcome.Failure, "Email", message.Category,
                    new Dictionary<string, string?>
                    {
                        ["category"] = message.Category,
                        ["status"] = result.Succeeded ? "smtp_accepted" : "failed",
                        ["failure"] = result.Failure?.ToString()
                    }, new AuditActor(null, "system"), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError("Queued {EmailCategory} email could not be processed ({ExceptionType}).",
                    message.Category, exception.GetType().Name);
            }
        }
    }
}

/// <summary>Separate data-protection token provider so invitations can outlive password-reset links.</summary>
public sealed class InvitationTokenProvider(
    IDataProtectionProvider dataProtectionProvider,
    IOptions<InvitationTokenProviderOptions> options,
    ILogger<DataProtectorTokenProvider<ApplicationUser>> logger)
    : DataProtectorTokenProvider<ApplicationUser>(dataProtectionProvider, options, logger);

public sealed class InvitationTokenProviderOptions : DataProtectionTokenProviderOptions
{
    public InvitationTokenProviderOptions()
    {
        Name = "InvitationDataProtectorTokenProvider";
        TokenLifespan = TimeSpan.FromHours(72);
    }
}
