using System.Text;
using System.Text.Json.Nodes;

namespace LLATIA.Agent.Skills;

public sealed partial class SkillManagerService
{
    public const int MaxBatchOperations = 20;

    private const long MaxBatchSnapshotBytes = 64L * 1024 * 1024;

    private static readonly HashSet<string> BatchActions = new(
        ["create", "edit", "patch", "delete", "write_file", "remove_file"],
        StringComparer.Ordinal);

    private sealed record BatchSkillState(
        string Name,
        string Directory,
        string SourceRoot,
        bool DirectoryExistedBefore);

    private sealed record BatchFileSnapshot(
        string Path,
        BatchSkillState Skill,
        bool Existed,
        byte[] Content,
        FileAttributes Attributes,
        DateTime LastWriteTimeUtc);

    private sealed record BatchRecoverySnapshot(
        string? Path,
        bool Complete,
        string? Error);

    private SkillManageRequest NormalizeBatchRequest(SkillManageRequest request)
        => request with
        {
            Action = "batch",
            Name = string.Empty,
            Operations = request.Operations?
                .Select(NormalizeBatchOperation)
                .ToArray(),
        };

    private static SkillManageOperation NormalizeBatchOperation(SkillManageOperation operation)
        => operation with
        {
            Action = (operation.Action ?? string.Empty).Trim().ToLowerInvariant(),
            Name = (operation.Name ?? string.Empty).Trim(),
            Category = string.IsNullOrWhiteSpace(operation.Category)
                ? null
                : operation.Category.Trim(),
            FilePath = string.IsNullOrWhiteSpace(operation.FilePath)
                ? null
                : operation.FilePath.Trim(),
        };

    private JsonObject? ValidateBatchRequest(IReadOnlyList<SkillManageOperation> operations)
    {
        if (operations.Count == 0)
        {
            return Error("operations must be a non-empty array.");
        }

        if (operations.Count > MaxBatchOperations)
        {
            return Error($"operations is capped at {MaxBatchOperations} items per call.");
        }

        if (operations.Any(operation => operation.Action == "delete")
            && operations.Count != 1)
        {
            return Error("delete must be the sole operation in an atomic skill batch.");
        }

        var seenSkills = new HashSet<string>(StringComparer.Ordinal);
        var touchedFiles = new HashSet<string>(PathComparer());
        for (var index = 0; index < operations.Count; index++)
        {
            var operation = operations[index];
            if (!BatchActions.Contains(operation.Action))
            {
                return Error(
                    $"operations[{index}] has unknown action '{operation.Action}'. "
                    + "Use create, edit, patch, delete, write_file, or remove_file.");
            }

            var nameError = ValidateName(operation.Name);
            if (nameError is not null)
            {
                return Error($"operations[{index}]: {nameError}");
            }

            if (operation.Action == "create")
            {
                if (seenSkills.Contains(operation.Name))
                {
                    return Error(
                        $"operations[{index}]: create for '{operation.Name}' must precede that skill's other operations.");
                }

                var categoryError = ValidateCategory(operation.Category);
                if (categoryError is not null)
                {
                    return Error($"operations[{index}]: {categoryError}");
                }
            }

            seenSkills.Add(operation.Name);
            if (operation.Action == "delete")
            {
                continue;
            }

            var target = NormalizeBatchTarget(operation);
            var key = operation.Name + "\0" + target;
            var destructive = operation.Action is "create" or "edit" or "write_file" or "remove_file";
            if (destructive && touchedFiles.Contains(key))
            {
                return Error(
                    $"operations[{index}]: {operation.Action} on '{target}' of skill "
                    + $"'{operation.Name}' would discard an earlier operation in the same batch. "
                    + "Use at most one destructive write/remove/full rewrite per file; patch chains remain valid.");
            }

            touchedFiles.Add(key);
        }

        return null;
    }

