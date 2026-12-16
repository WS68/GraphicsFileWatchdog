namespace GraphicsFileWatchdog.App;

internal sealed record ShutdownActions(
    Action BeginShutdown,
    Action StopWatcher,
    Func<Task> StopScansAsync,
    Action CancelWorker,
    Action DiscardBacklog,
    Task WorkerCompletion,
    Action StopLogDispatch)
{
    internal static ShutdownActions Empty() => new(
        () => { }, () => { }, () => Task.CompletedTask, () => { }, () => { }, Task.CompletedTask, () => { });
}

/// <summary>Runs ordered, awaitable application teardown once before allowing the UI loop to quit.</summary>
internal sealed class ShutdownCoordinator
{
    private readonly Action _beginShutdown;
    private readonly Action _stopWatcher;
    private readonly Func<Task> _stopScansAsync;
    private readonly Action _cancelWorker;
    private readonly Action _discardBacklog;
    private readonly Task _workerCompletion;
    private readonly Action _stopLogDispatch;
    private readonly Action<Action> _dispatchOnUi;
    private readonly Action _quit;
    private readonly Action<Exception> _reportFailure;
    private readonly object _gate = new();
    private Task? _shutdownTask;

    internal ShutdownCoordinator(Action beginShutdown, Action stopWatcher, Func<Task> stopScansAsync,
        Action cancelWorker, Action discardBacklog, Task workerCompletion, Action stopLogDispatch,
        Action<Action> dispatchOnUi, Action quit, Action<Exception>? reportFailure = null)
    {
        _beginShutdown = beginShutdown ?? throw new ArgumentNullException(nameof(beginShutdown));
        _stopWatcher = stopWatcher ?? throw new ArgumentNullException(nameof(stopWatcher));
        _stopScansAsync = stopScansAsync ?? throw new ArgumentNullException(nameof(stopScansAsync));
        _cancelWorker = cancelWorker ?? throw new ArgumentNullException(nameof(cancelWorker));
        _discardBacklog = discardBacklog ?? throw new ArgumentNullException(nameof(discardBacklog));
        _workerCompletion = workerCompletion ?? throw new ArgumentNullException(nameof(workerCompletion));
        _stopLogDispatch = stopLogDispatch ?? throw new ArgumentNullException(nameof(stopLogDispatch));
        _dispatchOnUi = dispatchOnUi ?? throw new ArgumentNullException(nameof(dispatchOnUi));
        _quit = quit ?? throw new ArgumentNullException(nameof(quit));
        _reportFailure = reportFailure ?? (_ => { });
    }

    internal Task ShutdownAsync()
    {
        lock (_gate)
            return _shutdownTask ??= Task.Run(RunShutdownAsync);
    }

    private async Task RunShutdownAsync()
    {
        await RunStepAsync(_beginShutdown).ConfigureAwait(false);
        await RunStepAsync(_stopWatcher).ConfigureAwait(false);
        await RunStepAsync(_stopScansAsync).ConfigureAwait(false);
        await RunStepAsync(_cancelWorker).ConfigureAwait(false);
        await RunStepAsync(_discardBacklog).ConfigureAwait(false);
        await RunStepAsync(AwaitWorkerCompletionAsync).ConfigureAwait(false);
        await RunStepAsync(_stopLogDispatch).ConfigureAwait(false);
        try { _dispatchOnUi(_quit); }
        catch (Exception exception) { Report(exception); }
    }

    private async Task RunStepAsync(Action action)
    {
        try { action(); }
        catch (Exception exception) { Report(exception); }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private async Task RunStepAsync(Func<Task> action)
    {
        try { await action().ConfigureAwait(false); }
        catch (Exception exception) { Report(exception); }
    }

    private async Task AwaitWorkerCompletionAsync()
    {
        try { await _workerCompletion.ConfigureAwait(false); }
        catch (OperationCanceledException) when (_workerCompletion.IsCanceled) { }
    }

    private void Report(Exception exception)
    {
        try { _reportFailure(exception); }
        catch { /* Failure reporting must not prevent the remaining teardown steps. */ }
    }
}
