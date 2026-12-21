using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace LLATIA.Services.Agent;

public sealed class AgentWorkspaceProjectState
{
    public const int CurrentVersion = 5;

    public int Version { get; set; } = CurrentVersion;

    public List<AgentWorkspaceSavedProject> Projects { get; set; } = [];

    public string? ActiveProjectId { get; set; }

    public AgentWorkspaceSidebarViewState SidebarView { get; set; } = new();

    public Dictionary<string, AgentRemoteSidebarOrderState> RemoteSidebarOrders { get; set; } = new();
}

public sealed class AgentRemoteSidebarOrderState
{
    public Dictionary<string, long> Pinned { get; set; } = new();
    public Dictionary<string, long> Manual { get; set; } = new();
}

public sealed class AgentWorkspaceSidebarViewState
{
    public string Ordering { get; set; } = "updated";

    public List<string> StatusFilters { get; set; } = [];

    public bool ShowArchived { get; set; }

    public bool PinnedExpanded { get; set; } = true;

    public List<string> CollapsedProjectIds { get; set; } = [];
}

public sealed class AgentWorkspaceSavedProject
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public List<string> Folders { get; set; } = [];

    public string? Color { get; set; }

    public string? Icon { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public interface IAgentWorkspaceProjectStore
{
    event EventHandler? Changed;

    AgentWorkspaceProjectState Load();

    void Save(AgentWorkspaceProjectState state);

    T Update<T>(Func<AgentWorkspaceProjectState, T> mutate);
}

public sealed class JsonAgentWorkspaceProjectStore : IAgentWorkspaceProjectStore
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly object _sync = new();
    private readonly string _path;
    private int? _futureVersion;
    private string? _futureVersionBackupPath;

    public JsonAgentWorkspaceProjectStore(string? path = null)
    {
        _path = string.IsNullOrWhiteSpace(path)
            ? Path.Combine(
                BackendStoragePaths.ApplicationDirectory,
                "workspace-projects.json")
            : path;
    }

    public string FilePath => _path;

    public bool IsReadOnly
    {
        get { lock (_sync) return _futureVersion is not null; }
    }

    public int? UnsupportedFutureVersion
    {
        get { lock (_sync) return _futureVersion; }
    }

    public string? FutureVersionBackupPath
    {
        get { lock (_sync) return _futureVersionBackupPath; }
    }

    public event EventHandler? Changed;

    public AgentWorkspaceProjectState Load()
    {
        lock (_sync)
        {
            try
            {
                if (!File.Exists(_path))
                {
                    return new AgentWorkspaceProjectState();
                }

                var json = File.ReadAllText(_path, Utf8);
                var version = ReadVersion(json);
                if (version > AgentWorkspaceProjectState.CurrentVersion)
                {
                    EnterFutureVersionReadOnly(version.Value);
                    try
                    {
                        var futureState = JsonSerializer.Deserialize<AgentWorkspaceProjectState>(
                            json,
                            JsonOptions);
                        return futureState is null
                            ? new AgentWorkspaceProjectState { Version = version.Value }
                            : Clone(futureState);
                    }
                    catch
                    {
                        return new AgentWorkspaceProjectState { Version = version.Value };
                    }
                }

                var state = JsonSerializer.Deserialize<AgentWorkspaceProjectState>(json, JsonOptions);
                return Normalize(state);
            }
            catch
            {
                return new AgentWorkspaceProjectState();
            }
        }
    }

    public void Save(AgentWorkspaceProjectState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_sync)
        {
            SaveCore(state);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public T Update<T>(Func<AgentWorkspaceProjectState, T> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        T result;
        lock (_sync)
        {
            AgentWorkspaceProjectState state;
            if (File.Exists(_path))
            {
                var json = File.ReadAllText(_path, Utf8);
                var version = ReadVersion(json);
                if (version > AgentWorkspaceProjectState.CurrentVersion)
                {
                    EnterFutureVersionReadOnly(version.Value);
                    throw new InvalidOperationException("The project store uses a newer schema and is read-only.");
                }
                state = Normalize(JsonSerializer.Deserialize<AgentWorkspaceProjectState>(json, JsonOptions)
                    ?? throw new InvalidDataException("The project store is empty or malformed."));
            }
            else state = new AgentWorkspaceProjectState();
            result = mutate(state);
            SaveCore(state);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }

    private void SaveCore(AgentWorkspaceProjectState state)
    {
        if (_futureVersion is null && File.Exists(_path))
        {
            try
            {
                var existingVersion = ReadVersion(File.ReadAllText(_path, Utf8));
                if (existingVersion > AgentWorkspaceProjectState.CurrentVersion)
                {
                    EnterFutureVersionReadOnly(existingVersion.Value);
                }
            }
            catch
            {
            }
        }

        if (_futureVersion is { } futureVersion)
        {
            throw new InvalidOperationException(
                $"Workspace projects were written with schema version {futureVersion}, "
                + $"but this LLATIA version supports up to {AgentWorkspaceProjectState.CurrentVersion}. "
                + "The store is read-only to prevent data loss.");
        }
        if (state.Version > AgentWorkspaceProjectState.CurrentVersion)
        {
            throw new InvalidOperationException(
                $"Cannot save workspace project schema version {state.Version}; "
                + $"the current version is {AgentWorkspaceProjectState.CurrentVersion}.");
        }

        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temporaryPath = _path + ".tmp";
        File.WriteAllText(
            temporaryPath,
            JsonSerializer.Serialize(Normalize(Clone(state)), JsonOptions),
            Utf8);
        File.Move(temporaryPath, _path, overwrite: true);
    }

    internal static AgentWorkspaceProjectState Clone(AgentWorkspaceProjectState state)
        => new()
        {
            Version = state.Version,
            ActiveProjectId = state.ActiveProjectId,
            SidebarView = new AgentWorkspaceSidebarViewState
            {
                Ordering = state.SidebarView?.Ordering ?? "updated",
                StatusFilters = [.. state.SidebarView?.StatusFilters ?? []],
                ShowArchived = state.SidebarView?.ShowArchived ?? false,
                PinnedExpanded = state.SidebarView?.PinnedExpanded ?? true,
                CollapsedProjectIds = [.. state.SidebarView?.CollapsedProjectIds ?? []],
            },
            RemoteSidebarOrders = (state.RemoteSidebarOrders ?? new()).ToDictionary(pair => pair.Key,
                pair => new AgentRemoteSidebarOrderState
                {
                    Pinned = new Dictionary<string, long>(pair.Value.Pinned ?? new(), StringComparer.Ordinal),
                    Manual = new Dictionary<string, long>(pair.Value.Manual ?? new(), StringComparer.Ordinal),
                }, StringComparer.Ordinal),
            Projects = [.. (state.Projects ?? []).ConvertAll(project => new AgentWorkspaceSavedProject
            {
                Id = project.Id,
                Name = project.Name,
                Folders = [.. project.Folders ?? []],
                Color = project.Color,
                Icon = project.Icon,
                CreatedAt = project.CreatedAt,
                UpdatedAt = project.UpdatedAt,
            })],
        };

    internal static AgentWorkspaceProjectState Normalize(AgentWorkspaceProjectState? state)
    {
        state ??= new AgentWorkspaceProjectState();
        if (state.Version > AgentWorkspaceProjectState.CurrentVersion)
        {
            throw new InvalidOperationException(
                $"Workspace project schema version {state.Version} is newer than the supported "
                + $"version {AgentWorkspaceProjectState.CurrentVersion}.");
        }

        state.Version = AgentWorkspaceProjectState.CurrentVersion;
        state.Projects ??= [];
        state.SidebarView ??= new AgentWorkspaceSidebarViewState();
        state.SidebarView.StatusFilters ??= [];
        state.SidebarView.CollapsedProjectIds ??= [];
        state.RemoteSidebarOrders ??= new();
        foreach (var order in state.RemoteSidebarOrders.Values)
        {
            order.Pinned ??= new();
            order.Manual ??= new();
        }
        foreach (var project in state.Projects)
        {
            project.Folders ??= [];
        }

        if (state.ActiveProjectId is { } active && !state.Projects.Any(project => project.Id == active))
        {
            if (Path.IsPathFullyQualified(active) && Directory.Exists(active))
            {
                var existing = state.Projects.FirstOrDefault(project => project.Folders.Any(folder =>
                    string.Equals(folder, active, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)));
                if (existing is not null) state.ActiveProjectId = existing.Id;
                else
                {
                    var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(active));
                    state.Projects.Add(new AgentWorkspaceSavedProject
                    {
                        Id = active, Name = string.IsNullOrEmpty(name) ? active : name, Folders = [active],
                    });
                }
            }
            else state.ActiveProjectId = null;
        }
        return state;
    }

    private static int? ReadVersion(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (string.Equals(property.Name, "version", StringComparison.OrdinalIgnoreCase)
                && property.Value.TryGetInt32(out var value))
            {
                return value;
            }
        }

        return null;
    }

    private void EnterFutureVersionReadOnly(int version)
    {
        _futureVersion = version;
        var backupPath = _path + $".future-v{version}.bak";
        try
        {
            if (!File.Exists(backupPath))
            {
                File.Copy(_path, backupPath, overwrite: false);
            }
            _futureVersionBackupPath = backupPath;
        }
        catch
        {
            _futureVersionBackupPath = null;
        }
    }

}

public sealed class MemoryAgentWorkspaceProjectStore : IAgentWorkspaceProjectStore
{
    private readonly object _sync = new();
    private AgentWorkspaceProjectState _state;

    public MemoryAgentWorkspaceProjectStore(AgentWorkspaceProjectState? initialState = null)
    {
        _state = JsonAgentWorkspaceProjectStore.Normalize(
            JsonAgentWorkspaceProjectStore.Clone(initialState ?? new AgentWorkspaceProjectState()));
    }

    public event EventHandler? Changed;

    public AgentWorkspaceProjectState Load()
    {
        lock (_sync)
        {
            return JsonAgentWorkspaceProjectStore.Clone(_state);
        }
    }

    public void Save(AgentWorkspaceProjectState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_sync)
        {
            _state = JsonAgentWorkspaceProjectStore.Normalize(
                JsonAgentWorkspaceProjectStore.Clone(state));
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public T Update<T>(Func<AgentWorkspaceProjectState, T> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        T result;
        lock (_sync)
        {
            var state = JsonAgentWorkspaceProjectStore.Clone(_state);
            result = mutate(state);
            _state = JsonAgentWorkspaceProjectStore.Normalize(state);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }
}