    private JsonObject ManageBatch(IReadOnlyList<SkillManageOperation> operations)
    {
        if (operations.Count == 1 && operations[0].Action == "delete")
        {
            var deleted = ExecuteSingle(operations[0].ToRequest());
            if (Succeeded(deleted))
            {
                deleted["operations_applied"] = 1;
            }

            return deleted;
        }

        var preparationError = PrepareBatchSnapshots(
            operations,
            out var skillStates,
            out var snapshots);
        if (preparationError is not null)
        {
            return preparationError;
        }

        var applied = new JsonArray();
        for (var index = 0; index < operations.Count; index++)
        {
            var operation = operations[index];
            JsonObject result;
            try
            {
                result = ExecuteSingle(operation.ToRequest());
            }
            catch (Exception exception) when (
                exception is IOException
                    or UnauthorizedAccessException
                    or ArgumentException
                    or InvalidDataException
                    or NotSupportedException)
            {
                result = Error($"Skill write failed: {exception.Message}");
            }

            if (!Succeeded(result))
            {
                return BuildBatchFailure(
                    index,
                    operation,
                    result,
                    skillStates,
                    snapshots);
            }

            applied.Add(new JsonObject
            {
                ["index"] = index,
                ["name"] = operation.Name,
                ["action"] = operation.Action,
                ["file_path"] = operation.FilePath,
                ["result"] = result.DeepClone(),
            });
        }

        return new JsonObject
        {
            ["success"] = true,
            ["operations_applied"] = operations.Count,
            ["results"] = applied,
        };
    }

    private JsonObject? PrepareBatchSnapshots(
        IReadOnlyList<SkillManageOperation> operations,
        out IReadOnlyDictionary<string, BatchSkillState> skillStates,
        out IReadOnlyList<BatchFileSnapshot> snapshots)
    {
        _library.Refresh();
        var states = new Dictionary<string, BatchSkillState>(StringComparer.Ordinal);
        foreach (var group in operations.GroupBy(operation => operation.Name, StringComparer.Ordinal))
        {
            var name = group.Key;
            if (_library.TryGet(name, out var existing))
            {
                var safeError = ValidateExistingSkillPath(existing);
                if (safeError is not null)
                {
                    skillStates = states;
                    snapshots = Array.Empty<BatchFileSnapshot>();
                    return Error(safeError);
                }

                if (group.Any(operation => operation.Action == "create"))
                {
                    skillStates = states;
                    snapshots = Array.Empty<BatchFileSnapshot>();
                    return Error($"A skill named '{name}' already exists at {existing.SkillDirectory}.");
                }

                states[name] = new BatchSkillState(
                    name,
                    Path.GetFullPath(existing.SkillDirectory),
                    Path.GetFullPath(existing.SourceRoot),
                    DirectoryExistedBefore: true);
                continue;
            }

            var create = group.FirstOrDefault(operation => operation.Action == "create");
            if (create is null)
            {
                skillStates = states;
                snapshots = Array.Empty<BatchFileSnapshot>();
                return Error(
                    $"Skill '{name}' not found. Put a create operation for it before its other operations.");
            }

            var parent = string.IsNullOrWhiteSpace(create.Category)
                ? _library.LocalSkillsDirectory
                : Path.Combine(_library.LocalSkillsDirectory, create.Category);
            var directory = Path.GetFullPath(Path.Combine(parent, name));
            if (!IsStrictlyWithin(directory, _library.LocalSkillsDirectory))
            {
                skillStates = states;
                snapshots = Array.Empty<BatchFileSnapshot>();
                return Error($"The requested path for skill '{name}' escapes AgentHome/skills.");
            }

            var pathError = RejectReparseComponents(_library.LocalSkillsDirectory, directory);
            if (pathError is not null)
            {
                skillStates = states;
                snapshots = Array.Empty<BatchFileSnapshot>();
                return Error(pathError);
            }

            var existed = Directory.Exists(directory);
            if (existed && Directory.EnumerateFileSystemEntries(directory).Any())
            {
                skillStates = states;
                snapshots = Array.Empty<BatchFileSnapshot>();
                return Error($"The target directory already exists and is not empty: {directory}");
            }

            states[name] = new BatchSkillState(
                name,
                directory,
                Path.GetFullPath(_library.LocalSkillsDirectory),
                existed);
        }

        var files = new Dictionary<string, BatchFileSnapshot>(PathComparer());
        long totalSnapshotBytes = 0;
        foreach (var operation in operations)
        {
            if (operation.Action == "delete")
            {
                continue;
            }

            var state = states[operation.Name];
            var relative = operation.Action is "create" or "edit"
                ? "SKILL.md"
                : operation.Action == "patch"
                    ? operation.FilePath ?? "SKILL.md"
                    : operation.FilePath ?? string.Empty;
            var targetError = ResolveTarget(
                state.Directory,
                relative,
                allowSkillDocument: operation.Action is "create" or "edit" or "patch",
                out var target);
            if (targetError is not null)
            {
                skillStates = states;
                snapshots = files.Values.ToArray();
                return Error(targetError);
            }

            if (Directory.Exists(target))
            {
                skillStates = states;
                snapshots = files.Values.ToArray();
                return Error($"Provide a file path, not a directory: '{relative}'.");
            }

            if (files.ContainsKey(target))
            {
                continue;
            }

            var existed = File.Exists(target);
            var content = existed ? File.ReadAllBytes(target) : Array.Empty<byte>();
            totalSnapshotBytes += content.LongLength;
            if (totalSnapshotBytes > MaxBatchSnapshotBytes)
            {
                skillStates = states;
                snapshots = files.Values.ToArray();
                return Error(
                    "The files touched by this batch exceed the 64 MiB rollback snapshot limit. "
                    + "Split the work into smaller batches.");
            }

            var info = existed ? new FileInfo(target) : null;
            files[target] = new BatchFileSnapshot(
                target,
                state,
                existed,
                content,
                info?.Attributes ?? FileAttributes.Normal,
                info?.LastWriteTimeUtc ?? default);
        }

        skillStates = states;
        snapshots = files.Values.ToArray();
        return null;
    }

