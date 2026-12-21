
using System.Collections;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Tools;
using YamlDotNet.Serialization;

namespace LLATIA.Agent.Skills;

public sealed record SkillManagerOptions
{
    public bool? GuardAgentCreated { get; init; }

    public bool? WriteApproval { get; init; }

    public IReadOnlySet<string>? ProtectedBuiltInSkills { get; init; }
}

public sealed partial class SkillManagerService
{
    public const int MaxNameLength = 64;
    public const int MaxDescriptionLength = 1024;
    public const int MaxSkillContentCharacters = 100_000;
    public const int MaxSkillFileBytes = 1_048_576;
    public const string BundledManifestFileName = BundledSkillSeeder.ManifestFileName;

    private static readonly HashSet<string> SupportedActions = new(
        ["create", "edit", "patch", "delete", "write_file", "remove_file"],
        StringComparer.Ordinal);

    private static readonly HashSet<string> AllowedSubdirectories = new(
        ["references", "templates", "scripts", "assets"],
        StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
    };

    private readonly SkillLibrary _library;
    private readonly SkillApprovalQueue _approvalQueue;
    private readonly SkillGuard _guard;
    private readonly bool _guardAgentCreated;
    private readonly bool _writeApproval;
    private readonly HashSet<string> _configuredProtectedSkills;
    private static readonly object MutationGate = new();

    public SkillManagerService(
        SkillLibrary library,
        SkillApprovalQueue? approvalQueue = null,
        SkillGuard? guard = null,
        SkillManagerOptions? options = null)
    {
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _approvalQueue = approvalQueue ?? new SkillApprovalQueue(library.AgentHomeDirectory);
        _guard = guard ?? new SkillGuard();
        options ??= new SkillManagerOptions();
        _guardAgentCreated = options.GuardAgentCreated
            ?? ReadBooleanSetting(library.AgentHomeDirectory, "guard_agent_created");
        _writeApproval = options.WriteApproval
            ?? ReadBooleanSetting(library.AgentHomeDirectory, "write_approval");
        _configuredProtectedSkills = new HashSet<string>(
            options.ProtectedBuiltInSkills ?? new HashSet<string>(),
            StringComparer.Ordinal);
    }

    public SkillApprovalQueue ApprovalQueue => _approvalQueue;

    public bool GuardAgentCreated => _guardAgentCreated;

    public bool WriteApproval => _writeApproval;

    public JsonObject Manage(SkillManageRequest request, bool approvedReplay = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (MutationGate)
        {
            return ManageCore(request, approvedReplay);
        }
    }

