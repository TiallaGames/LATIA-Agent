using System.Collections.Concurrent;

namespace LLATIA.Agent.SafetyTwin;

internal sealed class SafetyTwinWorkspaceObserver : IDisposable
{
    private const int MaximumObservedPaths = 512;
    private readonly FileSystemWatcher _watcher;
    private readonly ConcurrentDictionary<string, byte> _paths;
    private int _overflowed;
    private int _committed;
    private int _disposed;

    private SafetyTwinWorkspaceObserver(string root)
    {
        _paths = new ConcurrentDictionary<string, byte>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        _watcher = new FileSystemWatcher(root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName
                           | NotifyFilters.DirectoryName
                           | NotifyFilters.LastWrite
                           | NotifyFilters.Size
                           | NotifyFilters.CreationTime,
            InternalBufferSize = 64 * 1024,
        };
        _watcher.Changed += OnChanged;
        _watcher.Created += OnChanged;
        _watcher.Deleted += OnChanged;
        _watcher.Renamed += OnRenamed;
        _watcher.Error += OnError;
        _watcher.EnableRaisingEvents = true;
    }

    public static SafetyTwinWorkspaceObserver? TryStart(SafetyTwinInvocation invocation)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (!invocation.Plan.Rules.Any(rule =>
                rule.Kind == SafetyTwinEffectKind.File && rule.AllowWorkspacePaths)
            || !Directory.Exists(invocation.Plan.WorkspaceRoot))
        {
            return null;
        }
        try
        {
            return new SafetyTwinWorkspaceObserver(invocation.Plan.WorkspaceRoot);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public bool Commit(SafetyTwinInvocation invocation)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (Interlocked.Exchange(ref _committed, 1) != 0)
        {
            return Volatile.Read(ref _overflowed) == 0;
        }
        try
        {
            _watcher.EnableRaisingEvents = false;
        }
        catch (Exception)
        {
            Interlocked.Exchange(ref _overflowed, 1);
        }
        foreach (var path in _paths.Keys.Take(MaximumObservedPaths))
        {
            try
            {
                invocation.CommitPath(path);
            }
            catch (SafetyTwinViolationException)
            {
            }
        }
        return Volatile.Read(ref _overflowed) == 0;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
        }
        catch (Exception)
        {
            Interlocked.Exchange(ref _overflowed, 1);
        }
    }

    private void OnChanged(object sender, FileSystemEventArgs args) => Add(args.FullPath);

    private void OnRenamed(object sender, RenamedEventArgs args)
    {
        Add(args.OldFullPath);
        Add(args.FullPath);
    }

    private void OnError(object sender, ErrorEventArgs args) =>
        Interlocked.Exchange(ref _overflowed, 1);

    private void Add(string path)
    {
        if (_paths.Count >= MaximumObservedPaths)
        {
            Interlocked.Exchange(ref _overflowed, 1);
            return;
        }
        _paths.TryAdd(path, 0);
    }
}
