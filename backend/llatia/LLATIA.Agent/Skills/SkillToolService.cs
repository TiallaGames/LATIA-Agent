
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Tools;

namespace LLATIA.Agent.Skills;

public sealed class SkillToolService
{
    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private static readonly HashSet<string> OtherReadableExtensions = new(
        [".md", ".py", ".yaml", ".yml", ".json", ".tex", ".sh"],
        StringComparer.OrdinalIgnoreCase);

    private readonly SkillLibrary _library;

    public SkillToolService(SkillLibrary library)
    {
        _library = library ?? throw new ArgumentNullException(nameof(library));
    }

    public SkillLibrary Library => _library;

    public JsonObject List(string? category = null)
    {
        Directory.CreateDirectory(_library.LocalSkillsDirectory);
        _library.Refresh();
        var documents = _library.ListVisible()
            .Where(document => string.IsNullOrWhiteSpace(category)
                || string.Equals(
                    document.Metadata.DirectoryCategory,
                    category.Trim(),
                    StringComparison.Ordinal))
            .OrderBy(document => document.Metadata.DirectoryCategory ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(document => document.Metadata.Name, StringComparer.Ordinal)
            .ToArray();
        var skills = new JsonArray();
        foreach (var document in documents)
        {
            skills.Add(new JsonObject
            {
                ["name"] = document.Metadata.Name,
                ["description"] = document.Metadata.Description,
                ["category"] = document.Metadata.DirectoryCategory,
                ["source"] = Source(document),
            });
        }

        var categories = new JsonArray(documents
            .Select(document => document.Metadata.DirectoryCategory)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(value => (JsonNode?)JsonValue.Create(value))
            .ToArray<JsonNode?>());
        var payload = new JsonObject
        {
            ["success"] = true,
            ["skills"] = skills,
            ["categories"] = categories,
        };
        if (documents.Length == 0)
        {
            payload["message"] = _library.Documents.Count == 0
                ? $"No skills found. Skills directory created at {_library.LocalSkillsDirectory}"
                : "No skills found in the requested category.";
        }
        else
        {
            payload["count"] = documents.Length;
            payload["hint"] =
                "Use skill_view(name) to see full content, tags, and linked files";
        }

        return payload;
    }

    public JsonObject View(string name, string? filePath = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Error("A skill name is required.");
        }

        _library.Refresh();
        if (!_library.TryGet(name, out var document))
        {
            return new JsonObject
            {
                ["success"] = false,
                ["error"] = $"Skill '{name}' not found.",
                ["available_skills"] = new JsonArray(_library.ListVisible()
                    .Take(20)
                    .Select(item => JsonValue.Create(item.Metadata.Name))
                    .ToArray<JsonNode?>()),
                ["hint"] = "Use skills_list to see all available skills",
            };
        }

        if (!document.IsPlatformCompatible)
        {
            return new JsonObject
            {
                ["success"] = false,
                ["error"] = $"Skill '{document.Metadata.Name}' is not supported on this platform.",
                ["readiness_status"] = "unsupported",
            };
        }

        if (_library.IsDisabled(document.Metadata.Name))
        {
            return Error(
                $"Skill '{document.Metadata.Name}' is disabled. Enable it in skills.disabled or inspect the files directly on disk.");
        }

        return string.IsNullOrWhiteSpace(filePath)
            ? ViewMain(document)
            : ViewFile(document, filePath);
    }