    private JsonObject ManageCore(SkillManageRequest request, bool approvedReplay)
    {
        var isBatch = request.Operations is not null;
        var action = (request.Action ?? string.Empty).Trim().ToLowerInvariant();
        var normalizedRequest = isBatch
            ? NormalizeBatchRequest(request)
            : request with
            {
                Action = action,
                Name = (request.Name ?? string.Empty).Trim(),
                Category = string.IsNullOrWhiteSpace(request.Category)
                    ? null
                    : request.Category.Trim(),
            };

        if (isBatch)
        {
            var validationError = ValidateBatchRequest(normalizedRequest.Operations!);
            if (validationError is not null)
            {
                return validationError;
            }
        }
        else if (!SupportedActions.Contains(action))
        {
            return Error(
                $"Unknown action '{request.Action}'. Use: create, edit, patch, delete, write_file, remove_file");
        }

        if (_writeApproval && !approvedReplay)
        {
            try
            {
                var gist = BuildGist(normalizedRequest);
                var pending = _approvalQueue.Stage(normalizedRequest, gist);
                return new JsonObject
                {
                    ["success"] = true,
                    ["staged"] = true,
                    ["pending_id"] = pending.Id,
                    ["gist"] = gist,
                    ["message"] =
                        "Write approval is enabled. Not yet saved — review with Skills.Pending/Diff, then Approve or Reject.",
                };
            }
            catch (IOException exception)
            {
                return Error($"Failed to stage pending skill write: {exception.Message}");
            }
            catch (UnauthorizedAccessException exception)
            {
                return Error($"Failed to stage pending skill write: {exception.Message}");
            }
        }

        JsonObject result;
        try
        {
            result = isBatch
                ? ManageBatch(normalizedRequest.Operations!)
                : ExecuteSingle(normalizedRequest);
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

        if (Succeeded(result))
        {
            _library.Refresh();
        }

        return result;
    }

    private JsonObject ExecuteSingle(SkillManageRequest request)
        => request.Action switch
        {
            "create" => Create(request),
            "edit" => Edit(request),
            "patch" => Patch(request),
            "delete" => Delete(request),
            "write_file" => WriteFile(request),
            "remove_file" => RemoveFile(request),
            _ => Error($"Unknown action '{request.Action}'."),
        };

    public void RegisterTool(ToolRegistry registry, bool allowOverride = false, IApprovalPipeline? approvals = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new ToolEntry(
            "skill_manage",
            "skills",
            Schema(),
            async (call, context, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var request = RequestFromArguments(call.Arguments);
                if (approvals is not null)
                {
                    var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(call.RawArguments)));
                    var decision = await approvals.RequestAsync(new ApprovalRequest(context.SessionId,
                        "skill_manage:" + fingerprint, "Save reusable Agent Skills", $"{request.Action}: {request.Name}",
                        IsCron: context.IsCron, AllowPermanent: false, ToolName: call.Name, ToolCallId: call.Id,
                        ForceOnce: context.RequireExplicitMutationApproval), cancellationToken).ConfigureAwait(false);
                    if (!decision.Approved) return new ToolResult(decision.Message ?? "Skill mutation was not approved.", IsError: true);
                }
                var payload = Manage(request, approvedReplay: approvals is not null);
                return new ToolResult(
                    payload.ToJsonString(JsonOptions),
                    IsError: !Succeeded(payload));
            },
            Description: "Atomically create, patch, edit, delete, or manage supporting files for reusable skills.",
            Emoji: "📝"),
            allowOverride);
    }

    public string BuildPendingDiff(SkillManageRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Operations is not null)
        {
            return BuildBatchPendingDiff(request.Operations);
        }

        var action = request.Action.Trim().ToLowerInvariant();
        if (action == "create")
        {
            return request.Content ?? string.Empty;
        }

        _library.Refresh();
        if (!_library.TryGet(request.Name, out var document))
        {
            return $"({action} on missing skill '{request.Name}')";
        }

        if (action == "remove_file")
        {
            return $"remove file: {request.FilePath} from skill '{request.Name}'";
        }

        if (action == "delete")
        {
            return $"delete skill '{request.Name}'";
        }

        var relative = action == "edit"
            ? "SKILL.md"
            : string.IsNullOrWhiteSpace(request.FilePath)
                ? "SKILL.md"
                : request.FilePath!;
        string current = string.Empty;
        var targetError = ResolveTarget(document.SkillDirectory, relative, allowSkillDocument: true, out var target);
        if (targetError is null && File.Exists(target))
        {
            try
            {
                current = File.ReadAllText(target, Encoding.UTF8);
            }
            catch (IOException)
            {
            }
        }

        string proposed;
        if (action == "edit")
        {
            proposed = request.Content ?? string.Empty;
        }
        else if (action == "write_file")
        {
            proposed = request.FileContent ?? string.Empty;
        }
        else if (action == "patch")
        {
            var fuzzy = FuzzyTextMatcher.FindAndReplace(
                current,
                request.OldString ?? string.Empty,
                request.NewString ?? string.Empty,
                request.ReplaceAll);
            proposed = fuzzy.Success
                ? fuzzy.Content
                : $"(patch {JsonSerializer.Serialize(request.OldString)} → {JsonSerializer.Serialize(request.NewString)})";
        }
        else
        {
            return $"({action} on '{request.Name}')";
        }

        return UnifiedDiff(current, proposed, relative.Replace('\\', '/'));
    }

    public static JsonObject Schema()
        => new()
        {
            ["name"] = "skill_manage",
            ["description"] =
                "Create, update, or delete reusable skills. Use one atomic operations[] call; "
                + "a single change is an array of one. Legacy flat calls remain accepted. "
                + "Prefer patch for focused edits; skill_view shows existing content and linked files.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["operations"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["description"] =
                            "One to 20 ordered operations. Every item names its skill; the whole batch rolls back on failure.",
                        ["minItems"] = 1,
                        ["maxItems"] = MaxBatchOperations,
                        ["items"] = BatchOperationSchema(),
                    },
                    ["action"] = StringProperty(
                        "Single-operation compatibility action.",
                        new JsonArray("create", "patch", "edit", "delete", "write_file", "remove_file")),
                    ["name"] = StringProperty(
                        "Single-operation skill name; lowercase letters, numbers, hyphens, dots, or underscores; max 64 chars."),
                    ["content"] = StringProperty(
                        "Full SKILL.md text for create/edit."),
                    ["old_string"] = StringProperty(
                        "Text to find for patch; uses the patch tool's matching semantics."),
                    ["new_string"] = StringProperty(
                        "Patch replacement; empty deletes the match."),
                    ["replace_all"] = new JsonObject
                    {
                        ["type"] = "boolean",
                        ["description"] = "Replace every patch match.",
                        ["default"] = false,
                    },
                    ["category"] = StringProperty(
                        "Optional safe category directory for create."),
                    ["file_path"] = StringProperty(
                        "Path relative to the skill directory; no leading slash, never absolute. "
                        + "Supporting files use references/, templates/, scripts/, or assets/. Patch defaults to SKILL.md."),
                    ["file_content"] = StringProperty(
                        "Content for write_file."),
                    ["absorbed_into"] = StringProperty(
                        "Optional existing umbrella skill name when delete follows consolidation."),
                },
                ["anyOf"] = new JsonArray
                {
                    new JsonObject { ["required"] = new JsonArray("operations") },
                    new JsonObject { ["required"] = new JsonArray("action", "name") },
                },
            },
        };

    private JsonObject Create(SkillManageRequest request)
    {
        var nameError = ValidateName(request.Name);
        if (nameError is not null)
        {
            return Error(nameError);
        }

        var categoryError = ValidateCategory(request.Category);
        if (categoryError is not null)
        {
            return Error(categoryError);
        }

        if (request.Content is null)
        {
            return Error("content is required for 'create'. Provide the full SKILL.md text (frontmatter + body).");
        }

        var contentError = ValidateSkillContent(request.Content);
        if (contentError is not null)
        {
            return Error(contentError);
        }

        _library.Refresh();
        if (_library.TryGet(request.Name, out var existing))
        {
            return Error($"A skill named '{request.Name}' already exists at {existing.SkillDirectory}.");
        }

        var parent = string.IsNullOrWhiteSpace(request.Category)
            ? _library.LocalSkillsDirectory
            : Path.Combine(_library.LocalSkillsDirectory, request.Category);
        var skillDirectory = Path.GetFullPath(Path.Combine(parent, request.Name));
        if (!IsStrictlyWithin(skillDirectory, _library.LocalSkillsDirectory))
        {
            return Error("The requested skill path escapes AgentHome/skills.");
        }

        var pathError = RejectReparseComponents(_library.LocalSkillsDirectory, skillDirectory);
        if (pathError is not null)
        {
            return Error(pathError);
        }

        if (Directory.Exists(skillDirectory)
            && Directory.EnumerateFileSystemEntries(skillDirectory).Any())
        {
            return Error($"The target directory already exists and is not empty: {skillDirectory}");
        }

        Directory.CreateDirectory(skillDirectory);
        var skillFile = Path.Combine(skillDirectory, "SKILL.md");
        WriteAtomic(skillFile, request.Content);
        var guardFailure = ScanAfterWrite(skillDirectory);
        if (guardFailure is not null)
        {
            Directory.Delete(skillDirectory, recursive: true);
            RemoveEmptyParent(skillDirectory, _library.LocalSkillsDirectory);
            return guardFailure;
        }

        var result = new JsonObject
        {
            ["success"] = true,
            ["message"] = $"Skill '{request.Name}' created.",
            ["path"] = Path.GetRelativePath(_library.LocalSkillsDirectory, skillDirectory)
                .Replace(Path.DirectorySeparatorChar, '/'),
            ["skill_md"] = skillFile,
            ["hint"] =
                $"To add supporting files, call skill_manage(action='write_file', name='{request.Name}', file_path='references/example.md', file_content='...').",
        };
        if (request.Category is not null)
        {
            result["category"] = request.Category;
        }

        return result;
    }

    private JsonObject Edit(SkillManageRequest request)
    {
        if (request.Content is null)
        {
            return Error("content is required for 'edit'. Provide the full updated SKILL.md text.");
        }

        var contentError = ValidateSkillContent(request.Content);
        if (contentError is not null)
        {
            return Error(contentError);
        }

        var existingError = FindExisting(request.Name, out var document);
        if (existingError is not null)
        {
            return Error(existingError);
        }

        var skillFile = document.SkillFilePath;
        var original = File.ReadAllText(skillFile, Encoding.UTF8);
        WriteAtomic(skillFile, request.Content);
        var guardFailure = ScanAfterWrite(document.SkillDirectory);
        if (guardFailure is not null)
        {
            WriteAtomic(skillFile, original);
            return guardFailure;
        }

        return Success($"Skill '{request.Name}' updated (full rewrite).", document.SkillDirectory);
    }

    private JsonObject Patch(SkillManageRequest request)
    {
        if (string.IsNullOrEmpty(request.OldString))
        {
            return Error("old_string is required for 'patch'. Provide the text to find.");
        }

        if (request.NewString is null)
        {
            return Error("new_string is required for 'patch'. Use an empty string to delete matched text.");
        }

        var existingError = FindExisting(request.Name, out var document);
        if (existingError is not null)
        {
            return Error(existingError);
        }

        var relative = string.IsNullOrWhiteSpace(request.FilePath) ? "SKILL.md" : request.FilePath;
        var targetError = ResolveTarget(
            document.SkillDirectory,
            relative!,
            allowSkillDocument: true,
            out var target);
        if (targetError is not null)
        {
            return Error(targetError);
        }

        if (!File.Exists(target))
        {
            return Error($"File not found: {relative}");
        }

        var content = File.ReadAllText(target, Encoding.UTF8);
        var fuzzy = FuzzyTextMatcher.FindAndReplace(
            content,
            request.OldString,
            request.NewString,
            request.ReplaceAll);
        if (!fuzzy.Success)
        {
            var hint = FuzzyTextMatcher.FormatNoMatchHint(
                fuzzy.Error,
                fuzzy.MatchCount,
                request.OldString,
                content);
            return new JsonObject
            {
                ["success"] = false,
                ["error"] = fuzzy.Error + hint,
                ["file_preview"] = content.Length <= 500 ? content : content[..500] + "...",
            };
        }

        var sizeError = ValidateContentSize(fuzzy.Content, relative!);
        if (sizeError is not null)
        {
            return Error(sizeError);
        }

        if (string.Equals(relative, "SKILL.md", StringComparison.Ordinal))
        {
            var structureError = ValidateFrontmatter(fuzzy.Content);
            if (structureError is not null)
            {
                return Error($"Patch would break SKILL.md structure: {structureError}");
            }
        }

        WriteAtomic(target, fuzzy.Content);
        var guardFailure = ScanAfterWrite(document.SkillDirectory);
        if (guardFailure is not null)
        {
            WriteAtomic(target, content);
            return guardFailure;
        }

        return new JsonObject
        {
            ["success"] = true,
            ["message"] =
                $"Patched {relative} in skill '{request.Name}' ({fuzzy.MatchCount} replacement{(fuzzy.MatchCount == 1 ? string.Empty : "s")}).",
            ["strategy"] = fuzzy.Strategy,
            ["replacements"] = fuzzy.MatchCount,
        };
    }

    private JsonObject Delete(SkillManageRequest request)
    {
        var existingError = FindExisting(request.Name, out var document);
        if (existingError is not null)
        {
            return Error(existingError);
        }

        if (ProtectedSkills().Contains(document.Metadata.Name))
        {
            return Error(
                $"Refusing to delete bundled built-in skill '{document.Metadata.Name}'. Seeded skills are protected from deletion.");
        }

        var absorbed = request.AbsorbedInto?.Trim();
        if (!string.IsNullOrEmpty(absorbed))
        {
            if (string.Equals(absorbed, request.Name, StringComparison.Ordinal))
            {
                return Error($"absorbed_into='{absorbed}' cannot equal the skill being deleted.");
            }

            _library.Refresh();
            if (!_library.TryGet(absorbed, out _))
            {
                return Error(
                    $"absorbed_into='{absorbed}' does not exist. Create or patch the umbrella skill first.");
            }
        }

        var safeError = ValidateExistingSkillPath(document);
        if (safeError is not null)
        {
            return Error(safeError);
        }

        Directory.Delete(document.SkillDirectory, recursive: true);
        RemoveEmptyParent(document.SkillDirectory, document.SourceRoot);
        var message = $"Skill '{request.Name}' deleted.";
        if (!string.IsNullOrEmpty(absorbed))
        {
            message += $" Content absorbed into '{absorbed}'.";
        }

        return new JsonObject
        {
            ["success"] = true,
            ["message"] = message,
        };
    }

    private JsonObject WriteFile(SkillManageRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.FilePath))
        {
            return Error("file_path is required for 'write_file'. Example: 'references/api-guide.md'");
        }

        if (request.FileContent is null)
        {
            return Error("file_content is required for 'write_file'.");
        }

        var bytes = Encoding.UTF8.GetByteCount(request.FileContent);
        if (bytes > MaxSkillFileBytes)
        {
            return Error(
                $"File content is {bytes:N0} bytes (limit: {MaxSkillFileBytes:N0} bytes / 1 MiB). Consider splitting it.");
        }

        var sizeError = ValidateContentSize(request.FileContent, request.FilePath);
        if (sizeError is not null)
        {
            return Error(sizeError);
        }

        var existingError = FindExisting(request.Name, out var document);
        if (existingError is not null)
        {
            return Error(existingError + " Create it first with action='create'.");
        }

        var targetError = ResolveTarget(
            document.SkillDirectory,
            request.FilePath,
            allowSkillDocument: false,
            out var target);
        if (targetError is not null)
        {
            return Error(targetError);
        }

        if (Directory.Exists(target))
        {
            return Error($"Provide a file path, not a directory: '{request.FilePath}'.");
        }

        var existed = File.Exists(target);
        var original = existed ? File.ReadAllText(target, Encoding.UTF8) : null;
        WriteAtomic(target, request.FileContent);
        var guardFailure = ScanAfterWrite(document.SkillDirectory);
        if (guardFailure is not null)
        {
            if (existed)
            {
                WriteAtomic(target, original!);
            }
            else
            {
                File.Delete(target);
                RemoveEmptyParent(target, document.SkillDirectory);
            }

            return guardFailure;
        }

        return Success(
            $"File '{request.FilePath}' written to skill '{request.Name}'.",
            target);
    }

    private JsonObject RemoveFile(SkillManageRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.FilePath))
        {
            return Error("file_path is required for 'remove_file'.");
        }

        var existingError = FindExisting(request.Name, out var document);
        if (existingError is not null)
        {
            return Error(existingError);
        }

        var targetError = ResolveTarget(
            document.SkillDirectory,
            request.FilePath,
            allowSkillDocument: false,
            out var target);
        if (targetError is not null)
        {
            return Error(targetError);
        }

        if (!File.Exists(target))
        {
            var available = new JsonArray();
            foreach (var file in EnumerateSupportingFiles(document.SkillDirectory))
            {
                available.Add(file);
            }

            return new JsonObject
            {
                ["success"] = false,
                ["error"] = $"File '{request.FilePath}' not found in skill '{request.Name}'.",
                ["available_files"] = available.Count == 0 ? null : available,
            };
        }

        File.Delete(target);
        RemoveEmptyParent(target, document.SkillDirectory);
        return new JsonObject
        {
            ["success"] = true,
            ["message"] = $"File '{request.FilePath}' removed from skill '{request.Name}'.",
        };
    }

    private string? FindExisting(string name, out SkillDocument document)
    {
        document = null!;
        var nameError = ValidateName(name);
        if (nameError is not null)
        {
            return nameError;
        }

        _library.Refresh();
        if (!_library.TryGet(name, out document))
        {
            return $"Skill '{name}' not found. Use skills_list to see available skills.";
        }

        return ValidateExistingSkillPath(document);
    }

    private static string? ValidateExistingSkillPath(SkillDocument document)
    {
        var root = Path.GetFullPath(document.SourceRoot);
        var directory = Path.GetFullPath(document.SkillDirectory);
        if (!IsStrictlyWithin(directory, root))
        {
            return $"Refusing to modify '{directory}': the skill is not strictly inside its skills root.";
        }

        if (!Directory.Exists(directory))
        {
            return $"Skill directory does not exist: {directory}";
        }

        return RejectReparseComponents(root, directory);
    }

    private static string? ResolveTarget(
        string skillDirectory,
        string filePath,
        bool allowSkillDocument,
        out string target)
    {
        target = string.Empty;
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return "file_path is required.";
        }

        if (Path.IsPathRooted(filePath)
            || filePath.Split(['/', '\\']).Any(segment => segment == ".."))
        {
            return "Path traversal ('..') and absolute paths are not allowed.";
        }

        var normalized = filePath.Replace('\\', '/');
        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (allowSkillDocument
            && parts.Length == 1
            && string.Equals(parts[0], "SKILL.md", StringComparison.Ordinal))
        {
            target = Path.Combine(Path.GetFullPath(skillDirectory), "SKILL.md");
        }
        else
        {
            if (parts.Length < 2 || !AllowedSubdirectories.Contains(parts[0]))
            {
                return
                    $"File must be under one of: {string.Join(", ", AllowedSubdirectories.Order())}. Got: '{filePath}'";
            }

            target = Path.GetFullPath(Path.Combine(skillDirectory, Path.Combine(parts)));
        }

        var root = Path.GetFullPath(skillDirectory);
        if (!IsStrictlyWithin(target, root))
        {
            return "The requested file escapes the skill directory.";
        }

        return RejectReparseComponents(root, target);
    }

    private JsonObject? ScanAfterWrite(string skillDirectory)
    {
        if (!_guardAgentCreated)
        {
            return null;
        }

        SkillGuardResult scan;
        try
        {
            scan = _guard.Scan(skillDirectory);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        if (!scan.BlocksAgentCreatedWrite)
        {
            return null;
        }

        var findings = new JsonArray();
        foreach (var item in scan.Findings)
        {
            findings.Add(new JsonObject
            {
                ["pattern_id"] = item.PatternId,
                ["severity"] = item.Severity,
                ["category"] = item.Category,
                ["file"] = item.File,
                ["line"] = item.Line,
                ["match"] = item.Match,
                ["description"] = item.Description,
            });
        }

        return new JsonObject
        {
            ["success"] = false,
            ["error"] = $"Security scan blocked this skill (dangerous verdict): {scan.Summary}",
            ["guard"] = new JsonObject
            {
                ["verdict"] = "dangerous",
                ["findings"] = findings,
            },
        };
    }

    private HashSet<string> ProtectedSkills()
    {
        var result = new HashSet<string>(_configuredProtectedSkills, StringComparer.Ordinal);
        var manifestPath = Path.Combine(_library.LocalSkillsDirectory, BundledManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return result;
        }

        try
        {
            foreach (var rawLine in File.ReadAllLines(manifestPath, Encoding.UTF8))
            {
                var line = rawLine.Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                var separator = line.IndexOf(':');
                var name = (separator < 0 ? line : line[..separator]).Trim();
                if (name.Length > 0)
                {
                    result.Add(name);
                }
            }
        }
        catch (IOException)
        {
        }

        return result;
    }

    private static string? ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Skill name is required.";
        }

        if (name.Length > MaxNameLength)
        {
            return $"Skill name exceeds {MaxNameLength} characters.";
        }

        return ValidNameRegex().IsMatch(name)
            ? null
            : $"Invalid skill name '{name}'. Use lowercase letters, numbers, hyphens, dots, and underscores. Must start with a letter or digit.";
    }

    private static string? ValidateCategory(string? category)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            return null;
        }

        if (category.Contains('/') || category.Contains('\\'))
        {
            return $"Invalid category '{category}'. Categories must be one safe directory name.";
        }

        if (category.Length > MaxNameLength)
        {
            return $"Category exceeds {MaxNameLength} characters.";
        }

        return ValidNameRegex().IsMatch(category)
            ? null
            : $"Invalid category '{category}'. Use lowercase letters, numbers, hyphens, dots, and underscores.";
    }

    private static string? ValidateSkillContent(string content)
        => ValidateContentSize(content, "SKILL.md") ?? ValidateFrontmatter(content);

    private static string? ValidateContentSize(string content, string label)
        => content.Length <= MaxSkillContentCharacters
            ? null
            : $"{label} content is {content.Length:N0} characters (limit: {MaxSkillContentCharacters:N0}). Consider splitting it into supporting files.";

    private static string? ValidateFrontmatter(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return "Content cannot be empty.";
        }

        if (!content.StartsWith("---", StringComparison.Ordinal))
        {
            return "SKILL.md must start with YAML frontmatter (---). See existing skills for format.";
        }

        var closing = FrontmatterClosingRegex().Match(content, 3);
        if (!closing.Success)
        {
            return "SKILL.md frontmatter is not closed. Ensure you have a closing '---' line.";
        }

        object? parsed;
        try
        {
            parsed = new DeserializerBuilder().Build().Deserialize<object>(content[3..closing.Index]);
        }
        catch (Exception exception) when (exception is YamlDotNet.Core.YamlException or InvalidOperationException)
        {
            return "YAML frontmatter parse error: "
                + LLATIA.Trust.SecretRedactor.Redact(exception.Message);
        }

        var mapping = ToStringMapping(parsed);
        if (mapping is null)
        {
            return "Frontmatter must be a YAML mapping (key: value pairs).";
        }

        if (!mapping.ContainsKey("name"))
        {
            return "Frontmatter must include 'name' field.";
        }

        if (!mapping.TryGetValue("description", out var description))
        {
            return "Frontmatter must include 'description' field.";
        }

        if ((description?.ToString() ?? string.Empty).Length > MaxDescriptionLength)
        {
            return $"Description exceeds {MaxDescriptionLength} characters.";
        }

        var body = content[(closing.Index + closing.Length)..].Trim();
        return body.Length == 0
            ? "SKILL.md must have content after the frontmatter (instructions, procedures, etc.)."
            : null;
    }

    private static Dictionary<string, object?>? ToStringMapping(object? value)
    {
        if (value is not IDictionary dictionary)
        {
            return null;
        }

        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in dictionary)
        {
            if (entry.Key is not null)
            {
                result[entry.Key.ToString() ?? string.Empty] = entry.Value;
            }
        }

        return result;
    }

    private static string? RejectReparseComponents(string root, string target)
    {
        var fullRoot = Path.GetFullPath(root);
        var fullTarget = Path.GetFullPath(target);
        if (!IsWithinOrEqual(fullTarget, fullRoot))
        {
            return "The requested path escapes its safe root.";
        }

        var current = fullRoot;
        if (Directory.Exists(current)
            && new DirectoryInfo(current).Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return $"Refusing to modify '{target}': the skills root is a symlink or junction.";
        }

        var relative = Path.GetRelativePath(fullRoot, fullTarget);
        foreach (var segment in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            FileSystemInfo? info = Directory.Exists(current)
                ? new DirectoryInfo(current)
                : File.Exists(current)
                    ? new FileInfo(current)
                    : null;
            if (info?.Attributes.HasFlag(FileAttributes.ReparsePoint) == true)
            {
                return $"Refusing to modify '{target}': path component '{current}' is a symlink or junction.";
            }
        }

        return null;
    }

    private static bool IsStrictlyWithin(string path, string root)
        => !PathsEqual(path, root) && IsWithinOrEqual(path, root);

    private static bool IsWithinOrEqual(string path, string root)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }

    private static bool PathsEqual(string first, string second)
        => string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static void WriteAtomic(string path, string content)
    {
        var directory = Path.GetDirectoryName(path)
            ?? throw new ArgumentException("The path must have a parent directory.", nameof(path));
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(
            directory,
            $".{Path.GetFileName(path)}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}");
        try
        {
            using (var stream = new FileStream(
                       temporary,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       4096,
                       FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true))
            {
                writer.Write(content);
                writer.Flush();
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

    private static void RemoveEmptyParent(string path, string stopAt)
    {
        var parent = Path.GetDirectoryName(path);
        if (parent is null || PathsEqual(parent, stopAt) || !Directory.Exists(parent))
        {
            return;
        }

        if (!Directory.EnumerateFileSystemEntries(parent).Any())
        {
            Directory.Delete(parent);
        }
    }

    private static IReadOnlyList<string> EnumerateSupportingFiles(string skillDirectory)
    {
        var result = new List<string>();
        foreach (var subdirectory in AllowedSubdirectories.Order(StringComparer.Ordinal))
        {
            var root = Path.Combine(skillDirectory, subdirectory);
            if (!Directory.Exists(root)
                || new DirectoryInfo(root).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                continue;
            }

            var pending = new Stack<DirectoryInfo>();
            pending.Push(new DirectoryInfo(root));
            while (pending.TryPop(out var directory))
            {
                FileSystemInfo[] entries;
                try
                {
                    entries = directory.GetFileSystemInfos();
                }
                catch (IOException)
                {
                    continue;
                }
                catch (UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var entry in entries.OrderBy(item => item.Name, StringComparer.Ordinal))
                {
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        continue;
                    }

                    if (entry is DirectoryInfo child)
                    {
                        pending.Push(child);
                    }
                    else if (entry is FileInfo file)
                    {
                        result.Add(Path.GetRelativePath(skillDirectory, file.FullName)
                            .Replace(Path.DirectorySeparatorChar, '/'));
                    }
                }
            }
        }

        return result;
    }

    private static string BuildGist(SkillManageRequest request)
    {
        if (request.Operations is { } operations)
        {
            return BuildBatchGist(operations);
        }

        var name = request.Name;
        return request.Action switch
        {
            "create" => $"create '{name}'{DescriptionGist(request.Content)} ({ContentSize(request.Content)})",
            "edit" => $"rewrite '{name}'{DescriptionGist(request.Content)} ({ContentSize(request.Content)})",
            "patch" =>
                $"patch '{name}' {request.FilePath ?? "SKILL.md"} (+{LineCount(request.NewString)}/-{LineCount(request.OldString)} lines)",
            "write_file" => $"write {request.FilePath} in '{name}'",
            "remove_file" => $"remove {request.FilePath} from '{name}'",
            "delete" => $"delete skill '{name}'",
            _ => $"{request.Action} '{name}'",
        };
    }

    private static string DescriptionGist(string? content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return string.Empty;
        }

        var match = DescriptionRegex().Match(content);
        if (!match.Success)
        {
            return string.Empty;
        }

        var description = match.Groups[1].Value.Trim().Trim('\'', '"');
        return description.Length == 0
            ? string.Empty
            : " — " + (description.Length <= 140 ? description : description[..140]);
    }

    private static string ContentSize(string? content)
        => (content?.Length ?? 0) >= 1024
            ? $"{(content!.Length / 1024) + 1} KB"
            : $"{content?.Length ?? 0} chars";

    private static int LineCount(string? content)
        => string.IsNullOrEmpty(content) ? 0 : content.Count(character => character == '\n') + 1;

    private static string UnifiedDiff(string current, string proposed, string label)
    {
        if (string.Equals(current, proposed, StringComparison.Ordinal))
        {
            return "(no textual change)";
        }

        var oldLines = NormalizeLines(current);
        var newLines = NormalizeLines(proposed);
        var builder = new StringBuilder();
        builder.Append("--- a/").Append(label).Append('\n');
        builder.Append("+++ b/").Append(label).Append('\n');
        builder.Append("@@ -1,").Append(oldLines.Length)
            .Append(" +1,").Append(newLines.Length).Append(" @@\n");
        foreach (var line in oldLines)
        {
            builder.Append('-').Append(line).Append('\n');
        }

        foreach (var line in newLines)
        {
            builder.Append('+').Append(line).Append('\n');
        }

        return builder.ToString();
    }

    private static string[] NormalizeLines(string value)
    {
        var normalized = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (normalized.EndsWith('\n'))
        {
            normalized = normalized[..^1];
        }

        return normalized.Length == 0 ? [] : normalized.Split('\n');
    }

    private static SkillManageRequest RequestFromArguments(JsonObject arguments)
        => new()
        {
            Action = StringArgument(arguments, "action") ?? string.Empty,
            Name = StringArgument(arguments, "name") ?? string.Empty,
            Content = NullableStringArgument(arguments, "content"),
            Category = NullableStringArgument(arguments, "category"),
            FilePath = NullableStringArgument(arguments, "file_path"),
            FileContent = NullableStringArgument(arguments, "file_content"),
            OldString = NullableStringArgument(arguments, "old_string"),
            NewString = NullableStringArgument(arguments, "new_string"),
            ReplaceAll = BooleanArgument(arguments, "replace_all"),
            AbsorbedInto = NullableStringArgument(arguments, "absorbed_into"),
            Operations = OperationsArgument(arguments),
        };

    private static string? StringArgument(JsonObject arguments, string name)
    {
        var value = NullableStringArgument(arguments, name);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string? NullableStringArgument(JsonObject arguments, string name)
        => arguments[name] is JsonValue value && value.TryGetValue<string>(out var result)
            ? result
            : null;

    private static bool BooleanArgument(JsonObject arguments, string name)
        => arguments[name] is JsonValue value
           && value.TryGetValue<bool>(out var result)
           && result;

    private static JsonObject StringProperty(string description, JsonArray? values = null)
    {
        var result = new JsonObject
        {
            ["type"] = "string",
            ["description"] = description,
        };
        if (values is not null)
        {
            result["enum"] = values;
        }

        return result;
    }

    private static JsonObject Success(string message, string path)
        => new()
        {
            ["success"] = true,
            ["message"] = message,
            ["path"] = path,
        };

    private static JsonObject Error(string message)
        => new()
        {
            ["success"] = false,
            ["error"] = LLATIA.Trust.SecretRedactor.Redact(message),
        };

    private static bool Succeeded(JsonObject payload)
        => payload["success"] is JsonValue value
           && value.TryGetValue<bool>(out var success)
           && success;

    private static bool ReadBooleanSetting(string agentHomeDirectory, string key)
    {
        var path = Path.Combine(agentHomeDirectory, "config.yaml");
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var root = new DeserializerBuilder().Build().Deserialize<object>(
                File.ReadAllText(path, Encoding.UTF8));
            var mapping = ToStringMapping(root);
            var skills = mapping is not null && mapping.TryGetValue("skills", out var rawSkills)
                ? ToStringMapping(rawSkills)
                : null;
            return skills is not null
                   && skills.TryGetValue(key, out var raw)
                   && IsTruthy(raw);
        }
        catch (Exception exception) when (exception is IOException or YamlDotNet.Core.YamlException)
        {
            return false;
        }
    }

    private static bool IsTruthy(object? value)
        => value switch
        {
            bool flag => flag,
            byte number => number != 0,
            short number => number != 0,
            int number => number != 0,
            long number => number != 0,
            string text => text.Trim().ToLowerInvariant() is
                "on" or "true" or "yes" or "1" or "approve" or "enabled",
            _ => false,
        };

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidNameRegex();

    [GeneratedRegex("\\n---\\s*\\n", RegexOptions.CultureInvariant)]
    private static partial Regex FrontmatterClosingRegex();

    [GeneratedRegex("^description:\\s*(.+)$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex DescriptionRegex();
}

public sealed class SkillsApi
{
    private readonly SkillManagerService _manager;
    private readonly SkillApprovalQueue _queue;

    public SkillsApi(SkillManagerService manager)
    {
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        _queue = manager.ApprovalQueue;
    }

    public IReadOnlyList<SkillPendingWrite> Pending() => _queue.Pending();

    public string Diff(string pendingId)
    {
        var record = _queue.Get(pendingId);
        return record is null
            ? $"No pending skill write with id '{pendingId}'."
            : $"# Pending skill write {record.Id}: {record.Summary}\n\n"
              + _manager.BuildPendingDiff(record.Payload);
    }

    public JsonObject Approve(string pendingId)
    {
        var record = _queue.Get(pendingId);
        if (record is null)
        {
            return new JsonObject
            {
                ["success"] = false,
                ["error"] = $"No pending skill write with id '{pendingId}'.",
            };
        }

        var result = _manager.Manage(record.Payload, approvedReplay: true);
        if (result["success"] is JsonValue value
            && value.TryGetValue<bool>(out var success)
            && success)
        {
            _queue.Reject(pendingId);
            result["pending_id"] = pendingId;
            result["approved"] = true;
        }

        return result;
    }

    public JsonObject Reject(string pendingId)
        => _queue.Reject(pendingId)
            ? new JsonObject
            {
                ["success"] = true,
                ["rejected"] = true,
                ["pending_id"] = pendingId,
                ["message"] = $"Rejected pending skill write '{pendingId}'.",
            }
            : new JsonObject
            {
                ["success"] = false,
                ["error"] = $"No pending skill write with id '{pendingId}'.",
            };
}