    private JsonObject BuildBatchFailure(
        int failedIndex,
        SkillManageOperation failedOperation,
        JsonObject failedResult,
        IReadOnlyDictionary<string, BatchSkillState> skillStates,
        IReadOnlyList<BatchFileSnapshot> snapshots)
    {
        var rollbackErrors = RollBackBatch(skillStates, snapshots).ToList();
        BatchRecoverySnapshot? recovery = null;
        if (rollbackErrors.Count > 0)
        {
            recovery = PreserveRollbackSnapshots(
                failedIndex,
                failedOperation,
                skillStates,
                snapshots);
            if (!string.IsNullOrWhiteSpace(recovery.Error))
            {
                rollbackErrors.Add($"Recovery snapshot: {recovery.Error}");
            }
        }

        var reason = failedResult["error"]?.GetValue<string>() ?? "unknown error";
        var payload = Error(
            $"operations[{failedIndex}] ({failedOperation.Action} on '{failedOperation.Name}') failed: "
            + reason
            + (rollbackErrors.Count == 0
                ? " — batch aborted; all touched files were rolled back."
                : " — batch aborted, but rollback was incomplete.")
            + (recovery?.Path is not null
                ? $" Original file snapshots were preserved at '{recovery.Path}'."
                : string.Empty));
        payload["failed_index"] = failedIndex;
        payload["completed_before_failure"] = failedIndex;
        payload["rolled_back"] = rollbackErrors.Count == 0;
        payload["failed_result"] = failedResult.DeepClone();
        foreach (var pair in failedResult)
        {
            if (pair.Key is "success" or "error" || payload.ContainsKey(pair.Key))
            {
                continue;
            }

            payload[pair.Key] = pair.Value?.DeepClone();
        }

        if (rollbackErrors.Count > 0)
        {
            payload["rollback_errors"] = new JsonArray(
                rollbackErrors.Select(error => JsonValue.Create(error)).ToArray());
        }

        if (recovery?.Path is not null)
        {
            payload["rollback_snapshot_path"] = recovery.Path;
            payload["rollback_snapshot_complete"] = recovery.Complete;
        }

        return payload;
    }

