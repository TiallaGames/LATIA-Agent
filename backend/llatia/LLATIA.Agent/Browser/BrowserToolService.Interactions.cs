
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Tools;

namespace LLATIA.Agent.Browser;

public sealed partial class BrowserToolService
{
    private const int MaximumTypedCharacters = 10_000;
    private const int MaximumImages = 100;
    private const int MaximumUploadFiles = 5;
    private const int MaximumUploadPathCharacters = 4_096;
    private const long MaximumUploadFileBytes = 25L * 1024 * 1024;
    private const long MaximumUploadTotalBytes = 50L * 1024 * 1024;

    private static readonly Regex ReferencePattern = new(
        "^@?(e[1-9][0-9]*)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));

    private static readonly IReadOnlySet<string> SafeKeys = new HashSet<string>(
        [
            "Enter", "Tab", "Escape", "ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight",
            "PageUp", "PageDown", "Home", "End", "Space", "Backspace", "Delete",
        ],
        StringComparer.Ordinal);

    private void RegisterInteractions(ToolRegistry registry)
    {
        RegisterInteraction(
            registry,
            "browser_click",
            "Click an element by the [ref=eN] from browser_navigate/browser_snapshot.",
            ClickSchema(),
            "🖱️");
        RegisterInteraction(
            registry,
            "browser_type",
            "Clear and type into an element by accessibility ref. Typed text is never echoed.",
            TypeSchema(),
            "⌨️");
        RegisterInteraction(
            registry,
            "browser_scroll",
            "Scroll the current page up or down by 500 pixels.",
            ScrollSchema(),
            "↕️");
        RegisterInteraction(
            registry,
            "browser_back",
            "Navigate the isolated page back one history entry.",
            EmptySchema("Navigate back one browser history entry."),
            "⬅️");
        RegisterInteraction(
            registry,
            "browser_press",
            "Press one safe navigation/form key on the current page.",
            PressSchema(),
            "⌨️");

        registry.Register(new ToolEntry(
            "browser_get_images",
            "browser",
            EmptySchema("List bounded HTTP(S) images on the current page without data URLs."),
            GetImagesAsync,
            Check: _availabilityCheck,
            Description: "List image URLs, alt text, and natural dimensions from the current page.",
            Emoji: "🖼️",
            MaxResultSizeCharacters: MaximumResultCharacters));

        registry.Register(new ToolEntry(
            "browser_dialog",
            "browser",
            DialogSchema(),
            DialogAsync,
            Check: _availabilityCheck,
            Description: "Accept or dismiss a pending JavaScript dialog or approved file chooser.",
            Emoji: "💬",
            MaxResultSizeCharacters: MaximumResultCharacters,
            Preflight: InteractionPreflightAsync));
    }

    private void RegisterInteraction(
        ToolRegistry registry,
        string name,
        string description,
        JsonObject schema,
        string emoji) =>
        registry.Register(new ToolEntry(
            name,
            "browser",
            schema,
            InteractionAsync,
            Check: _availabilityCheck,
            Description: description,
            Emoji: emoji,
            MaxResultSizeCharacters: MaximumResultCharacters,
            Preflight: InteractionPreflightAsync));

    private async ValueTask<ToolResult?> InteractionPreflightAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var validationError = ValidateInteractionCall(call);
        if (validationError is not null)
        {
            return null;
        }
        if (_approvals is null)
        {
            return Error(
                "Browser interaction requires approval, but no approval pipeline is available.",
                call.Name,
                "approval_unavailable");
        }

        var action = call.Name["browser_".Length..];
        var decision = await _approvals.RequestAsync(
            new ApprovalRequest(
                context.SessionId,
                $"browser.{action}",
                $"perform browser interaction '{action}'",
                ApprovalTarget(call),
                IsCron: context.IsCron,
                AllowPermanent: false,
                ToolName: call.Name,
                ToolCallId: call.Id),
            cancellationToken).ConfigureAwait(false);
        return decision.Approved
            ? null
            : Error(
                decision.Message ?? $"Browser interaction '{action}' was not approved.",
                call.Name,
                "approval_denied");
    }

    private async ValueTask<ToolResult> InteractionAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var shapeError = ValidateInteractionCall(call);
        if (shapeError is not null)
        {
            return Error(shapeError, call.Name, "invalid_arguments");
        }
        var validation = CreateInteraction(call);
        if (validation.Error is not null)
        {
            return Error(validation.Error, call.Name, validation.ErrorType!);
        }

