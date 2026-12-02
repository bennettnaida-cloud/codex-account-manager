using System.Collections.Concurrent;

namespace CodexAccountManager;

internal static class LatestLaunchQueueTests
{
    // Run on one synchronization context, exactly like WinForms button handlers.
    internal static void Validate()
    {
        var previous = SynchronizationContext.Current;
        using var pump = new PumpContext();
        SynchronizationContext.SetSynchronizationContext(pump);
        try
        {
            var test = ValidateAsync();
            while (!test.IsCompleted) pump.RunOne();
            test.GetAwaiter().GetResult();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static async Task ValidateAsync()
    {
        static void Require(bool value, string message)
        { if (!value) throw new InvalidOperationException(message); }
        static TaskCompletionSource<bool> Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        var releaseAtomicSwitch = Gate();
        var executed = new List<string>();
        var active = 0;
        var maximumActive = 0;
        CancellationToken firstCancellation = default;
        var queue = new LatestLaunchQueue<string>(async (account, cancellation) =>
        {
            maximumActive = Math.Max(maximumActive, ++active);
            executed.Add(account);
            try
            {
                if (account == "A")
                {
                    firstCancellation = cancellation;
                    // An in-flight atomic projection must finish before C may close/start.
                    await releaseAtomicSwitch.Task;
                }
                cancellation.ThrowIfCancellationRequested();
                return true;
            }
            finally { active--; }
        });
        var a = queue.Submit("A");
        Require(ReferenceEquals(a, queue.Submit("A")), "Duplicate click was not coalesced.");
        var b = queue.Submit("B");
        var c = queue.Submit("C");
        Require(!await b && firstCancellation.IsCancellationRequested, "A/B were not superseded.");
        Require(!await queue.Submit("automatic", replaceActive: false), "Rotation displaced a manual click.");
        Require(executed.SequenceEqual(new[] { "A" }), "A second switch entered the atomic operation.");
        releaseAtomicSwitch.SetResult(true);
        Require(!await a && await c && maximumActive == 1 && executed.SequenceEqual(new[] { "A", "C" }),
            "Only the newest pending account must run, strictly serially.");

        var observationStarted = Gate();
        var events = new List<string>();
        string? running = null;
        var observerQueue = new LatestLaunchQueue<string>(async (account, cancellation) =>
        {
            if (running != null) events.Add("close:" + running);
            running = null;
            events.Add("start:" + account);
            running = account;
            if (account == "ordinary")
            {
                observationStarted.SetResult(true);
                await Task.Delay(Timeout.Infinite, cancellation);
            }
            return true;
        });
        var ordinary = observerQueue.Submit("ordinary");
        await observationStarted.Task;
        var dual = observerQueue.Submit("voice-mobile");
        Require(await dual && !await ordinary &&
            events.SequenceEqual(new[] { "start:ordinary", "close:ordinary", "start:voice-mobile" }),
            "A new mode must leave readiness observation and close the old activation before starting.");

        var finish = Gate();
        var stopExecutions = 0;
        var stopped = new LatestLaunchQueue<string>(async (_, _) =>
        { stopExecutions++; await finish.Task; return true; });
        var obsolete = stopped.Submit("old");
        var never = stopped.Submit("pending");
        stopped.Stop();
        finish.SetResult(true);
        Require(!await obsolete && !await never && !await stopped.Submit("after-close") && stopExecutions == 1,
            "Closing the manager must discard pending work and late success results.");

        var recovery = new LatestLaunchQueue<string>((value, _) => value == "fail"
            ? Task.FromException<bool>(new IOException("fixture")) : Task.FromResult(true));
        try { await recovery.Submit("fail"); throw new InvalidOperationException("Failure disappeared."); }
        catch (IOException) { }
        Require(await recovery.Submit("ok"), "A failure wedged the launch queue.");

        using var cancel = new CancellationTokenSource();
        using (CodexCliService.BeginLaunchDiagnostics("fixture", cancel.Token))
        {
            cancel.Cancel();
            try
            {
                await Task.Run(CodexCliService.ThrowIfLaunchSuperseded);
                throw new InvalidOperationException("The launch token did not reach the service worker.");
            }
            catch (OperationCanceledException) { }
        }
        Require(!CodexCliService.CurrentLaunchCancellation.IsCancellationRequested,
            "Cancellation leaked into the next independent launch.");
        Console.WriteLine("Latest launch queue passed: A/B/C, duplicates, atomic serialization, close-before-start, readiness cancellation, rotation, shutdown and failure recovery.");
    }

    private sealed class PumpContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<Action> _work = new();
        public override void Post(SendOrPostCallback callback, object? state) => _work.Add(() => callback(state));
        internal void RunOne()
        {
            if (!_work.TryTake(out var action, 10_000)) throw new TimeoutException("Launch queue test stalled.");
            action();
        }
        public void Dispose() => _work.Dispose();
    }
}
