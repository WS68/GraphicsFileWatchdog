namespace GraphicsFileWatchdog.Core;

/// <summary>Connects a watcher subscription's operating-system error event to recovery handling.</summary>
public interface IWatcherErrorAdapter
{
    void Attach(FileSystemWatcher watcher, ErrorEventHandler handler);
}

/// <summary>Production adapter for the operating-system watcher error event.</summary>
public sealed class SystemWatcherErrorAdapter : IWatcherErrorAdapter
{
    public void Attach(FileSystemWatcher watcher, ErrorEventHandler handler)
    {
        ArgumentNullException.ThrowIfNull(watcher);
        ArgumentNullException.ThrowIfNull(handler);
        watcher.Error += handler;
    }
}
