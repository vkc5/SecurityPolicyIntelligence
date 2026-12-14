using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Evaluation;
using SecurityPolicy.Infrastructure.Ai;

namespace SecurityPolicy.UnitTests.Phase6;

/// <summary>
/// Regression for the Phase 5 CI failure (defect P6-D01): the evaluation worker's startup recovery threw when the
/// database was unreachable, the exception escaped ExecuteAsync and the host stopped (every later request failed).
/// </summary>
public sealed class WorkerResilienceTests
{
    [Fact]
    public async Task EvaluationWorkerSurvivesAnUnavailableDatabaseAndRecoversBeforeClaimingRuns()
    {
        var runner = new FlakyRunner(failingRecoveries: 2);
        await using ServiceProvider services = new ServiceCollection().AddScoped<IEvaluationRunner>(_ => runner).BuildServiceProvider();
        var worker = new EvaluationWorker(services.GetRequiredService<IServiceScopeFactory>(), new ImmediateSignal(),
            Options.Create(new EvaluationOptions { WorkerEnabled = true, PollIntervalSeconds = 1 }), NullLogger<EvaluationWorker>.Instance);

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(stop.Token);
        await runner.Claimed.Task.WaitAsync(stop.Token);
        await worker.StopAsync(CancellationToken.None);

        Assert.False(worker.ExecuteTask!.IsFaulted, "The worker must not fault when the database is unavailable.");
        Assert.Equal(3, runner.RecoveryAttempts);           // two failures, then success
        Assert.Equal(1, runner.RecoveriesBeforeFirstClaim); // runs are claimed only after recovery succeeded
    }

    [Fact]
    public async Task DisabledEvaluationWorkerDoesNotTouchTheDatabase()
    {
        var runner = new FlakyRunner(failingRecoveries: 0);
        await using ServiceProvider services = new ServiceCollection().AddScoped<IEvaluationRunner>(_ => runner).BuildServiceProvider();
        var worker = new EvaluationWorker(services.GetRequiredService<IServiceScopeFactory>(), new ImmediateSignal(),
            Options.Create(new EvaluationOptions { WorkerEnabled = false }), NullLogger<EvaluationWorker>.Instance);
        await worker.StartAsync(CancellationToken.None);
        await worker.ExecuteTask!;
        Assert.Equal(0, runner.RecoveryAttempts);
    }

    private sealed class FlakyRunner(int failingRecoveries) : IEvaluationRunner
    {
        private int succeeded;

        public int RecoveryAttempts { get; private set; }

        public int RecoveriesBeforeFirstClaim { get; private set; } = -1;

        public TaskCompletionSource Claimed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<int> RecoverInterruptedAsync(CancellationToken cancellationToken)
        {
            RecoveryAttempts++;
            if (RecoveryAttempts <= failingRecoveries)
            {
                // Stands in for NpgsqlException: connection refused.
                throw new InvalidOperationException("An exception has been raised that is likely due to a transient failure.");
            }

            succeeded++;
            return Task.FromResult(0);
        }

        public Task<bool> RunNextAsync(CancellationToken cancellationToken)
        {
            if (RecoveriesBeforeFirstClaim < 0)
            {
                RecoveriesBeforeFirstClaim = succeeded;
            }

            Claimed.TrySetResult();
            return Task.FromResult(false);
        }
    }

    private sealed class ImmediateSignal : IEvaluationSignal
    {
        public void Notify()
        {
        }

        public Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) => Task.Delay(10, cancellationToken);
    }
}
