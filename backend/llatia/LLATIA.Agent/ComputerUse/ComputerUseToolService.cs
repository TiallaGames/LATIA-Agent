using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.ArtifactGraph;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Providers;
using LLATIA.Agent.SafetyTwin;
using LLATIA.Agent.Tools;
using LLATIA.Agent.Toolsets;
using LLATIA.Trust;

namespace LLATIA.Agent.ComputerUse;

public sealed class ComputerUseToolService
{
    public const string ToolName = "computer_use";
    public const int MaximumResultCharacters = 16_000;
    private const int MaximumTypedCharacters = 4_000;
    private const int MaximumQuestionCharacters = 1_000;

    private static readonly HashSet<string> ReadActions = new(StringComparer.Ordinal)
    {
        "list_apps", "capture", "wait",
    };

    private static readonly HashSet<string> MutationActions = new(StringComparer.Ordinal)
    {
        "focus_app", "click", "double_click", "right_click", "middle_click",
        "drag", "scroll", "type", "key", "set_value",
    };

    private static readonly HashSet<string> DeliveryActions = new(StringComparer.Ordinal)
    {
        "click", "double_click", "right_click", "middle_click",
        "drag", "scroll", "type", "key",
    };

    private readonly IComputerUseRuntime _runtime;
    private readonly ComputerUseOptions _options;
    private readonly IApprovalPipeline _approvals;
    private readonly ComputerUseObservationStore _observations;
    private readonly ComputerUseVisionRouter _vision;
    private readonly IArtifactVisualValidationService? _visualValidation;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<ReceiptKey, ActionReceipt> _receipts = new();
    private readonly CancellationTokenSource _emergencyStop = new();
    private readonly SemaphoreSlim _mutationGate = new(1, 1);
    private int _stopped;

    public ComputerUseToolService(
        IComputerUseRuntime runtime,
        ComputerUseOptions options,
        IApprovalPipeline approvals,
        IAuxiliaryClient? visionClient = null,
        IArtifactVisualValidationService? visualValidation = null,
        TimeProvider? timeProvider = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _observations = new ComputerUseObservationStore(_timeProvider);
        _vision = new ComputerUseVisionRouter(visionClient);
        _visualValidation = visualValidation;
    }

    public bool IsEnabled => _options.IsValid && Volatile.Read(ref _stopped) == 0;

    public void Register(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        if (!IsEnabled)
        {
            return;
        }

        registry.Register(new ToolEntry(
            ToolName,
            "computer",
            Schema(),
            ExecuteAsync,
            Check: _ => IsEnabled,
            Description:
                "Observe and control explicitly allowed native application windows. Read-only capture is scoped; " +
                "mutations require a fresh observation and an approval scoped by application, action, and delivery mode. " +
                "Input is background-first; inspect effect/verified/escalation before deciding whether to retry.",
            Emoji: "🖥️",
            MaxResultSizeCharacters: MaximumResultCharacters,
            Preflight: PreflightAsync));
    }

    public void EmergencyStop()
    {
        Interlocked.Exchange(ref _stopped, 1);
        try
        {
            _emergencyStop.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        _runtime.EmergencyStop();
        _observations.Clear();
        _receipts.Clear();
        if (_approvals is ApprovalPipeline concrete)
        {
            concrete.CancelPendingTool(ToolName, "Computer Use Emergency Stop");
        }
    }

    public void ClearSession(string sessionId)
    {
        _observations.ClearSession(sessionId);
        foreach (var pair in _receipts.Where(pair =>
                     string.Equals(pair.Key.SessionId, sessionId, StringComparison.Ordinal)))
        {
            _receipts.TryRemove(pair.Key, out _);
        }
    }

    private async ValueTask<ToolResult?> PreflightAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            return Error("Computer Use is disabled or was stopped.", "emergency_stop");
        }

        var action = ReadAction(call);
        if (action is null || ReadActions.Contains(action))
        {
            return null;
        }

        if (!MutationActions.Contains(action))
        {
            return Error("Unknown Computer Use action.", "invalid_action");
        }

        if (context.IsCron)
        {
            return Error(
                "Computer Use mutations are forbidden for cron and unattended execution.",
                "unattended_denied");
        }

        var delivery = await ValidateDeliveryAsync(action, call, cancellationToken).ConfigureAwait(false);
        if (delivery.Error is not null)
        {
            return delivery.Error;
        }

        var generation = _runtime.EmergencyGeneration;
        var validation = await ValidateAndConsumeMutationAsync(
            action,
            call,
            context,
            delivery.Mode,
            cancellationToken).ConfigureAwait(false);
        if (validation.Error is not null)
        {
            return Error(validation.Error, validation.ErrorType!);
        }
        if (!IsEnabled || generation != _runtime.EmergencyGeneration)
        {
            return Error(
                "Computer Use was stopped during action validation. Capture/list again after explicitly re-enabling it.",
                "emergency_stop");
        }

        var receiptKey = ReceiptKey.From(call, context);
        PruneReceipts();
        var decision = await _approvals.RequestAsync(
            new ApprovalRequest(
                context.SessionId,
                ApprovalKey(action, delivery.Mode, validation.Window!.ScopeKey),
                validation.ApprovalDescription!,
                validation.ApprovalTarget!,
                IsCron: false,
                AllowPermanent: true,
                ToolName: ToolName,
                ToolCallId: call.Id),
            cancellationToken).ConfigureAwait(false);
        if (!decision.Approved)
        {
            return Error(
                decision.Message ?? "The user denied this desktop action.",
                decision.Outcome == ApprovalOutcome.TimedOut ? "approval_timeout" : "approval_denied");
        }

        if (generation != _runtime.EmergencyGeneration)
        {
            return Error(
                "Computer Use was stopped while approval was pending. Capture/list again.",
                "emergency_stop");
        }

