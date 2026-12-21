using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Services
{
    public sealed record DiscoveredModel(string FileName, string FullPath, long FileSizeBytes)
    {
        public double FileSizeGb => FileSizeBytes / 1_000_000_000d;
    }

    public sealed class ModelScannerService : IDisposable
    {
        private const string GgufExtension = ".gguf";
        private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(1500);

        private readonly object _sync = new();
        private readonly ConcurrentDictionary<string, DiscoveredModel> _models = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, Timer> _pending = new(StringComparer.OrdinalIgnoreCase);

        private FileSystemWatcher? _watcher;
        private string _directory = string.Empty;
        private volatile bool _disposed;

        public event Action<DiscoveredModel>? ModelDiscovered;

        public event Action<string>? ModelRemoved;

        public ModelScannerService(AppSettings settings)
        {
            Start(settings?.ModelRepositoryPath ?? string.Empty);
        }

        public IReadOnlyCollection<DiscoveredModel> CurrentModels => _models.Values.ToArray();

        public string WatchedDirectory => _directory;

        public void Start(string directory)
        {
            if (_disposed || string.IsNullOrWhiteSpace(directory)) return;

            DiscoveredModel[] removed;
            lock (_sync)
            {
                var changed = !string.Equals(_directory, directory, StringComparison.OrdinalIgnoreCase);
                _directory = directory;

                try { System.IO.Directory.CreateDirectory(directory); }
                catch {                                                                 }

                DisposeWatcher();
                TryStartWatcher(directory);

                if (changed)
                {
                    removed = _models.Values.ToArray();
                    foreach (var kv in _pending) { try { kv.Value.Dispose(); } catch {              } }
                    _pending.Clear();
                    _models.Clear();
                }
                else
                {
                    removed = Array.Empty<DiscoveredModel>();
                }
            }

            foreach (var model in removed) RaisePath(ModelRemoved, model.FullPath);

            _ = Task.Run(() => InitialScan(directory));
        }

        private void TryStartWatcher(string directory)
        {
            try
            {
                var watcher = new FileSystemWatcher(directory, "*" + GgufExtension)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
                    InternalBufferSize = 64 * 1024
                };
                watcher.Created += OnCreatedOrChanged;
                watcher.Changed += OnCreatedOrChanged;
                watcher.Deleted += OnDeleted;
                watcher.Renamed += OnRenamed;
                watcher.Error += OnWatcherError;
                watcher.EnableRaisingEvents = true;
                _watcher = watcher;
            }
            catch
            {
                _watcher = null;
            }
        }

        private void InitialScan(string directory)
        {
            try
            {
                foreach (var path in System.IO.Directory.EnumerateFiles(directory, "*" + GgufExtension, SearchOption.AllDirectories))
                {
                    if (_disposed) return;
                    if (IsFileReady(path)) TryRegister(path);
                    else ScheduleSettle(path);
                }
            }
            catch {                                                         }
        }

        private void OnCreatedOrChanged(object sender, FileSystemEventArgs e) => ScheduleSettle(e.FullPath);

        private void OnRenamed(object sender, RenamedEventArgs e)
        {
            if (IsGguf(e.OldFullPath)) RemovePath(e.OldFullPath);
            if (IsGguf(e.FullPath)) ScheduleSettle(e.FullPath);
        }

        private void OnDeleted(object sender, FileSystemEventArgs e) => RemovePath(e.FullPath);

        private void OnWatcherError(object sender, ErrorEventArgs e)
        {
            var dir = _directory;
            if (!_disposed && !string.IsNullOrEmpty(dir)) _ = Task.Run(() => InitialScan(dir));
        }

        private void ScheduleSettle(string path)
        {
            if (_disposed || !IsGguf(path)) return;

            var timer = _pending.GetOrAdd(path, p => new Timer(OnSettleTick, p, Timeout.Infinite, Timeout.Infinite));
            try { timer.Change(DebounceDelay, Timeout.InfiniteTimeSpan); }
            catch (ObjectDisposedException) {                          }
        }

        private void OnSettleTick(object? state)
        {
            var path = (string)state!;
            if (_pending.TryRemove(path, out var timer)) timer.Dispose();
            if (_disposed) return;

            if (IsFileReady(path)) TryRegister(path);
            else if (File.Exists(path)) ScheduleSettle(path);
        }

        private static bool IsFileReady(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return stream.Length > 0;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch { return false; }
        }

        private void TryRegister(string path)
        {
            long size;
            try { size = new FileInfo(path).Length; }
            catch { return; }

            var model = new DiscoveredModel(Path.GetFileName(path), path, size);
            _models[path] = model;
            Raise(ModelDiscovered, model);
        }

        private void RemovePath(string path)
        {
            if (_pending.TryRemove(path, out var timer)) timer.Dispose();
            if (_models.TryRemove(path, out _)) RaisePath(ModelRemoved, path);
        }

        private static bool IsGguf(string path) => path.EndsWith(GgufExtension, StringComparison.OrdinalIgnoreCase);

        private static void Raise(Action<DiscoveredModel>? handler, DiscoveredModel model)
        { try { handler?.Invoke(model); } catch {                                                 } }

        private static void RaisePath(Action<string>? handler, string path)
        { try { handler?.Invoke(path); } catch {               } }

        private void DisposeWatcher()
        {
            var watcher = _watcher;
            _watcher = null;
            if (watcher is null) return;
            try { watcher.EnableRaisingEvents = false; watcher.Dispose(); } catch {                   }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            DisposeWatcher();
            foreach (var kv in _pending) { try { kv.Value.Dispose(); } catch {              } }
            _pending.Clear();
            _models.Clear();
        }
    }
}