    private BatchRecoverySnapshot PreserveRollbackSnapshots(
        int failedIndex,
        SkillManageOperation failedOperation,
        IReadOnlyDictionary<string, BatchSkillState> skillStates,
        IReadOnlyList<BatchFileSnapshot> snapshots)
    {
        string? partialDirectory = null;
        string? finalDirectory = null;
        try
        {
            var agentHome = Path.GetFullPath(_library.AgentHomeDirectory);
            var recoveryRoot = Path.GetFullPath(Path.Combine(
                agentHome,
                "cache",
                "skill-rollbacks"));
            if (!IsStrictlyWithin(recoveryRoot, agentHome))
            {
                return new BatchRecoverySnapshot(
                    null,
                    Complete: false,
                    "The recovery directory escapes AgentHome.");
            }

            var rootError = RejectReparseComponents(agentHome, recoveryRoot);
            if (rootError is not null)
            {
                return new BatchRecoverySnapshot(null, Complete: false, rootError);
            }

            Directory.CreateDirectory(recoveryRoot);
            rootError = RejectReparseComponents(agentHome, recoveryRoot);
            if (rootError is not null)
            {
                return new BatchRecoverySnapshot(null, Complete: false, rootError);
            }

            var bundleName = $"rollback-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}";
            finalDirectory = Path.Combine(recoveryRoot, bundleName);
            partialDirectory = finalDirectory + ".partial";
            Directory.CreateDirectory(partialDirectory);

            var bundleError = RejectReparseComponents(recoveryRoot, partialDirectory);
            if (bundleError is not null)
            {
                return new BatchRecoverySnapshot(
                    partialDirectory,
                    Complete: false,
                    bundleError);
            }

            var entries = new JsonArray();
            for (var index = 0; index < snapshots.Count; index++)
            {
                var snapshot = snapshots[index];
                var blobPath = snapshot.Existed
                    ? $"files/{index:D4}.snapshot"
                    : null;
                entries.Add(new JsonObject
                {
                    ["skill"] = snapshot.Skill.Name,
                    ["original_path"] = snapshot.Path,
                    ["existed_before"] = snapshot.Existed,
                    ["snapshot_file"] = blobPath,
                    ["attributes"] = snapshot.Existed ? (int)snapshot.Attributes : null,
                    ["last_write_time_utc"] = snapshot.Existed
                        ? snapshot.LastWriteTimeUtc.ToString("O")
                        : null,
                    ["length"] = snapshot.Content.LongLength,
                });
            }

            var skillEntries = new JsonArray(skillStates.Values
                .OrderBy(state => state.Name, StringComparer.Ordinal)
                .Select(state => (JsonNode)new JsonObject
                {
                    ["name"] = state.Name,
                    ["directory"] = state.Directory,
                    ["directory_existed_before"] = state.DirectoryExistedBefore,
                })
                .ToArray());
            var manifest = new JsonObject
            {
                ["version"] = 1,
                ["complete"] = false,
                ["created_at_utc"] = DateTime.UtcNow.ToString("O"),
                ["failed_index"] = failedIndex,
                ["failed_action"] = failedOperation.Action,
                ["failed_skill"] = failedOperation.Name,
                ["skills"] = skillEntries,
                ["files"] = entries,
            };

            var manifestPath = Path.Combine(partialDirectory, "manifest.json");
            WriteAtomic(manifestPath, manifest.ToJsonString());

            var filesDirectory = Path.Combine(partialDirectory, "files");
            if (snapshots.Any(snapshot => snapshot.Existed))
            {
                Directory.CreateDirectory(filesDirectory);
                var filesError = RejectReparseComponents(partialDirectory, filesDirectory);
                if (filesError is not null)
                {
                    return new BatchRecoverySnapshot(
                        partialDirectory,
                        Complete: false,
                        filesError);
                }
            }

            for (var index = 0; index < snapshots.Count; index++)
            {
                var snapshot = snapshots[index];
                if (!snapshot.Existed)
                {
                    continue;
                }

                var target = Path.Combine(filesDirectory, $"{index:D4}.snapshot");
                var targetError = RejectReparseComponents(partialDirectory, target);
                if (targetError is not null)
                {
                    return new BatchRecoverySnapshot(
                        partialDirectory,
                        Complete: false,
                        targetError);
                }

                WriteAtomicBytes(target, snapshot.Content);
            }

            manifest["complete"] = true;
            WriteAtomic(manifestPath, manifest.ToJsonString());
            Directory.Move(partialDirectory, finalDirectory);
            partialDirectory = null;
            return new BatchRecoverySnapshot(finalDirectory, Complete: true, Error: null);
        }
        catch (Exception exception)
        {
            var retainedPath = partialDirectory is not null && Directory.Exists(partialDirectory)
                ? partialDirectory
                : finalDirectory is not null && Directory.Exists(finalDirectory)
                    ? finalDirectory
                    : null;
            return new BatchRecoverySnapshot(
                retainedPath,
                Complete: false,
                LLATIA.Trust.SecretRedactor.Redact(exception.Message));
        }
    }