        _receipts[receiptKey] = new ActionReceipt(
            action,
            validation.Window!,
            validation.Lease!,
            generation,
            _timeProvider.GetUtcNow() + TimeSpan.FromSeconds(30),
            delivery.Mode,
            delivery.BringToFront,
            decision.Outcome);
        return null;
    }

    private async ValueTask<ToolResult> ExecuteAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            return Error("Computer Use is disabled or was stopped.", "emergency_stop");
        }

        using var linkedStop = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _emergencyStop.Token);
        var operationToken = linkedStop.Token;
        var action = ReadAction(call);
        if (action is null)
        {
            return Error("Computer Use requires an action.", "invalid_action");
        }

        try
        {
            if (MutationActions.Contains(action))
            {
                SafetyTwinRuntime.AuthorizeComputerUse(action);
                var mutation = await ExecuteMutationAsync(
                    action,
                    call,
                    context,
                    operationToken).ConfigureAwait(false);
                if (!mutation.IsError)
                {
                    SafetyTwinRuntime.CommitComputerUse(action);
                }
                return mutation;
            }
            return action switch
            {
                "list_apps" => await ListAppsAsync(context, operationToken).ConfigureAwait(false),
                "capture" => await CaptureAsync(call, context, operationToken).ConfigureAwait(false),
                "wait" => await WaitAsync(call, operationToken).ConfigureAwait(false),
                _ => Error("Unknown Computer Use action.", "invalid_action"),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (_emergencyStop.IsCancellationRequested)
        {
            return Error(
                "Computer Use Emergency Stop cancelled this operation. Do not retry automatically.",
                "emergency_stop");
        }
        catch (AuxiliaryUnavailableException)
        {
            return Error("The configured auxiliary vision model is unavailable.", "vision_unavailable");
        }
        catch (Exception exception)
        {
            return Error(
                $"Computer Use failed ({exception.GetType().Name}): {SecretRedactor.Redact(exception.Message)}",
                "computer_use_failure");
        }
    }

    private async Task<ToolResult> ListAppsAsync(
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var windows = (await _runtime.ListWindowsAsync(cancellationToken).ConfigureAwait(false))
            .Where(_options.IsAllowed)
            .OrderBy(window => window.Application, StringComparer.OrdinalIgnoreCase)
            .ThenBy(window => window.Title, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        var listing = _observations.AddListing(context.SessionId, windows.Select(window => window.Id));
        var items = new JsonArray();
        foreach (var window in windows)
        {
            items.Add(new JsonObject
            {
                ["window_id"] = window.Id,
                ["application"] = Clip(window.Application, 96),
                ["title"] = Clip(window.Title, 240),
                ["bounds"] = Bounds(window.Bounds),
                ["minimized"] = window.IsMinimized,
                ["can_capture"] = window.CanCapture,
            });
        }

        return Success(new JsonObject
        {
            ["success"] = true,
            ["action"] = "list_apps",
            ["observation_id"] = listing.Id,
            ["expires_in_seconds"] = (int)ComputerUseOptions.ObservationTtl.TotalSeconds,
            ["windows"] = items,
            ["scope_note"] = "Only explicitly allowed, non-protected application windows are shown.",
        });
    }

    private async Task<ToolResult> CaptureAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (!OnlyArguments(
                call,
                "action", "window_id", "mode", "question",
                "artifact_action", "artifact_graph_id", "artifact_title", "artifact_source_path"))
        {
            return Error("capture contains an unsupported argument.", "invalid_arguments");
        }

        var windowId = String(call, "window_id");
        if (string.IsNullOrWhiteSpace(windowId))
        {
            return Error("capture requires window_id from list_apps.", "invalid_arguments");
        }

        var window = await ResolveAllowedWindowAsync(windowId, cancellationToken).ConfigureAwait(false);
        if (window is null)
        {
            return Error("The selected window is stale, outside the allowlist, or protected.", "scope_denied");
        }

        var modeText = (String(call, "mode") ?? "som").Trim().ToLowerInvariant();
        var mode = modeText switch
        {
            "ax" or "accessibility" => ComputerUseCaptureMode.Accessibility,
            "vision" => ComputerUseCaptureMode.Vision,
            "som" => ComputerUseCaptureMode.SetOfMarks,
            _ => (ComputerUseCaptureMode?)null,
        };
        if (mode is null)
        {
            return Error("capture mode must be som, vision, or ax.", "invalid_arguments");
        }

        var question = String(call, "question");
        if (question?.Length > MaximumQuestionCharacters)
        {
            return Error($"capture question must not exceed {MaximumQuestionCharacters} characters.", "invalid_arguments");
        }

        var artifactAction = String(call, "artifact_action")?.Trim().ToLowerInvariant();
        if (artifactAction is not null && artifactAction is not ("baseline" or "compare"))
        {
            return Error("artifact_action must be baseline or compare.", "invalid_arguments");
        }
        if (artifactAction is not null && _visualValidation is null)
        {
            return Error("Desktop visual artifact validation is unavailable.", "artifact_graph_unavailable");
        }
        var artifactGraphId = String(call, "artifact_graph_id")?.Trim();
        if (artifactAction == "compare" && string.IsNullOrWhiteSpace(artifactGraphId))
        {
            return Error("artifact_graph_id is required when artifact_action is compare.", "invalid_arguments");
        }
        var artifactSource = ArtifactSourcePathPolicy.ResolveWorkspaceFile(
            String(call, "artifact_source_path"),
            context.SandboxRoot);
        if (String(call, "artifact_source_path") is not null && artifactSource is null)
        {
            return Error("artifact_source_path must resolve inside the current Workspace.", "scope_denied");
        }

        var observation = await _runtime.CaptureAsync(window.Id, mode.Value, cancellationToken)
            .ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested)
        {
            if (observation.Frame is { } cancelledFrame)
                CryptographicOperations.ZeroMemory(cancelledFrame.Bytes);
            cancellationToken.ThrowIfCancellationRequested();
        }
        if (!string.Equals(observation.WindowId, window.Id, StringComparison.Ordinal)
            || !_options.AllowedApplications.Contains(ComputerUseScope.NormalizeApplication(observation.Application))
            || ComputerUseSafetyPolicy.IsHardDeniedWindow(observation.Application, observation.Title))
        {
            if (observation.Frame is { } deniedFrame)
                CryptographicOperations.ZeroMemory(deniedFrame.Bytes);
            return Error("The window changed into a protected or out-of-scope surface during capture.", "scope_changed");
        }

        var regions = _options.RegionsFor(observation.Application);
        observation = observation with
        {
            Elements = observation.Elements
                .Where(element => _options.IsPointAllowed(
                    observation.Application,
                    element.Bounds.Center,
                    observation.WindowBounds))
                .ToArray(),
        };
        var nativeFrame = observation.Frame;
        ComputerUseVisionResult? vision = null;
        ComputerUseFrame? routedFrame = null;
        try
        {
            if (nativeFrame is not null)
            {
                observation = observation with
                {
                    Frame = ComputerUseObservationRenderer.MaskOutsideRegions(nativeFrame, regions),
                };
            }

            _observations.AddCapture(context.SessionId, observation);
            if (observation.Frame is { } frame)
            {
                routedFrame = mode == ComputerUseCaptureMode.SetOfMarks
                    ? ComputerUseObservationRenderer.RenderSetOfMarks(observation)
                    : frame;
                vision = await _vision.AnalyzeAsync(
                    observation,
                    routedFrame,
                    question,
                    artifactAction is null && _options.AllowCloudVision,
                    cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            ArtifactGraphSnapshot? graph = null;
            if (artifactAction is not null && observation.Frame is { } artifactFrame)
            {
                var scaleX = artifactFrame.Width / (double)Math.Max(1, observation.WindowBounds.Width);
                var scaleY = artifactFrame.Height / (double)Math.Max(1, observation.WindowBounds.Height);
                var dpi = Math.Clamp((scaleX + scaleY) / 2d, 0.5, 4);
                var capture = new VisualCapture
                {
                    Profile = new VisualCaptureProfile(
                        "Current desktop theme",
                        dpi,
                        artifactFrame.Width,
                        artifactFrame.Height),
                    PngBytes = artifactFrame.Bytes.ToArray(),
                    Source = string.IsNullOrWhiteSpace(artifactSource)
                        ? new ArtifactSourceAnchor
                        {
                            Kind = ArtifactAnchorKind.Control,
                            ControlId = observation.Application,
                        }
                        : new ArtifactSourceAnchor
                        {
                            Kind = ArtifactAnchorKind.File,
                            FilePath = artifactSource,
                        },
                    Elements = observation.Elements.Select(element => new VisualAuditElement
                    {
                        Reference = element.AutomationId ?? element.Token,
                        Role = element.Role,
                        Name = element.Name,
                        X = element.Bounds.X * scaleX,
                        Y = element.Bounds.Y * scaleY,
                        Width = element.Bounds.Width * scaleX,
                        Height = element.Bounds.Height * scaleY,
                        IsVisible = true,
                        IsFocusable = element.IsKeyboardFocusable,
                        Anchor = new ArtifactSourceAnchor
                        {
                            Kind = ArtifactAnchorKind.Control,
                            ControlId = element.AutomationId ?? element.Token,
                            FilePath = artifactSource,
                        },
                    }).ToArray(),
                };
                var request = new VisualArtifactRequest
                {
                    Title = Clip(String(call, "artifact_title") ?? $"{observation.Application} desktop UI", 160),
                    GraphId = artifactGraphId,
                    SessionId = context.SessionId,
                    WorkingDirectory = context.WorkingDirectory,
                    WorktreeId = context.SandboxRoot,
                    ToolName = "computer_use.capture",
                    ModelName = vision?.Route == "local_auxiliary"
                        ? $"{vision.Provider}/{vision.Model}"
                        : "offline-rules",
                    SourcePath = artifactSource,
                    ReproductionCommands =
                    [
                        $"computer_use capture window={observation.Application}",
                        $"artifact_action={artifactAction}",
                    ],
                    DataSources =
                    [
                        $"desktop-window:{Clip(observation.Application, 120)}/{Clip(observation.Title, 240)}",
                    ],
                    Captures = [capture],
                    Sensitive = true,
                    PrivacyRoute = vision?.Route == "local_auxiliary"
                        ? "local_auxiliary_and_offline_rules"
                        : "offline_rules_sensitive_local_only",
                    LocalModelSummary = vision?.Route == "local_auxiliary" ? vision.Analysis : null,
                };
                graph = artifactAction == "baseline"
                    ? _visualValidation!.CreateBaseline(request)
                    : _visualValidation!.Compare(artifactGraphId!, request);
            }

            return CaptureResult(observation, vision, graph);
        }
        finally
        {
            if (routedFrame is not null && !ReferenceEquals(routedFrame, observation.Frame))
                CryptographicOperations.ZeroMemory(routedFrame.Bytes);
            if (observation.Frame is { } frame)
                CryptographicOperations.ZeroMemory(frame.Bytes);
            if (nativeFrame is not null && !ReferenceEquals(nativeFrame, observation.Frame))
                CryptographicOperations.ZeroMemory(nativeFrame.Bytes);
        }
    }

    private static async Task<ToolResult> WaitAsync(ToolCall call, CancellationToken cancellationToken)
    {
        if (!OnlyArguments(call, "action", "seconds"))
            return Error("wait contains an unsupported argument.", "invalid_arguments");
        var seconds = Double(call, "seconds") ?? 0.5;
        if (seconds is < 0 or > 5)
            return Error("wait seconds must be between 0 and 5.", "invalid_arguments");
        await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken).ConfigureAwait(false);
        return Success(new JsonObject
        {
            ["success"] = true,
            ["action"] = "wait",
            ["seconds"] = seconds,
            ["next"] = "Capture again before deciding on a desktop action.",
        });
    }

    private async Task<ToolResult> ExecuteMutationAsync(
        string action,
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        PruneReceipts();
        if (!_receipts.TryRemove(ReceiptKey.From(call, context), out var receipt))
        {
            return Error(
                "This desktop action has no fresh single-use approval receipt. Capture/list and approve again.",
                "approval_receipt_missing");
        }

        if (receipt.ExpiresAt <= _timeProvider.GetUtcNow()
            || receipt.EmergencyGeneration != _runtime.EmergencyGeneration)
        {
            return Error("The desktop approval expired or was invalidated by Emergency Stop.", "approval_receipt_expired");
        }

        if (!_mutationGate.Wait(0))
        {
            return Error(
                "Another Computer Use mutation is already active. Capture again after it completes; actions are never queued.",
                "computer_use_busy");
        }

        using var mutationLease = new SemaphoreReleaser(_mutationGate);

        var currentWindow = await ResolveAllowedWindowAsync(receipt.Window.Id, cancellationToken).ConfigureAwait(false);
        if (currentWindow is null
            || !string.Equals(currentWindow.ScopeKey, receipt.Window.ScopeKey, StringComparison.Ordinal)
            || !string.Equals(currentWindow.Title, receipt.Window.Title, StringComparison.Ordinal)
            || currentWindow.Bounds != receipt.Window.Bounds)
        {
            return Error(
                "The approved window changed identity, title, bounds, or protection state. Capture/list again.",
                "scope_changed");
        }

        var backendAction = BuildBackendAction(action, call, receipt);
        if (backendAction.Error is not null)
        {
            return Error(backendAction.Error, "invalid_arguments");
        }

        var result = await _runtime.ExecuteBackendAsync(
            backendAction.Action!,
            receipt.EmergencyGeneration,
            cancellationToken).ConfigureAwait(false);
        if (result.UserInterruptionDetected)
        {
            EmergencyStop();
        }
        else if (!result.TargetStillValid)
        {
            EmergencyStop();
        }

        ComputerUseObservation? after = null;
        if (result.TargetStillValid && !result.UserInterruptionDetected)
        {
            try
            {
                after = await _runtime.CaptureAsync(
                    currentWindow.Id,
                    ComputerUseCaptureMode.Accessibility,
                    cancellationToken).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    if (after.Frame is { } cancelledFrame)
                        CryptographicOperations.ZeroMemory(cancelledFrame.Bytes);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                if (!string.Equals(after.WindowId, currentWindow.Id, StringComparison.Ordinal)
                    || !string.Equals(
                        ComputerUseScope.NormalizeApplication(after.Application),
                        currentWindow.ScopeKey,
                        StringComparison.Ordinal)
                    || !_options.IsAllowed(currentWindow)
                    || ComputerUseSafetyPolicy.IsHardDeniedWindow(after.Application, after.Title))
                {
                    if (after.Frame is { } changedFrame)
                        CryptographicOperations.ZeroMemory(changedFrame.Bytes);
                    EmergencyStop();
                    return Error(
                        "The desktop action ran, but the target changed scope during its mandatory refresh. " +
                        "Computer Use was stopped; outcome is unknown and must not be retried automatically.",
                        "outcome_unknown");
                }

                if (after.Frame is { } unexpectedFrame)
                {
                    CryptographicOperations.ZeroMemory(unexpectedFrame.Bytes);
                    after = after with { Frame = null };
                }
                after = after with
                {
                    Elements = after.Elements
                        .Where(element => _options.IsPointAllowed(
                            after.Application,
                            element.Bounds.Center,
                            after.WindowBounds))
                        .ToArray(),
                };
                _observations.AddCapture(context.SessionId, after);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                EmergencyStop();
                return Error(
                    "The desktop action ran, but its mandatory refresh failed; outcome is unknown. " +
                    "Computer Use was stopped. Do not retry automatically.",
                    "outcome_unknown");
            }
        }

        var payload = new JsonObject
        {
            ["success"] = result.Succeeded,
            ["action"] = action,
            ["message"] = Clip(result.Message, 500),
            ["target_still_valid"] = result.TargetStillValid,
            ["user_interruption"] = result.UserInterruptionDetected,
            ["approval"] = ApprovalOutcomeName(receipt.ApprovalOutcome),
            ["observation_consumed"] = true,
            ["delivery_mode"] = DeliveryModeName(result.DeliveryMode ?? receipt.DeliveryMode),
            ["next"] = after is null
                ? "Capture again before any further desktop action."
                : "Use the returned fresh observation for at most one further approved action.",
        };
        if (result.Verified is { } verified)
        {
            payload["verified"] = verified;
        }
        if (!string.IsNullOrWhiteSpace(result.Effect))
        {
            payload["effect"] = result.Effect;
        }
        if (result.Escalation is { } escalation)
        {
            payload["escalation"] = new JsonObject
            {
                ["recommended"] = escalation.Recommended,
                ["reason"] = Clip(escalation.Reason, 500),
            };
        }
        if (!string.IsNullOrWhiteSpace(result.Path))
        {
            payload["path"] = result.Path;
        }
        if (result.Degraded is { } degraded)
        {
            payload["degraded"] = degraded;
        }
        if (!string.IsNullOrWhiteSpace(result.Code))
        {
            payload["code"] = result.Code;
        }
        if (after is not null)
        {
            payload["after"] = ObservationJson(after, includeFrameMetadata: false);
        }

        return result.Succeeded ? Success(payload) : ErrorPayload(payload, "desktop_action_failed");
    }

    private async Task<DeliveryValidation> ValidateDeliveryAsync(
        string action,
        ToolCall call,
        CancellationToken cancellationToken)
    {
        var hasDeliveryMode = call.Arguments.ContainsKey("delivery_mode");
        var hasBringToFront = call.Arguments.ContainsKey("bring_to_front");
        if (!DeliveryActions.Contains(action))
        {
            if (hasDeliveryMode || hasBringToFront)
            {
                return DeliveryValidation.Fail(Error(
                    $"{action} does not accept delivery_mode or bring_to_front.",
                    "invalid_arguments"));
            }

            return DeliveryValidation.Success(
                action == "focus_app"
                    ? ComputerUseDeliveryMode.Foreground
                    : ComputerUseDeliveryMode.Background,
                bringToFront: action == "focus_app");
        }

        var requested = String(call, "delivery_mode");
        if (hasDeliveryMode && requested is null)
        {
            return DeliveryValidation.Fail(Error(
                "delivery_mode must be background or foreground.",
                "bad_delivery_mode"));
        }

        var mode = (requested ?? "background").Trim().ToLowerInvariant() switch
        {
            "background" => (ComputerUseDeliveryMode?)ComputerUseDeliveryMode.Background,
            "foreground" => ComputerUseDeliveryMode.Foreground,
            _ => null,
        };
        if (mode is null)
        {
            return DeliveryValidation.Fail(Error(
                "delivery_mode must be background or foreground.",
                "bad_delivery_mode"));
        }

        var bringToFront = Boolean(call, "bring_to_front");
        if (hasBringToFront && bringToFront is null)
        {
            return DeliveryValidation.Fail(Error(
                "bring_to_front must be a boolean.",
                "invalid_arguments"));
        }
        if (bringToFront == true && mode != ComputerUseDeliveryMode.Foreground)
        {
            return DeliveryValidation.Fail(Error(
                "bring_to_front is valid only with delivery_mode=foreground.",
                "invalid_arguments"));
        }

        var capabilities = await _runtime.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        if (mode == ComputerUseDeliveryMode.Foreground && !capabilities.SupportsForegroundInput)
        {
            return DeliveryValidation.Fail(DeliveryError(
                "This Computer Use backend does not support foreground delivery. Run Computer Use Doctor or update the desktop backend.",
                "foreground_unsupported",
                ComputerUseDeliveryMode.Foreground));
        }
        if (mode == ComputerUseDeliveryMode.Background && !capabilities.SupportsBackgroundInput)
        {
            var escalation = capabilities.SupportsForegroundInput
                ? new ComputerUseEscalation(
                    ComputerUseEscalationTargets.Foreground,
                    "The backend cannot deliver this action in the background.")
                : null;
            return DeliveryValidation.Fail(DeliveryError(
                "This Computer Use backend cannot deliver background input.",
                "background_unavailable",
                ComputerUseDeliveryMode.Background,
                escalation));
        }

        return DeliveryValidation.Success(mode.Value, bringToFront == true);
    }

    private async Task<MutationValidation> ValidateAndConsumeMutationAsync(
        string action,
        ToolCall call,
        ToolExecutionContext context,
        ComputerUseDeliveryMode deliveryMode,
        CancellationToken cancellationToken)
    {
        if (!OnlyMutationArguments(call))
            return MutationValidation.Fail("The action contains an unsupported argument.", "invalid_arguments");
        var windowId = String(call, "window_id");
        var observationId = String(call, "observation_id");
        if (string.IsNullOrWhiteSpace(windowId) || string.IsNullOrWhiteSpace(observationId))
            return MutationValidation.Fail("Desktop mutations require window_id and a fresh observation_id.", "stale_observation");
        var window = await ResolveAllowedWindowAsync(windowId, cancellationToken).ConfigureAwait(false);
        if (window is null)
            return MutationValidation.Fail("The selected window is stale, outside the allowlist, or protected.", "scope_denied");

        if (!_observations.TryConsume(
                context.SessionId,
                observationId,
                window.Id,
                allowListing: action == "focus_app",
                out var lease,
                out var leaseError))
        {
            return MutationValidation.Fail(leaseError, "stale_observation");
        }

        var argumentError = ValidateActionArguments(action, call, lease!);
        if (argumentError is not null)
            return MutationValidation.Fail(argumentError, "invalid_arguments");
        var target = $"{Clip(window.Application, 96)} · {Clip(window.Title, 160)}";
        var description = DescribeAction(action, call, lease!, deliveryMode);
        return MutationValidation.Success(window, lease!, target, description);
    }

    private string? ValidateActionArguments(
        string action,
        ToolCall call,
        ComputerUseObservationLease lease)
    {
        if (action == "focus_app") return null;
        var observation = lease.Observation
            ?? throw new InvalidOperationException("A captured observation is required.");
        var element = Integer(call, "element");
        var endElement = Integer(call, "end_element");
        var coordinate = Point(call, "coordinate");
        var endCoordinate = Point(call, "end_coordinate");
        ComputerUseElement? selected = null;
        if (element is not null)
        {
            selected = observation.Elements.FirstOrDefault(item => item.Index == element.Value);
            if (selected is null) return "The element index is missing or stale.";
            if (!selected.IsEnabled) return "The selected element is disabled.";
            if (ComputerUseSafetyPolicy.IsHardDeniedElement(selected))
                return "Authentication, permission, payment, destructive-account, and secret-entry elements are protected.";
        }
        var point = selected?.Bounds.Center ?? coordinate;
        if (point is not null
            && !_options.IsPointAllowed(observation.Application, point.Value, observation.WindowBounds))
        {
            return "The requested element/coordinate is outside the configured normalized region.";
        }

        if (Boolean(call, "capture_after") == false)
        {
            return "The mandatory post-action refresh cannot be disabled.";
        }

        switch (action)
        {
            case "click" or "double_click" or "right_click" or "middle_click":
                if ((element is null) == (coordinate is null))
                    return "Click actions require exactly one element or coordinate.";
                break;
            case "drag":
                if ((element is null) == (coordinate is null)
                    || (endElement is null) == (endCoordinate is null))
                    return "drag requires one start and one end, each expressed as an element or coordinate.";
                if (endElement is not null)
                {
                    var end = observation.Elements.FirstOrDefault(item => item.Index == endElement.Value);
                    if (end is null || !end.IsEnabled || ComputerUseSafetyPolicy.IsHardDeniedElement(end))
                        return "The end element is missing, stale, or protected.";
                    if (!_options.IsPointAllowed(
                            observation.Application,
                            end.Bounds.Center,
                            observation.WindowBounds))
                        return "The drag destination is outside the configured normalized region.";
                }
                if (endCoordinate is not null
                    && !_options.IsPointAllowed(
                        observation.Application,
                        endCoordinate.Value,
                        observation.WindowBounds))
                    return "The drag destination is outside the configured normalized region.";
                break;
            case "scroll":
                if ((element is null) == (coordinate is null))
                    return "scroll requires exactly one element or coordinate.";
                if ((String(call, "direction") ?? "down").ToLowerInvariant() is not ("up" or "down" or "left" or "right"))
                    return "scroll direction must be up, down, left, or right.";
                var amount = Integer(call, "amount") ?? 3;
                if (amount is < 1 or > 10) return "scroll amount must be between 1 and 10.";
                break;
            case "type" or "set_value":
                if (selected is null) return "Text entry requires a semantic element index; coordinate text entry is forbidden.";
                var text = String(call, "text");
                if (string.IsNullOrEmpty(text) || text.Length > MaximumTypedCharacters)
                    return $"Text must contain 1 to {MaximumTypedCharacters} characters.";
                if (ComputerUseSafetyPolicy.ContainsSecretLikeText(text))
                    return "Secret-like text cannot be entered through Computer Use.";
                break;
            case "key":
                if (selected is null) return "Key input requires a semantic element inside the allowed region.";
                var keys = String(call, "keys");
                if (string.IsNullOrWhiteSpace(keys) || keys.Length > 64)
                    return "key requires a bounded key chord.";
                if (IsBlockedKeyChord(keys))
                    return "Global, app-switching, and app-closing shortcuts are forbidden.";
                break;
        }

        return null;
    }

    private static bool IsBlockedKeyChord(string keys)
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["command"] = "cmd",
            ["control"] = "ctrl",
            ["alt"] = "option",
            ["windows"] = "win",
            ["super"] = "win",
            ["meta"] = "win",
        };
        var chord = keys
            .Split(['+', '-'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(key => aliases.GetValueOrDefault(key, key).ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);
        if (chord.Contains("win"))
        {
            return true;
        }

        string[][] blocked =
        [
            ["option", "tab"],
            ["option", "f4"],
            ["ctrl", "option", "delete"],
            ["ctrl", "option", "del"],
            ["cmd", "shift", "backspace"],
            ["cmd", "option", "backspace"],
            ["cmd", "ctrl", "q"],
            ["cmd", "shift", "q"],
            ["cmd", "option", "shift", "q"],
        ];
        return blocked.Any(combo => combo.All(chord.Contains));
    }

    private static BackendActionBuild BuildBackendAction(
        string action,
        ToolCall call,
        ActionReceipt receipt)
    {
        var observation = receipt.Lease.Observation;
        var element = ResolveElement(observation, Integer(call, "element"));
        var endElement = ResolveElement(observation, Integer(call, "end_element"));
        var kind = action switch
        {
            "focus_app" => ComputerUseActionKind.FocusWindow,
            "click" => ComputerUseActionKind.Click,
            "double_click" => ComputerUseActionKind.DoubleClick,
            "right_click" => ComputerUseActionKind.RightClick,
            "middle_click" => ComputerUseActionKind.MiddleClick,
            "drag" => ComputerUseActionKind.Drag,
            "scroll" => ComputerUseActionKind.Scroll,
            "type" => ComputerUseActionKind.TypeText,
            "key" => ComputerUseActionKind.KeyPress,
            "set_value" => ComputerUseActionKind.SetValue,
            _ => throw new InvalidOperationException("Unknown mutation action."),
        };
        return BackendActionBuild.Success(new ComputerUseBackendAction
        {
            Kind = kind,
            WindowId = receipt.Window.Id,
            ObservationId = receipt.Lease.Id,
            ElementToken = element?.Token,
            EndElementToken = endElement?.Token,
            Coordinate = Point(call, "coordinate"),
            EndCoordinate = Point(call, "end_coordinate"),
            Text = String(call, "text"),
            Keys = String(call, "keys"),
            ScrollDirection = String(call, "direction"),
            ScrollAmount = Integer(call, "amount") ?? 3,
            DeliveryMode = receipt.DeliveryMode,
            BringToFront = receipt.BringToFront,
        });
    }

    private async Task<ComputerUseWindow?> ResolveAllowedWindowAsync(
        string windowId,
        CancellationToken cancellationToken)
    {
        var windows = await _runtime.ListWindowsAsync(cancellationToken).ConfigureAwait(false);
        var matches = windows.Where(window => string.Equals(window.Id, windowId, StringComparison.Ordinal)).ToArray();
        return matches.Length == 1 && _options.IsAllowed(matches[0]) ? matches[0] : null;
    }

    private static ToolResult CaptureResult(
        ComputerUseObservation observation,
        ComputerUseVisionResult? vision,
        ArtifactGraphSnapshot? graph)
    {
        var payload = ObservationJson(observation, includeFrameMetadata: true);
        payload["success"] = true;
        payload["action"] = "capture";
        payload["expires_in_seconds"] = (int)ComputerUseOptions.ObservationTtl.TotalSeconds;
        payload["one_action_limit"] = true;
        payload["pixels_persisted"] = graph is not null;
        payload["pixels_remain_local"] = true;
        if (observation.Elements.Count == 0)
        {
            payload["degraded"] = true;
            payload["escalation"] = new JsonObject
            {
                ["recommended"] = ComputerUseEscalationTargets.Pixel,
                ["reason"] = "The accessibility capture exposed no actionable elements; use a screenshot coordinate when one is available.",
            };
        }
        if (vision is not null)
        {
            payload["vision"] = new JsonObject
            {
                ["analyzed"] = vision.Analyzed,
                ["route"] = vision.Route,
                ["analysis"] = vision.Analyzed ? vision.Analysis : null,
                ["resized_for_model"] = vision.ResizedForModel,
            };
        }
        if (graph is not null)
        {
            payload["artifact_graph"] = new JsonObject
            {
                ["graph_id"] = graph.Document.GraphId,
                ["revision"] = graph.Document.Revision,
                ["manifest_artifact_id"] = graph.ManifestArtifactId,
                ["summary"] = graph.Document.Summary,
                ["chat_independent"] = true,
                ["privacy_route"] = "local_only",
            };
        }

        return Success(payload, pixelsPersisted: graph is not null);
    }

    private static JsonObject ObservationJson(
        ComputerUseObservation observation,
        bool includeFrameMetadata)
    {
        var elements = new JsonArray();
        foreach (var element in observation.Elements.Take(100))
        {
            elements.Add(new JsonObject
            {
                ["index"] = element.Index,
                ["role"] = Clip(element.Role, 64),
                ["name"] = Clip(element.Name, 180),
                ["bounds"] = Bounds(element.Bounds),
                ["enabled"] = element.IsEnabled,
                ["keyboard_focusable"] = element.IsKeyboardFocusable,
            });
        }

        var payload = new JsonObject
        {
            ["observation_id"] = observation.Id,
            ["window_id"] = observation.WindowId,
            ["application"] = Clip(observation.Application, 96),
            ["title"] = Clip(observation.Title, 240),
            ["mode"] = observation.Mode.ToString().ToLowerInvariant(),
            ["elements"] = elements,
        };
        if (includeFrameMetadata && observation.Frame is { } frame)
        {
            payload["screenshot"] = new JsonObject
            {
                ["width"] = frame.Width,
                ["height"] = frame.Height,
                ["media_type"] = frame.MediaType,
                ["in_memory"] = true,
                ["bytes_exposed_to_transcript"] = false,
            };
        }

        return payload;
    }

    private static string DescribeAction(
        string action,
        ToolCall call,
        ComputerUseObservationLease lease,
        ComputerUseDeliveryMode deliveryMode)
    {
        var element = ResolveElement(lease.Observation, Integer(call, "element"));
        var elementText = element is null
            ? Point(call, "coordinate") is { } point ? $" at ({point.X},{point.Y})" : string.Empty
            : $" element #{element.Index} {Clip(element.Role, 40)} '{Clip(element.Name, 80)}'";
        var description = action switch
        {
            "type" or "set_value" => $"{action} {String(call, "text")?.Length ?? 0} character(s) into{elementText}",
            "key" => $"press key chord '{Clip(String(call, "keys"), 64)}' in the approved window",
            "scroll" => $"scroll {Clip(String(call, "direction") ?? "down", 12)} by {Integer(call, "amount") ?? 3} tick(s){elementText}",
            "drag" => $"drag from{elementText} to another point/control in the approved window",
            "focus_app" => "bring the approved application window to the foreground",
            _ => $"{action.Replace('_', ' ')}{elementText}",
        };
        return deliveryMode == ComputerUseDeliveryMode.Foreground
            ? description + " [FOREGROUND — visibly raises the target window and may change focus]"
            : description + " [background delivery]";
    }

    private static string ApprovalKey(
        string action,
        ComputerUseDeliveryMode deliveryMode,
        string applicationScope) =>
        $"computer use {action} {DeliveryModeName(deliveryMode)} app:{applicationScope}";

    private static string DeliveryModeName(ComputerUseDeliveryMode deliveryMode) =>
        deliveryMode == ComputerUseDeliveryMode.Foreground ? "foreground" : "background";

    private static string ApprovalOutcomeName(ApprovalOutcome outcome) => outcome switch
    {
        ApprovalOutcome.NotRequired => "not_required",
        ApprovalOutcome.Once => "once",
        ApprovalOutcome.Session => "session",
        ApprovalOutcome.Always => "always",
        _ => "approved",
    };

    private void PruneReceipts()
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var pair in _receipts.Where(pair => pair.Value.ExpiresAt <= now))
            _receipts.TryRemove(pair.Key, out _);
    }

    private static string? ReadAction(ToolCall call) => String(call, "action")?.Trim().ToLowerInvariant();

    private static string? String(ToolCall call, string name) =>
        call.Arguments[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static int? Integer(ToolCall call, string name) =>
        call.Arguments[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    private static double? Double(ToolCall call, string name) =>
        call.Arguments[name] is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;

    private static bool? Boolean(ToolCall call, string name) =>
        call.Arguments[name] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    private static ComputerUsePoint? Point(ToolCall call, string name)
    {
        if (call.Arguments[name] is not JsonArray { Count: 2 } values
            || values[0] is not JsonValue xNode || !xNode.TryGetValue<int>(out var x)
            || values[1] is not JsonValue yNode || !yNode.TryGetValue<int>(out var y)) return null;
        return new ComputerUsePoint(x, y);
    }

    private static ComputerUseElement? ResolveElement(ComputerUseObservation? observation, int? index) =>
        index is null ? null : observation?.Elements.FirstOrDefault(element => element.Index == index.Value);

    private static bool OnlyArguments(ToolCall call, params string[] names)
    {
        var allowed = names.ToHashSet(StringComparer.Ordinal);
        return call.Arguments.All(pair => allowed.Contains(pair.Key));
    }

    private static bool OnlyMutationArguments(ToolCall call) => OnlyArguments(
        call,
        "action", "window_id", "observation_id", "element", "coordinate",
        "end_element", "end_coordinate", "text", "keys", "direction", "amount", "capture_after",
        "delivery_mode", "bring_to_front");

    private static JsonArray Bounds(ComputerUseBounds value) => [value.X, value.Y, value.Width, value.Height];

    private static string Clip(string? value, int maximum)
    {
        var safe = SecretRedactor.Redact(value ?? string.Empty)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        return safe[..Math.Min(safe.Length, maximum)];
    }

    private static ToolResult Success(JsonObject payload, bool pixelsPersisted = false) =>
        new(payload.ToJsonString(), EventPayload: EventPayload(pixelsPersisted));

    private static ToolResult Error(string message, string errorType) => ErrorPayload(
        new JsonObject
        {
            ["success"] = false,
            ["error"] = Clip(message, 700),
            ["code"] = errorType,
        },
        errorType);

    private static ToolResult DeliveryError(
        string message,
        string errorType,
        ComputerUseDeliveryMode deliveryMode,
        ComputerUseEscalation? escalation = null)
    {
        var payload = new JsonObject
        {
            ["success"] = false,
            ["error"] = Clip(message, 700),
            ["code"] = errorType,
            ["delivery_mode"] = DeliveryModeName(deliveryMode),
        };
        if (escalation is not null)
        {
            payload["escalation"] = new JsonObject
            {
                ["recommended"] = escalation.Recommended,
                ["reason"] = Clip(escalation.Reason, 500),
            };
        }

        return ErrorPayload(payload, errorType);
    }

    private static ToolResult ErrorPayload(JsonObject payload, string errorType)
    {
        payload["error_type"] = errorType;
        payload["tool"] = ToolName;
        return new ToolResult(payload.ToJsonString(), true, EventPayload());
    }

    private static JsonObject EventPayload(bool pixelsPersisted = false) => new()
    {
        ["integration"] = "computer_use",
        ["untrusted_source"] = true,
        ["pixels_persisted"] = pixelsPersisted,
    };

    private static JsonObject Schema() => new()
    {
        ["description"] =
            "Observe or control explicitly allowed native application windows. Start with list_apps, then capture. " +
            "Element indices and observation ids expire; each observation authorizes at most one mutation. " +
            "Input is background-first. Read verified/effect/escalation from every result and request foreground only after the returned verdict recommends it.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["action"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = new JsonArray(
                        "list_apps", "capture", "wait", "focus_app", "click", "double_click",
                        "right_click", "middle_click", "drag", "scroll", "type", "key", "set_value"),
                },
                ["window_id"] = StringProperty("Opaque window id returned by list_apps."),
                ["observation_id"] = StringProperty("Fresh listing/capture observation id. Mutations consume it once."),
                ["mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("som", "vision", "ax"), ["default"] = "som" },
                ["question"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaximumQuestionCharacters },
                ["artifact_action"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = new JsonArray("baseline", "compare"),
                    ["description"] = "Optionally persist this scoped capture as a local visual baseline or comparison.",
                },
                ["artifact_graph_id"] = StringProperty("Visual graph id returned by a baseline; required for compare."),
                ["artifact_title"] = new JsonObject { ["type"] = "string", ["maxLength"] = 160 },
                ["artifact_source_path"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "Optional source anchor inside the current Workspace.",
                },
                ["element"] = IntegerProperty("Element index from the matching capture."),
                ["coordinate"] = PointProperty("Window-relative [x,y] fallback; prefer element."),
                ["end_element"] = IntegerProperty("Drag destination element index."),
                ["end_coordinate"] = PointProperty("Drag destination window-relative [x,y]."),
                ["text"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaximumTypedCharacters },
                ["keys"] = new JsonObject { ["type"] = "string", ["maxLength"] = 64 },
                ["direction"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("up", "down", "left", "right") },
                ["amount"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 10, ["default"] = 3 },
                ["seconds"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 5, ["default"] = 0.5 },
                ["capture_after"] = new JsonObject { ["type"] = "boolean", ["default"] = true },
                ["delivery_mode"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = new JsonArray("background", "foreground"),
                    ["default"] = "background",
                    ["description"] =
                        "Input delivery for click/drag/scroll/type/key actions. Use foreground only after a prior result reports suspected_noop, background_unavailable, or escalation.recommended=foreground.",
                },
                ["bring_to_front"] = new JsonObject
                {
                    ["type"] = "boolean",
                    ["default"] = false,
                    ["description"] =
                        "With foreground delivery, keep the target frontmost after the action instead of restoring the previous window.",
                },
            },
            ["required"] = new JsonArray("action"),
            ["additionalProperties"] = false,
        },
    };

    private static JsonObject StringProperty(string description) => new()
    {
        ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 128, ["description"] = description,
    };

    private static JsonObject IntegerProperty(string description) => new()
    {
        ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 100, ["description"] = description,
    };

    private static JsonObject PointProperty(string description) => new()
    {
        ["type"] = "array", ["minItems"] = 2, ["maxItems"] = 2,
        ["items"] = new JsonObject { ["type"] = "integer" }, ["description"] = description,
    };

    private sealed record MutationValidation(
        ComputerUseWindow? Window,
        ComputerUseObservationLease? Lease,
        string? ApprovalTarget,
        string? ApprovalDescription,
        string? Error,
        string? ErrorType)
    {
        public static MutationValidation Success(
            ComputerUseWindow window,
            ComputerUseObservationLease lease,
            string target,
            string description) => new(window, lease, target, description, null, null);

        public static MutationValidation Fail(string error, string errorType) =>
            new(null, null, null, null, error, errorType);
    }

    private sealed record DeliveryValidation(
        ComputerUseDeliveryMode Mode,
        bool BringToFront,
        ToolResult? Error)
    {
        public static DeliveryValidation Success(
            ComputerUseDeliveryMode mode,
            bool bringToFront) => new(mode, bringToFront, null);

        public static DeliveryValidation Fail(ToolResult error) =>
            new(ComputerUseDeliveryMode.Background, false, error);
    }

    private sealed record BackendActionBuild(ComputerUseBackendAction? Action, string? Error)
    {
        public static BackendActionBuild Success(ComputerUseBackendAction action) => new(action, null);
    }

    private sealed class SemaphoreReleaser : IDisposable
    {
        private SemaphoreSlim? _semaphore;

        public SemaphoreReleaser(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        public void Dispose() => Interlocked.Exchange(ref _semaphore, null)?.Release();
    }

    private readonly record struct ReceiptKey(
        string SessionId,
        string ToolCallId,
        string RawArguments,
        int Iteration,
        string? TurnId)
    {
        public static ReceiptKey From(ToolCall call, ToolExecutionContext context) =>
            new(context.SessionId, call.Id, call.RawArguments, context.Iteration, context.TurnId);
    }

    private sealed record ActionReceipt(
        string Action,
        ComputerUseWindow Window,
        ComputerUseObservationLease Lease,
        long EmergencyGeneration,
        DateTimeOffset ExpiresAt,
        ComputerUseDeliveryMode DeliveryMode,
        bool BringToFront,
        ApprovalOutcome ApprovalOutcome);
}