    public void RegisterTools(ToolRegistry registry, bool allowOverride = false)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new ToolEntry(
            "skills_list",
            "skills",
            SkillsListSchema(),
            (call, _, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var payload = List(StringArgument(call.Arguments, "category"));
                return ValueTask.FromResult(Result(payload));
            },
            Description: "List available skills (name + description). Use skill_view(name) to load full content.",
            Emoji: "📚",
            Parallelism: ToolParallelismKind.ParallelSafe),
            allowOverride);
        registry.Register(new ToolEntry(
            "skill_view",
            "skills",
            SkillViewSchema(),
            (call, _, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var payload = View(
                    StringArgument(call.Arguments, "name") ?? string.Empty,
                    StringArgument(call.Arguments, "file_path"));
                return ValueTask.FromResult(Result(payload));
            },
            Description: "Load a skill's full content or one linked file.",
            Emoji: "📚",
            Parallelism: ToolParallelismKind.ParallelSafe),
            allowOverride);
    }

    public static JsonObject SkillsListSchema()
        => new()
        {
            ["name"] = "skills_list",
            ["description"] =
                "List available skills (name + description). Use skill_view(name) to load full content.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["category"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Optional category filter to narrow results",
                    },
                },
                ["required"] = new JsonArray(),
            },
        };

    public static JsonObject SkillViewSchema()
        => new()
        {
            ["name"] = "skill_view",
            ["description"] =
                "Skills load task workflows, scripts, and templates. Omit file_path for SKILL.md; pass it for a linked file.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["name"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "The skill name (use skills_list to discover names).",
                    },
                    ["file_path"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] =
                            "Optional linked path such as references/api.md or scripts/validate.js.",
                    },
                },
                ["required"] = new JsonArray("name"),
            },
        };

    private JsonObject ViewMain(SkillDocument document)
    {
        var linkedFiles = DiscoverLinkedFiles(document.SkillDirectory);
        var missingEnvironment = document.Metadata.RequiredEnvironmentVariables
            .Where(item => !item.Optional)
            .Where(item => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(item.Name)))
            .Select(item => item.Name)
            .ToArray();
        var requiredEnvironment = new JsonArray();
        foreach (var item in document.Metadata.RequiredEnvironmentVariables)
        {
            requiredEnvironment.Add(new JsonObject
            {
                ["name"] = item.Name,
                ["prompt"] = item.Prompt,
                ["help"] = item.Help,
                ["required_for"] = item.RequiredFor,
                ["optional"] = item.Optional,
            });
        }

        var payload = new JsonObject
        {
            ["success"] = true,
            ["name"] = document.Metadata.Name,
            ["description"] = document.Metadata.Description,
            ["tags"] = StringArray(document.Metadata.Tags),
            ["related_skills"] = StringArray(document.Metadata.RelatedSkills),
            ["content"] = document.Content,
            ["host_compatibility"] = "This workflow runs in LLATIA. Keep the active LLATIA persona and user instructions. Use tool names from the current tool catalog; upstream product names and example tools do not grant unavailable capabilities.",
            ["required_tools"] = StringArray(document.Metadata.Conditions.RequiresTools),
            ["path"] = Path.GetRelativePath(document.SourceRoot, document.SkillFilePath)
                .Replace(Path.DirectorySeparatorChar, '/'),
            ["skill_dir"] = document.SkillDirectory,
            ["linked_files"] = linkedFiles.Count == 0 ? null : linkedFiles,
            ["usage_hint"] = linkedFiles.Count == 0
                ? null
                : "To view linked files, call skill_view(name, file_path).",
            ["required_environment_variables"] = requiredEnvironment,
            ["required_commands"] = new JsonArray(),
            ["missing_required_environment_variables"] = StringArray(missingEnvironment),
            ["missing_required_commands"] = new JsonArray(),
            ["setup_needed"] = missingEnvironment.Length > 0,
            ["readiness_status"] = missingEnvironment.Length > 0
                ? "setup_needed"
                : "available",
            ["category"] = document.Metadata.DirectoryCategory,
            ["source"] = Source(document),
        };
        if (!string.IsNullOrWhiteSpace(document.Metadata.Compatibility))
        {
            payload["compatibility"] = document.Metadata.Compatibility;
        }

        return payload;
    }

    private static string Source(SkillDocument document)
        => document.IsProject ? "project" : document.IsExternal ? "external" : "local";

    private static JsonObject ViewFile(SkillDocument document, string filePath)
    {
        var pathError = ValidateLinkedPath(document.SkillDirectory, filePath, out var targetPath);
        if (pathError is not null)
        {
            return new JsonObject
            {
                ["success"] = false,
                ["error"] = pathError,
                ["hint"] = "Use a relative path within the skill directory",
            };
        }

        if (!File.Exists(targetPath))
        {
            return new JsonObject
            {
                ["success"] = false,
                ["error"] = $"File '{filePath}' not found in skill '{document.Metadata.Name}'.",
                ["available_files"] = DiscoverAllReadableFiles(document.SkillDirectory),
                ["hint"] = "Use one of the available file paths listed above",
            };
        }

        var bytes = File.ReadAllBytes(targetPath);
        string content;
        try
        {
            content = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return new JsonObject
            {
                ["success"] = true,
                ["name"] = document.Metadata.Name,
                ["file"] = filePath.Replace('\\', '/'),
                ["content"] = $"[Binary file: {Path.GetFileName(targetPath)}, size: {bytes.Length} bytes]",
                ["is_binary"] = true,
            };
        }

        return new JsonObject
        {
            ["success"] = true,
            ["name"] = document.Metadata.Name,
            ["file"] = filePath.Replace('\\', '/'),
            ["content"] = content,
            ["file_type"] = Path.GetExtension(targetPath),
        };
    }

    private static JsonObject DiscoverLinkedFiles(string skillDirectory)
    {
        var result = new JsonObject();
        foreach (var subdirectory in new[] { "references", "templates", "assets", "scripts" })
        {
            var root = Path.Combine(skillDirectory, subdirectory);
            if (!Directory.Exists(root))
            {
                continue;
            }

            var files = EnumerateSafeFiles(root)
                .Select(path => Path.GetRelativePath(skillDirectory, path)
                    .Replace(Path.DirectorySeparatorChar, '/'))
                .Order(StringComparer.Ordinal)
                .ToArray();
            if (files.Length > 0)
            {
                result[subdirectory] = StringArray(files);
            }
        }

        return result;
    }

    private static JsonObject DiscoverAllReadableFiles(string skillDirectory)
    {
        var groups = new Dictionary<string, List<string>>(StringComparer.Ordinal)
        {
            ["references"] = [],
            ["templates"] = [],
            ["assets"] = [],
            ["scripts"] = [],
            ["other"] = [],
        };
        foreach (var path in EnumerateSafeFiles(skillDirectory))
        {
            if (string.Equals(Path.GetFileName(path), "SKILL.md", StringComparison.Ordinal))
            {
                continue;
            }

            var relative = Path.GetRelativePath(skillDirectory, path)
                .Replace(Path.DirectorySeparatorChar, '/');
            var first = relative.Split('/', 2)[0];
            if (groups.ContainsKey(first))
            {
                groups[first].Add(relative);
            }
            else if (OtherReadableExtensions.Contains(Path.GetExtension(path)))
            {
                groups["other"].Add(relative);
            }
        }

        var payload = new JsonObject();
        foreach (var pair in groups.Where(pair => pair.Value.Count > 0))
        {
            payload[pair.Key] = StringArray(pair.Value.Order(StringComparer.Ordinal));
        }

        return payload;
    }

    private static IEnumerable<string> EnumerateSafeFiles(string root)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            FileInfo[] files;
            DirectoryInfo[] children;
            try
            {
                files = directory.GetFiles();
                children = directory.GetDirectories();
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files
                         .Where(file => !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                         .OrderBy(file => file.Name, StringComparer.Ordinal))
            {
                yield return file.FullName;
            }

            foreach (var child in children
                         .Where(child => !child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                         .OrderByDescending(child => child.Name, StringComparer.Ordinal))
            {
                pending.Push(child);
            }
        }
    }

    private static string? ValidateLinkedPath(
        string root,
        string relativePath,
        out string targetPath)
    {
        targetPath = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return "file_path must not be empty.";
        }

        if (Path.IsPathRooted(relativePath)
            || relativePath.Split(['/', '\\']).Any(segment => segment == ".."))
        {
            return "Path traversal ('..') and absolute paths are not allowed.";
        }

        var fullRoot = Path.GetFullPath(root);
        targetPath = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
        if (!IsWithin(targetPath, fullRoot))
        {
            return "The requested file escapes the skill directory.";
        }

        var current = fullRoot;
        foreach (var segment in relativePath.Split(
                     ['/', '\\'],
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
                var resolved = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                if (resolved is null || !IsWithin(resolved, fullRoot))
                {
                    return "The requested file resolves outside the skill directory.";
                }

                current = resolved;
            }
        }

        targetPath = current;
        return null;
    }

    private static bool IsWithin(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }

    private static JsonArray StringArray(IEnumerable<string> values)
        => new(values
            .Select(value => (JsonNode?)JsonValue.Create(value))
            .ToArray());

    private static JsonObject Error(string message)
        => new()
        {
            ["success"] = false,
            ["error"] = message,
        };

    private static string? StringArgument(JsonObject arguments, string name)
    {
        if (arguments[name] is not JsonValue value
            || !value.TryGetValue<string>(out var result))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(result) ? null : result;
    }

    private static ToolResult Result(JsonObject payload)
    {
        var success = payload["success"] is JsonValue value
            && value.TryGetValue<bool>(out var flag)
            && flag;
        return new ToolResult(payload.ToJsonString(JsonOptions), IsError: !success);
    }
}
