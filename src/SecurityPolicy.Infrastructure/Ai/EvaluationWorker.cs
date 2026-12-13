using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Evaluation;

namespace SecurityPolicy.Infrastructure.Ai;

internal sealed class EvaluationSignal : IEvaluationSignal, IDisposable
{
    private readonly SemaphoreSlim semaphore = new(0, 1);

    public void Notify()
    {
        try
        {
            semaphore.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) => await semaphore.WaitAsync(timeout, cancellationToken);

    public void Dispose() => semaphore.Dispose();
}

/// <summary>
/// Phase 5: executes queued AI evaluation runs one at a time (bounded background work). Runs interrupted by a restart
/// are marked Failed at startup. Cancellation requests are honoured between questions; shutdown stops the current run
/// (it is marked Failed at the next start).
/// </summary>
internal sealed class EvaluationWorker(
    IServiceScopeFactory scopes,
    IEvaluationSignal signal,
    IOptions<EvaluationOptions> options,
    ILogger<EvaluationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.WorkerEnabled)
        {
            return;
        }

        try
        {
            await using (AsyncServiceScope scope = scopes.CreateAsyncScope())
            {
                int recovered = await scope.ServiceProvider.GetRequiredService<IEvaluationRunner>().RecoverInterruptedAsync(stoppingToken);
                if (recovered > 0)
                {
                    logger.LogWarning("{Count} interrupted evaluation run(s) were marked failed.", recovered);
                }
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                bool worked;
                try
                {
                    await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                    worked = await scope.ServiceProvider.GetRequiredService<IEvaluationRunner>().RunNextAsync(stoppingToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogError("Evaluation worker iteration failed ({ExceptionType}).", exception.GetType().Name);
                    worked = false;
                }

                if (!worked)
                {
                    await signal.WaitAsync(TimeSpan.FromSeconds(options.Value.PollIntervalSeconds), stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