    private IReadOnlyList<string> RollBackBatch(
        IReadOnlyDictionary<string, BatchSkillState> skillStates,
        IReadOnlyList<BatchFileSnapshot> snapshots)
    {
        var errors = new List<string>();
        foreach (var snapshot in snapshots.Reverse())
        {
            try
            {
                var pathError = RejectReparseComponents(
                    snapshot.Skill.SourceRoot,
                    snapshot.Path);
                if (pathError is not null)
                {
                    errors.Add($"{snapshot.Skill.Name}/{Path.GetFileName(snapshot.Path)}: {pathError}");
                    continue;
                }

                if (snapshot.Existed)
                {
                    WriteAtomicBytes(snapshot.Path, snapshot.Content);
                    File.SetAttributes(snapshot.Path, snapshot.Attributes & ~FileAttributes.ReparsePoint);
                    File.SetLastWriteTimeUtc(snapshot.Path, snapshot.LastWriteTimeUtc);
                }
                else if (File.Exists(snapshot.Path))
                {
                    var info = new FileInfo(snapshot.Path);
                    if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        errors.Add($"Refusing to remove reparse point created at '{snapshot.Path}'.");
                        continue;
                    }

                    File.Delete(snapshot.Path);
                    RemoveEmptyDirectoriesUpTo(
                        Path.GetDirectoryName(snapshot.Path),
                        snapshot.Skill.Directory);
                }
            }
            catch (Exception exception) when (
                exception is IOException
                    or UnauthorizedAccessException
                    or ArgumentException
                    or NotSupportedException)
            {
                errors.Add(
                    $"{snapshot.Skill.Name}/{Path.GetFileName(snapshot.Path)}: "
                    + LLATIA.Trust.SecretRedactor.Redact(exception.Message));
            }
        }

        foreach (var state in skillStates.Values.Reverse())
        {
            try
            {
                if (state.DirectoryExistedBefore)
                {
                    Directory.CreateDirectory(state.Directory);
                    continue;
                }

                var pathError = RejectReparseComponents(state.SourceRoot, state.Directory);
                if (pathError is not null)
                {
                    errors.Add($"{state.Name}: {pathError}");
                    continue;
                }

                if (Directory.Exists(state.Directory))
                {
                    if (Directory.EnumerateFileSystemEntries(state.Directory).Any())
                    {
                        errors.Add(
                            $"{state.Name}: rollback left unexpected files in '{state.Directory}'; directory was preserved.");
                    }
                    else
                    {
                        Directory.Delete(state.Directory);
                        RemoveEmptyParent(state.Directory, state.SourceRoot);
                    }
                }
            }
            catch (Exception exception) when (
                exception is IOException
                    or UnauthorizedAccessException
                    or ArgumentException
                    or NotSupportedException)
            {
                errors.Add(
                    $"{state.Name}: "
                    + LLATIA.Trust.SecretRedactor.Redact(exception.Message));
            }
        }

