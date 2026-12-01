using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Domain.Audit;

namespace SecurityPolicy.Infrastructure.Processing;

/// <summary>
/// Background host for document processing. It polls PostgreSQL (or wakes early on an in-process signal), recovers
/// jobs whose lease expired, and runs up to MaximumConcurrentJobs jobs at once, each in its own DI scope with a
/// lease heartbeat. On shutdown running jobs are cancelled and handed back to the queue without using an attempt;
/// if the process dies instead, lease expiry returns them to the queue. The queue (not this class) is the source
/// of truth, so pending jobs survive restarts and remain queued while the worker is disabled.
/// </summary>
public sealed class DocumentProcessingWorker(
    IServiceScopeFactory scopes,
    IProcessingSignal signal,
    IOptions<DocumentProcessingOptions> options,
    TimeProvider clock,
    ILogger<DocumentProcessingWorker> logger) : BackgroundService
{
    private static readonly AuditActor System = new(null, "system");
    private readonly string workerIdentifier =
        $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid().ToString("N")[..8]}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DocumentProcessingOptions settings = options.Value;
        if (!settings.Enabled)
        {
            logger.LogInformation("Document processing worker is disabled (DocumentProcessing:Enabled=false); pending jobs stay queued.");
            return;
        }

        logger.LogInformation("Document processing worker {WorkerIdentifier} started (concurrency {Concurrency}, poll {PollSeconds}s).",
            workerIdentifier, settings.MaximumConcurrentJobs, settings.PollIntervalSeconds);
        using var slots = new SemaphoreSlim(settings.MaximumConcurrentJobs, settings.MaximumConcurrentJobs);
        var running = new List<Task>();
        DateTimeOffset nextRecovery = DateTimeOffset.MinValue;
        int consecutiveFailures = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (clock.GetUtcNow() >= nextRecovery)
                {
                    await RecoverAsync(stoppingToken);
                    nextRecovery = clock.GetUtcNow() + TimeSpan.FromSeconds(Math.Clamp(settings.LeaseDurationSeconds / 2, 5, 30));
                }

                while (await slots.WaitAsync(0, stoppingToken))
                {
                    ClaimedJob? job;
                    try
                    {
                        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                        job = await scope.ServiceProvider.GetRequiredService<IProcessingJobQueue>().ClaimNextAsync(workerIdentifier, stoppingToken);
                    }
                    catch
                    {
                        slots.Release();
                        throw;
                    }

                    if (job is null)
                    {
                        slots.Release();
                        break;
                    }

                    running.Add(RunAsync(job, slots, stoppingToken));
                }

                running.RemoveAll(t => t.IsCompleted);
                consecutiveFailures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // Typically the database is unavailable or not yet migrated. Back off; never spin.
                consecutiveFailures++;
                TimeSpan delay = TimeSpan.FromSeconds(Math.Min(60, settings.PollIntervalSeconds * Math.Pow(2, Math.Min(consecutiveFailures, 6))));
                logger.LogWarning("Document processing poll failed ({ExceptionType}); retrying in {DelaySeconds}s.",
                    exception.GetType().Name, (int)delay.TotalSeconds);
                await DelayAsync(delay, stoppingToken);
                continue;
            }

            try
            {
                await signal.WaitAsync(settings.PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        await Task.WhenAll(running);
        logger.LogInformation("Document processing worker {WorkerIdentifier} stopped.", workerIdentifier);
    }

    private async Task RunAsync(ClaimedJob job, SemaphoreSlim slots, CancellationToken stoppingToken)
    {
        using var jobCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var leaseLost = new StrongBox<bool>();
        Task heartbeat = HeartbeatAsync(job, jobCancellation, leaseLost);
        try
        {
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            ProcessingOutcome outcome = await scope.ServiceProvider.GetRequiredService<IDocumentProcessor>()
                .ProcessAsync(job, jobCancellation.Token);
            logger.LogDebug("Processing job {ProcessingJobId} finished with {Outcome}.", job.JobId, outcome);
        }
        catch (OperationCanceledException) when (jobCancellation.IsCancellationRequested)
        {
            if (!leaseLost.Value && stoppingToken.IsCancellationRequested)
            {
                await ReleaseAsync(job);
            }
        }
        catch (Exception exception)
        {
            // The lease expires and recovery returns the job to the queue.
            logger.LogError("Processing job {ProcessingJobId} crashed ({ExceptionType}).", job.JobId, exception.GetType().Name);
        }
        finally
        {
            await jobCancellation.CancelAsync();
            await heartbeat;
            slots.Release();
            signal.Notify(); // a slot is free: look for the next job immediately
        }
    }

    private async Task HeartbeatAsync(ClaimedJob job, CancellationTokenSource jobCancellation, StrongBox<bool> leaseLost)
    {
        TimeSpan interval = TimeSpan.FromSeconds(Math.Max(5, options.Value.LeaseDurationSeconds / 3));
        try
        {
            while (true)
            {
                await Task.Delay(interval, clock, jobCancellation.Token);
                try
                {
                    await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                    if (!await scope.ServiceProvider.GetRequiredService<IProcessingJobQueue>().RenewLeaseAsync(job.JobId, job.LeaseToken, jobCancellation.Token))
                    {
                        leaseLost.Value = true;
                        logger.LogWarning("Processing job {ProcessingJobId} lost its lease; stopping work on it.", job.JobId);
                        await jobCancellation.CancelAsync();
                        return;
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning("Lease renewal for job {ProcessingJobId} failed ({ExceptionType}).", job.JobId, exception.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Job finished or shutdown.
        }
    }

    private async Task ReleaseAsync(ClaimedJob job)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IProcessingJobQueue>().ReleaseAsync(job.JobId, job.LeaseToken, timeout.Token);
            logger.LogInformation("Processing job {ProcessingJobId} was returned to the queue during shutdown.", job.JobId);
        }
        catch (Exception exception)
        {
            logger.LogWarning("Processing job {ProcessingJobId} could not be released ({ExceptionType}); lease expiry will recover it.",
                job.JobId, exception.GetType().Name);
        }
    }

    private async Task RecoverAsync(CancellationToken stoppingToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        IReadOnlyList<RecoveredJob> recovered = await scope.ServiceProvider.GetRequiredService<IProcessingJobQueue>().RecoverAbandonedAsync(stoppingToken);
        if (recovered.Count == 0)
        {
            return;
        }

        IAuditService audit = scope.ServiceProvider.GetRequiredService<IAuditService>();
        foreach (RecoveredJob job in recovered)
        {
            logger.LogWarning("Processing job {ProcessingJobId} had an expired lease and was recovered as {Status}.", job.JobId, job.NewStatus);
            await audit.RecordAsync(AuditActions.ProcessingRecovered, AuditOutcome.Failure, "Document", job.DocumentId.ToString(),
                new Dictionary<string, string?>
                {
                    ["versionId"] = job.DocumentVersionId.ToString(),
                    ["jobId"] = job.JobId.ToString(),
                    ["newStatus"] = job.NewStatus.ToString(),
                    ["failureCode"] = "ProcessingInterrupted"
                }, System, stoppingToken);
        }

        signal.Notify();
    }

    private async Task DelayAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(delay, clock, stoppingToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private sealed class StrongBox<T>
    {
        public T? Value { get; set; }
    }
}
