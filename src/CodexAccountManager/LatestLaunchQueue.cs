namespace CodexAccountManager;

// Owned by the UI synchronization context. Cancellation requests supersede work;
// the executor must leave its atomic switch before the next request can start.
internal sealed class LatestLaunchQueue<T>(Func<T, CancellationToken, Task<bool>> execute)
    where T : notnull
{
    private sealed class Request(T value)
    {
        internal T Value { get; } = value;
        internal TaskCompletionSource<bool> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationTokenSource Cancellation { get; } = new();
    }

    private Request? _active;
    private Request? _pending;
    private bool _stopped;
    internal bool IsBusy => _active != null;
    internal bool HasPending => _pending != null;

    internal Task<bool> Submit(T value, bool replaceActive = true)
    {
        if (_stopped || (!replaceActive && IsBusy)) return Task.FromResult(false);
        if (_pending is { } pending && EqualityComparer<T>.Default.Equals(pending.Value, value))
            return pending.Completion.Task;
        if (_pending == null && _active is { } active && !active.Cancellation.IsCancellationRequested &&
            EqualityComparer<T>.Default.Equals(active.Value, value))
            return active.Completion.Task;

        var request = new Request(value);
        DiscardPending();
        _pending = request;
        if (_active != null)
            _active.Cancellation.Cancel();
        else
            _ = DrainAsync();
        return request.Completion.Task;
    }

    internal void Stop()
    {
        _stopped = true;
        DiscardPending();
        _active?.Cancellation.Cancel();
    }

    private void DiscardPending()
    {
        if (_pending == null) return;
        _pending.Completion.TrySetResult(false);
        _pending.Cancellation.Dispose();
        _pending = null;
    }

    private async Task DrainAsync()
    {
        while (!_stopped && _pending is { } request)
        {
            _pending = null;
            _active = request;
            try
            {
                var result = await execute(request.Value, request.Cancellation.Token);
                request.Completion.TrySetResult(result && !request.Cancellation.IsCancellationRequested);
            }
            catch (OperationCanceledException) when (request.Cancellation.IsCancellationRequested)
            {
                request.Completion.TrySetResult(false);
            }
            catch (Exception ex)
            {
                request.Completion.TrySetException(ex);
            }
            finally
            {
                _active = null;
                request.Cancellation.Dispose();
            }
        }
    }
}