        _library.Refresh();
        return errors;
    }

    private string BuildBatchPendingDiff(IReadOnlyList<SkillManageOperation> operations)
    {
        var builder = new StringBuilder();
        builder.Append($"# Atomic skill batch ({operations.Count} operations)\n");
        for (var index = 0; index < operations.Count; index++)
        {
            var operation = operations[index];
            builder.Append("\n## [").Append(index).Append("] ")
                .Append(operation.Action).Append(" — ").Append(operation.Name);
            if (!string.IsNullOrWhiteSpace(operation.FilePath))
            {
                builder.Append('/').Append(operation.FilePath);
            }

            builder.Append('\n');
            if (operation.Action == "create")
            {
                builder.Append(operation.Content ?? "(missing content)").Append('\n');
            }
            else if (operation.Action == "write_file")
            {
                var diff = BuildPendingDiff(operation.ToRequest());
                builder.Append(diff.StartsWith("(write_file on missing skill", StringComparison.Ordinal)
                    ? UnifiedDiff(
                        string.Empty,
                        operation.FileContent ?? string.Empty,
                        $"{operation.Name}/{operation.FilePath ?? "(missing path)"}")
                    : diff);
            }
            else
            {
                builder.Append(BuildPendingDiff(operation.ToRequest())).Append('\n');
            }
        }

        return builder.ToString();
    }

    private static string BuildBatchGist(IReadOnlyList<SkillManageOperation> operations)
    {
        var actions = string.Join(", ", operations.Select(operation => operation.Action));
        var skills = string.Join(", ", operations
            .Select(operation => operation.Name)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal));
        return $"atomic batch ({operations.Count} ops: {actions}) on {skills}";
    }

    private static JsonObject BatchOperationSchema()
        => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["action"] = StringProperty(
                    "Action; delete is allowed only as the sole item.",
                    new JsonArray("create", "patch", "edit", "delete", "write_file", "remove_file")),
                ["name"] = StringProperty("Target skill name."),
                ["content"] = StringProperty("Full SKILL.md text for create/edit."),
                ["old_string"] = StringProperty("Text to find; uses the patch tool's matching semantics."),
                ["new_string"] = StringProperty("Patch replacement; empty deletes the match."),
                ["replace_all"] = new JsonObject { ["type"] = "boolean", ["default"] = false },
                ["category"] = StringProperty("Optional create category."),
                ["file_path"] = StringProperty(
                    "Path relative to the skill directory; no leading slash, never absolute. "
                    + "Supporting files use references/, templates/, scripts/, or assets/. Patch defaults to SKILL.md."),
                ["file_content"] = StringProperty("Content for write_file."),
                ["absorbed_into"] = StringProperty("Existing umbrella skill for a sole delete."),
            },
            ["required"] = new JsonArray("action", "name"),
        };

    private static IReadOnlyList<SkillManageOperation>? OperationsArgument(JsonObject arguments)
    {
        if (arguments["operations"] is not JsonArray operations)
        {
            return null;
        }

        var result = new List<SkillManageOperation>(operations.Count);
        foreach (var node in operations)
        {
            var operation = node as JsonObject ?? new JsonObject();
            result.Add(new SkillManageOperation
            {
                Action = StringArgument(operation, "action") ?? string.Empty,
                Name = StringArgument(operation, "name") ?? string.Empty,
                Content = NullableStringArgument(operation, "content"),
                Category = NullableStringArgument(operation, "category"),
                FilePath = NullableStringArgument(operation, "file_path"),
                FileContent = NullableStringArgument(operation, "file_content"),
                OldString = NullableStringArgument(operation, "old_string"),
                NewString = NullableStringArgument(operation, "new_string"),
                ReplaceAll = BooleanArgument(operation, "replace_all"),
                AbsorbedInto = NullableStringArgument(operation, "absorbed_into"),
            });
        }

        return result;
    }

    private static string NormalizeBatchTarget(SkillManageOperation operation)
    {
        if (operation.Action is "create" or "edit")
        {
            return "SKILL.md";
        }

        var raw = string.IsNullOrWhiteSpace(operation.FilePath)
            ? "SKILL.md"
            : operation.FilePath.Replace('\\', '/');
        var parts = raw.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => part != ".");
        var normalized = string.Join('/', parts);
        return OperatingSystem.IsWindows() ? normalized.ToUpperInvariant() : normalized;
    }

    private static StringComparer PathComparer()
        => OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static void WriteAtomicBytes(string path, byte[] content)
    {
        var directory = Path.GetDirectoryName(path)
            ?? throw new ArgumentException("The path must have a parent directory.", nameof(path));
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(
            directory,
            $".{Path.GetFileName(path)}.rollback.{Environment.ProcessId}.{Guid.NewGuid():N}");
        try
        {
            using (var stream = new FileStream(
                       temporary,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       4096,
                       FileOptions.WriteThrough))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static void RemoveEmptyDirectoriesUpTo(string? directory, string stopAt)
    {
        var stop = Path.GetFullPath(stopAt);
        var current = directory;
        while (!string.IsNullOrWhiteSpace(current)
               && IsStrictlyWithin(current, stop)
               && Directory.Exists(current)
               && !Directory.EnumerateFileSystemEntries(current).Any())
        {
            Directory.Delete(current);
            current = Path.GetDirectoryName(current);
        }
    }
}