        await ProgressAsync(
            context.SessionId,
            call.Id,
            uri: null,
            "interacting",
            "Applying approved browser interaction…",
            cancellationToken).ConfigureAwait(false);
        try
        {
            var outcome = await _supervisor.RunAsync(
                context.SessionId,
                async (page, token) =>
                {
                    var before = await CheckCurrentPageAsync(context.SessionId, page, token).ConfigureAwait(false);
                    if (before.Error is not null)
                    {
                        return InteractionOutcome.Blocked(before.Error, before.ErrorType!);
                    }

                    var result = await page.InteractAsync(validation.Request!, token)
                        .ConfigureAwait(false);
                    var after = await CheckCurrentPageAsync(context.SessionId, page, token).ConfigureAwait(false);
                    return after.Error is null
                        ? InteractionOutcome.Success(result, after.Uri!)
                        : InteractionOutcome.Blocked(after.Error, after.ErrorType!);
                },
                cancellationToken).ConfigureAwait(false);
            if (outcome.Error is not null)
            {
                return Error(outcome.Error, call.Name, outcome.ErrorType!);
            }

            await ProgressAsync(
                context.SessionId,
                call.Id,
                outcome.CurrentUri,
                "complete",
                "Browser interaction complete.",
                cancellationToken).ConfigureAwait(false);
            return InteractionResult(call.Name, validation.Request!, outcome.Result!);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return BrowserException(exception, call.Name);
        }
    }

    private async ValueTask<ToolResult> GetImagesAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var outcome = await _supervisor.RunAsync(
                context.SessionId,
                async (page, token) =>
                {
                    var before = await CheckCurrentPageAsync(context.SessionId, page, token).ConfigureAwait(false);
                    if (before.Error is not null)
                    {
                        return ImageOutcome.Blocked(before.Error, before.ErrorType!);
                    }
                    var images = await page.GetImagesAsync(MaximumImages, token)
                        .ConfigureAwait(false);
                    var after = await CheckCurrentPageAsync(context.SessionId, page, token).ConfigureAwait(false);
                    return after.Error is null
                        ? ImageOutcome.Success(images, after.Uri!)
                        : ImageOutcome.Blocked(after.Error, after.ErrorType!);
                },
                cancellationToken).ConfigureAwait(false);
            if (outcome.Error is not null)
            {
                return Error(outcome.Error, call.Name, outcome.ErrorType!);
            }

            var images = new JsonArray();
            foreach (var image in outcome.Images!)
            {
                images.Add(new JsonObject
                {
                    ["src"] = SafeUrl(image.Source),
                    ["alt"] = Clip(BrowserOutputRedactor.Redact(image.Alt), 1_000),
                    ["width"] = image.Width,
                    ["height"] = image.Height,
                });
            }
            return Success(
                new JsonObject
                {
                    ["success"] = true,
                    ["url"] = SafeUrl(outcome.CurrentUri!.OriginalString),
                    ["images"] = images,
                    ["count"] = images.Count,
                },
                call.Name);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return BrowserException(exception, call.Name);
        }
    }

    private async ValueTask<ToolResult> DialogAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var shapeError = ValidateInteractionCall(call);
        if (shapeError is not null)
        {
            return Error(shapeError, call.Name, "invalid_arguments");
        }
        var validation = CreateDialogRequest(call, context.WorkingDirectory);
        if (validation.Error is not null)
        {
            return Error(validation.Error, call.Name, validation.ErrorType!);
        }

        try
        {
            var outcome = await _supervisor.RunAsync(
                context.SessionId,
                async (page, token) =>
                {
                    var before = await CheckCurrentPageAsync(context.SessionId, page, token).ConfigureAwait(false);
                    if (before.Error is not null)
                    {
                        return DialogOutcome.Blocked(before.Error, before.ErrorType!);
                    }
                    var result = await page.RespondToDialogAsync(validation.Request!, token)
                        .ConfigureAwait(false);
                    var after = await CheckCurrentPageAsync(context.SessionId, page, token).ConfigureAwait(false);
                    return after.Error is null
                        ? DialogOutcome.Success(result, after.Uri!)
                        : DialogOutcome.Blocked(after.Error, after.ErrorType!);
                },
                cancellationToken).ConfigureAwait(false);
            if (outcome.Error is not null)
            {
                return Error(outcome.Error, call.Name, outcome.ErrorType!);
            }

            var payload = new JsonObject
            {
                ["success"] = true,
                ["url"] = SafeUrl(outcome.CurrentUri!.OriginalString),
                ["action"] = outcome.Result!.Action,
                ["dialog"] = DialogJson(outcome.Result.Dialog),
            };
            AddPendingDialogs(payload, outcome.Result.PendingDialogs);
            return Success(payload, call.Name);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            return Error(
                BrowserOutputRedactor.Redact(exception.Message),
                call.Name,
                "invalid_dialog_response");
        }
        catch (Exception exception)
        {
            return BrowserException(exception, call.Name);
        }
    }

    private async ValueTask<PageSafety> CheckCurrentPageAsync(
        string sessionId,
        IBrowserPage page,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(page.Url)
            || string.Equals(page.Url, "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            throw new BrowserNotNavigatedException();
        }
        if (!Uri.TryCreate(page.Url, UriKind.Absolute, out var currentUri))
        {
            await ResetQuietlyAsync(page, cancellationToken).ConfigureAwait(false);
            return PageSafety.Blocked(
                "Browser page has an invalid current URL.",
                "invalid_page_url");
        }
        var decision = await EvaluateCurrentPageAsync(sessionId, currentUri, cancellationToken)
            .ConfigureAwait(false);
        if (!decision.Allowed)
        {
            await ResetQuietlyAsync(page, cancellationToken).ConfigureAwait(false);
            return PageSafety.Blocked(
                "Blocked: current browser page is an unsafe destination.",
                "unsafe_page");
        }
        return PageSafety.Success(currentUri);
    }

    private static ToolResult InteractionResult(
        string action,
        BrowserInteractionRequest request,
        BrowserInteractionResult result)
    {
        var payload = new JsonObject
        {
            ["success"] = true,
            ["url"] = SafeUrl(result.Url),
            ["action"] = action,
        };
        if (request.Reference is not null)
        {
            payload["ref"] = $"@{request.Reference}";
        }
        if (request.Kind == BrowserInteractionKind.Type)
        {
            payload["characters_typed"] = request.Text?.Length ?? 0;
        }
        else if (request.Direction is not null)
        {
            payload["direction"] = request.Direction;
        }
        else if (request.Key is not null)
        {
            payload["key"] = request.Key;
        }
        AddPendingDialogs(payload, result.PendingDialogs);
        return Success(payload, action);
    }

    private static void AddPendingDialogs(
        JsonObject payload,
        IReadOnlyList<BrowserDialogInfo> dialogs)
    {
        var pending = new JsonArray();
        foreach (var dialog in dialogs.Take(10))
        {
            pending.Add(DialogJson(dialog));
        }
        payload["dialog_pending"] = pending.Count > 0;
        payload["pending_dialogs"] = pending;
    }

    private static JsonObject DialogJson(BrowserDialogInfo dialog)
    {
        var payload = new JsonObject
        {
            ["id"] = dialog.Id,
            ["type"] = dialog.Type,
            ["message"] = Clip(BrowserOutputRedactor.Redact(dialog.Message), 1_000),
            ["opened_at"] = dialog.OpenedAt.ToString("O"),
        };
        if (dialog.DefaultPrompt is not null)
        {
            payload["default_prompt"] = Clip(
                BrowserOutputRedactor.Redact(dialog.DefaultPrompt),
                1_000);
        }
        if (dialog.Multiple is not null)
        {
            payload["multiple"] = dialog.Multiple.Value;
        }
        return payload;
    }

    private static InteractionValidation CreateInteraction(ToolCall call)
    {
        var reference = NormalizeReference(String(call.Arguments, "ref"));
        switch (call.Name)
        {
            case "browser_click":
                return reference is null
                    ? InteractionValidation.Fail("A valid element ref such as '@e5' is required.")
                    : InteractionValidation.Success(
                        new BrowserInteractionRequest(BrowserInteractionKind.Click, reference));
            case "browser_type":
            {
                var text = String(call.Arguments, "text");
                if (reference is null || text is null || text.Length > MaximumTypedCharacters)
                {
                    return InteractionValidation.Fail(
                        $"browser_type requires a valid ref and at most {MaximumTypedCharacters} characters.");
                }
                return InteractionValidation.Success(
                    new BrowserInteractionRequest(BrowserInteractionKind.Type, reference, text));
            }
            case "browser_scroll":
            {
                var direction = String(call.Arguments, "direction");
                return direction is not ("up" or "down")
                    ? InteractionValidation.Fail("browser_scroll direction must be 'up' or 'down'.")
                    : InteractionValidation.Success(
                        new BrowserInteractionRequest(
                            BrowserInteractionKind.Scroll,
                            Direction: direction));
            }
            case "browser_back":
                return InteractionValidation.Success(
                    new BrowserInteractionRequest(BrowserInteractionKind.Back));
            case "browser_press":
            {
                var key = String(call.Arguments, "key");
                return key is null || !SafeKeys.Contains(key)
                    ? InteractionValidation.Fail("browser_press key is not in the safe key allowlist.")
                    : InteractionValidation.Success(
                        new BrowserInteractionRequest(BrowserInteractionKind.Press, Key: key));
            }
            default:
                return InteractionValidation.Fail("Unknown browser interaction.", "unknown_action");
        }
    }

    private static string? ValidateInteractionCall(ToolCall call)
    {
        var allowed = call.Name switch
        {
            "browser_click" => new HashSet<string>(["ref"], StringComparer.Ordinal),
            "browser_type" => new HashSet<string>(["ref", "text"], StringComparer.Ordinal),
            "browser_scroll" => new HashSet<string>(["direction"], StringComparer.Ordinal),
            "browser_back" => new HashSet<string>(StringComparer.Ordinal),
            "browser_press" => new HashSet<string>(["key"], StringComparer.Ordinal),
            "browser_dialog" => new HashSet<string>(
                ["action", "prompt_text", "dialog_id", "files"],
                StringComparer.Ordinal),
            _ => null,
        };
        if (allowed is not null && call.Arguments.Any(pair => !allowed.Contains(pair.Key)))
        {
            return "Browser interaction contains an unsupported argument.";
        }
        if (string.Equals(call.Name, "browser_dialog", StringComparison.Ordinal))
        {
            return ValidateDialogShape(call);
        }
        return CreateInteraction(call).Error;
    }

    private static string? ValidateDialogShape(ToolCall call)
    {
        var action = String(call.Arguments, "action");
        if (action is not ("accept" or "dismiss"))
        {
            return "browser_dialog action must be 'accept' or 'dismiss'.";
        }
        var prompt = String(call.Arguments, "prompt_text");
        if (call.Arguments.ContainsKey("prompt_text") && prompt is null)
        {
            return "prompt_text must be a string.";
        }
        if (prompt?.Length > MaximumTypedCharacters)
        {
            return $"prompt_text must not exceed {MaximumTypedCharacters} characters.";
        }
        var id = String(call.Arguments, "dialog_id");
        if (call.Arguments.ContainsKey("dialog_id") && id is null)
        {
            return "dialog_id must be a string.";
        }
        if (id?.Length > 128)
        {
            return "dialog_id is too long.";
        }
        if (call.Arguments["files"] is { } filesNode
            && (filesNode is not JsonArray files
                || files.Count > MaximumUploadFiles
                || files.Any(item => item is not JsonValue value
                    || !value.TryGetValue<string>(out var path)
                    || path.Length > MaximumUploadPathCharacters)))
        {
            return $"files must contain at most {MaximumUploadFiles} path strings.";
        }
        return null;
    }

    private static DialogValidation CreateDialogRequest(ToolCall call, string workingDirectory)
    {
        var shapeError = ValidateDialogShape(call);
        if (shapeError is not null)
        {
            return DialogValidation.Fail(shapeError, "invalid_arguments");
        }

        var action = String(call.Arguments, "action")!;
        var suppliedFiles = call.Arguments["files"] is JsonArray array
            ? array.Select(item => item!.GetValue<string>()).ToArray()
            : [];
        if (string.Equals(action, "dismiss", StringComparison.Ordinal) && suppliedFiles.Length > 0)
        {
            return DialogValidation.Fail(
                "files may be supplied only when accepting a file chooser.",
                "invalid_arguments");
        }
        var files = ResolveUploadFiles(workingDirectory, suppliedFiles);
        if (files.Error is not null)
        {
            return DialogValidation.Fail(files.Error, "unsafe_file_selection");
        }
        return DialogValidation.Success(new BrowserDialogResponseRequest(
            action,
            String(call.Arguments, "prompt_text"),
            String(call.Arguments, "dialog_id"),
            files.Paths!));
    }

    private static UploadValidation ResolveUploadFiles(
        string workingDirectory,
        IReadOnlyList<string> supplied)
    {
        if (supplied.Count == 0)
        {
            return UploadValidation.Success([]);
        }

        string root;
        try
        {
            root = Path.GetFullPath(workingDirectory);
        }
        catch
        {
            return UploadValidation.Fail("Browser upload workspace is invalid.");
        }

        var paths = new List<string>(supplied.Count);
        long total = 0;
        foreach (var item in supplied)
        {
            if (string.IsNullOrWhiteSpace(item))
            {
                return UploadValidation.Fail("Browser upload paths cannot be empty.");
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(
                    Path.IsPathRooted(item) ? item : Path.Combine(root, item));
            }
            catch
            {
                return UploadValidation.Fail("A browser upload path is invalid.");
            }
            if (!IsWithinRoot(root, fullPath) || !File.Exists(fullPath))
            {
                return UploadValidation.Fail(
                    "Browser uploads must be existing files inside the current workspace.");
            }
            if (ContainsReparsePoint(root, fullPath))
            {
                return UploadValidation.Fail("Browser uploads may not traverse symbolic links.");
            }

            var length = new FileInfo(fullPath).Length;
            if (length > MaximumUploadFileBytes)
            {
                return UploadValidation.Fail("A browser upload file exceeds the 25 MiB limit.");
            }
            total += length;
            if (total > MaximumUploadTotalBytes)
            {
                return UploadValidation.Fail("Browser upload files exceed the 50 MiB total limit.");
            }
            paths.Add(fullPath);
        }
        return UploadValidation.Success(paths);
    }

    private static bool IsWithinRoot(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative)
            && !string.Equals(relative, "..", StringComparison.Ordinal)
            && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            && !relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private static bool ContainsReparsePoint(string root, string path)
    {
        try
        {
            var relative = Path.GetRelativePath(root, path);
            var current = root;
            foreach (var component in relative.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, component);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static string ApprovalTarget(ToolCall call)
    {
        var reference = NormalizeReference(String(call.Arguments, "ref"));
        return call.Name switch
        {
            "browser_click" => $"click @{reference}",
            "browser_type" =>
                $"type {String(call.Arguments, "text")?.Length ?? 0} characters into @{reference}",
            "browser_scroll" => $"scroll {String(call.Arguments, "direction")}",
            "browser_back" => "navigate browser history back",
            "browser_press" => $"press {String(call.Arguments, "key")}",
            "browser_dialog" =>
                $"{String(call.Arguments, "action")} browser dialog" +
                (call.Arguments["files"] is JsonArray files
                    ? $" with {files.Count} workspace file(s)"
                    : string.Empty),
            _ => "browser interaction",
        };
    }

    private static string? NormalizeReference(string? supplied)
    {
        if (string.IsNullOrWhiteSpace(supplied))
        {
            return null;
        }
        var match = ReferencePattern.Match(supplied.Trim());
        return match.Success ? match.Groups[1].Value : null;
    }

    private static JsonObject ClickSchema() => new()
    {
        ["description"] = "Click an element identified by an accessibility snapshot ref.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["ref"] = RefProperty(),
            },
            ["required"] = new JsonArray("ref"),
            ["additionalProperties"] = false,
        },
    };

    private static JsonObject TypeSchema() => new()
    {
        ["description"] = "Clear and type into an element identified by an accessibility ref.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["ref"] = RefProperty(),
                ["text"] = new JsonObject
                {
                    ["type"] = "string",
                    ["maxLength"] = MaximumTypedCharacters,
                    ["description"] = "Text to type. It is redacted from approval/event display and results.",
                },
            },
            ["required"] = new JsonArray("ref", "text"),
            ["additionalProperties"] = false,
        },
    };

    private static JsonObject ScrollSchema() => new()
    {
        ["description"] = "Scroll the page by 500 pixels.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["direction"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = new JsonArray("up", "down"),
                },
            },
            ["required"] = new JsonArray("direction"),
            ["additionalProperties"] = false,
        },
    };

    private static JsonObject PressSchema() => new()
    {
        ["description"] = "Press one allowlisted navigation or form key.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["key"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = new JsonArray(SafeKeys.Order(StringComparer.Ordinal)
                        .Select(key => (JsonNode?)key).ToArray()),
                },
            },
            ["required"] = new JsonArray("key"),
            ["additionalProperties"] = false,
        },
    };

    private static JsonObject DialogSchema() => new()
    {
        ["description"] =
            "Accept or dismiss a pending alert/confirm/prompt/beforeunload dialog or file chooser. " +
            "Read pending_dialogs from browser_snapshot first.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["action"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = new JsonArray("accept", "dismiss"),
                },
                ["prompt_text"] = new JsonObject
                {
                    ["type"] = "string",
                    ["maxLength"] = MaximumTypedCharacters,
                    ["description"] = "Response for prompt(); redacted from display and results.",
                },
                ["dialog_id"] = new JsonObject
                {
                    ["type"] = "string",
                    ["maxLength"] = 128,
                },
                ["files"] = new JsonObject
                {
                    ["type"] = "array",
                    ["maxItems"] = MaximumUploadFiles,
                    ["items"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["maxLength"] = MaximumUploadPathCharacters,
                    },
                    ["description"] =
                        "Workspace-confined files for an approved file chooser; never emitted in events/results.",
                },
            },
            ["required"] = new JsonArray("action"),
            ["additionalProperties"] = false,
        },
    };

    private static JsonObject EmptySchema(string description) => new()
    {
        ["description"] = description,
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject(),
            ["required"] = new JsonArray(),
            ["additionalProperties"] = false,
        },
    };

    private static JsonObject RefProperty() => new()
    {
        ["type"] = "string",
        ["pattern"] = "^@?e[1-9][0-9]*$",
        ["maxLength"] = 16,
        ["description"] = "Element ref from the latest accessibility snapshot, such as @e5.",
    };

    private sealed record InteractionValidation(
        BrowserInteractionRequest? Request,
        string? Error,
        string? ErrorType)
    {
        public static InteractionValidation Success(BrowserInteractionRequest request) =>
            new(request, null, null);

        public static InteractionValidation Fail(
            string error,
            string errorType = "invalid_arguments") =>
            new(null, error, errorType);
    }

    private sealed record DialogValidation(
        BrowserDialogResponseRequest? Request,
        string? Error,
        string? ErrorType)
    {
        public static DialogValidation Success(BrowserDialogResponseRequest request) =>
            new(request, null, null);

        public static DialogValidation Fail(string error, string errorType) =>
            new(null, error, errorType);
    }

    private sealed record UploadValidation(
        IReadOnlyList<string>? Paths,
        string? Error)
    {
        public static UploadValidation Success(IReadOnlyList<string> paths) =>
            new(paths, null);

        public static UploadValidation Fail(string error) =>
            new(null, error);
    }

    private sealed record PageSafety(Uri? Uri, string? Error, string? ErrorType)
    {
        public static PageSafety Success(Uri uri) => new(uri, null, null);

        public static PageSafety Blocked(string error, string errorType) =>
            new(null, error, errorType);
    }

    private sealed record InteractionOutcome(
        BrowserInteractionResult? Result,
        Uri? CurrentUri,
        string? Error,
        string? ErrorType)
    {
        public static InteractionOutcome Success(BrowserInteractionResult result, Uri currentUri) =>
            new(result, currentUri, null, null);

        public static InteractionOutcome Blocked(string error, string errorType) =>
            new(null, null, error, errorType);
    }

    private sealed record ImageOutcome(
        IReadOnlyList<BrowserImageInfo>? Images,
        Uri? CurrentUri,
        string? Error,
        string? ErrorType)
    {
        public static ImageOutcome Success(IReadOnlyList<BrowserImageInfo> images, Uri currentUri) =>
            new(images, currentUri, null, null);

        public static ImageOutcome Blocked(string error, string errorType) =>
            new(null, null, error, errorType);
    }

    private sealed record DialogOutcome(
        BrowserDialogResponseResult? Result,
        Uri? CurrentUri,
        string? Error,
        string? ErrorType)
    {
        public static DialogOutcome Success(BrowserDialogResponseResult result, Uri currentUri) =>
            new(result, currentUri, null, null);

        public static DialogOutcome Blocked(string error, string errorType) =>
            new(null, null, error, errorType);
    }
}
