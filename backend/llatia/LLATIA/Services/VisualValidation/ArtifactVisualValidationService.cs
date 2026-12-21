using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using LLATIA.Core.Artifacts;

namespace LLATIA.Agent.ArtifactGraph;

public sealed class ArtifactVisualValidationService : IArtifactVisualValidationService
{
    private const long MaximumSourceSnapshotBytes = 4L * 1024 * 1024;

    public static readonly IReadOnlyList<string> DesktopThemes = ["Dark", "Sky Blue", "Pixel Link"];
    public static readonly IReadOnlyList<double> DesktopDpiScales = [1d, 1.25d, 1.5d];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly IArtifactStore _artifacts;
    private readonly IArtifactGraphStore _graphs;
    private readonly VisualEvaluationService _evaluation;

    public ArtifactVisualValidationService(
        IArtifactStore artifacts,
        IArtifactGraphStore? graphs = null,
        VisualEvaluationService? evaluation = null)
    {
        _artifacts = artifacts ?? throw new ArgumentNullException(nameof(artifacts));
        _graphs = graphs ?? new ArtifactGraphStore(artifacts);
        _evaluation = evaluation ?? new VisualEvaluationService();
    }

    public ArtifactGraphSnapshot? CreateBaseline(VisualArtifactRequest request)
    {
        Validate(request);
        var graphId = NormalizeGraphId(request.GraphId);
        var nodes = new List<ArtifactGraphNode>();
        var edges = new List<ArtifactGraphEdge>();
        var source = request.Captures.FirstOrDefault()?.Source ?? SourceAnchor(request);
        var sourceNode = CreateSourceNode(graphId, request, source);
        nodes.Add(sourceNode);

        foreach (var capture in request.Captures.Take(32))
        {
            var screenshot = PersistScreenshot(graphId, request, capture, "before");
            if (screenshot is null)
            {
                continue;
            }
            nodes.Add(screenshot);
            var preview = screenshot with
            {
                Id = "preview_" + Guid.NewGuid().ToString("N"),
                Kind = ArtifactGraphNodeKind.Preview,
                Label = $"Baseline preview · {capture.Profile.DisplayText}",
            };
            nodes.Add(preview);
            edges.Add(new ArtifactGraphEdge(sourceNode.Id, screenshot.Id, "rendered-as"));
            edges.Add(new ArtifactGraphEdge(screenshot.Id, preview.Id, "previewed-as"));
        }

        var provenance = PersistProvenance(graphId, request, revision: 1, "baseline", nodes);
        if (provenance is not null)
        {
            nodes.Add(provenance);
            edges.Add(new ArtifactGraphEdge(sourceNode.Id, provenance.Id, "described-by"));
        }

        var document = new ArtifactGraphDocument
        {
            GraphId = graphId,
            Title = Clip(request.Title, 160),
            TaskId = request.TaskId,
            SessionId = request.SessionId,
            WorktreeId = request.WorktreeId,
            Summary = $"Baseline · {nodes.Count(node => node.Kind == ArtifactGraphNodeKind.Screenshot)} matrix captures",
            Nodes = nodes,
            Edges = edges,
            Reproduction = Recipe(request),
        };
        return _graphs.Save(document);
    }

    public ArtifactGraphSnapshot? Compare(string graphId, VisualArtifactRequest request)
    {
        Validate(request);
        var current = _graphs.Get(graphId);
        if (current is null)
        {
            return null;
        }

        var document = current.Document;
        var nodes = document.Nodes.ToList();
        var edges = document.Edges.ToList();
        var findings = document.Findings.ToList();
        var baselineNodes = document.Nodes
            .Where(node => node.Kind == ArtifactGraphNodeKind.Screenshot
                           && string.Equals(node.Phase, "before", StringComparison.Ordinal))
            .ToDictionary(ProfileKey, StringComparer.OrdinalIgnoreCase);

        foreach (var capture in request.Captures.Take(32))
        {
            var afterNode = PersistScreenshot(document.GraphId, request, capture, "after");
            if (afterNode is null)
            {
                continue;
            }
            nodes.Add(afterNode);
            var preview = afterNode with
            {
                Id = "preview_" + Guid.NewGuid().ToString("N"),
                Kind = ArtifactGraphNodeKind.Preview,
                Label = $"Current preview · {capture.Profile.DisplayText}",
            };
            nodes.Add(preview);
            edges.Add(new ArtifactGraphEdge(afterNode.Id, preview.Id, "previewed-as"));
            var sourceNode = nodes.FirstOrDefault(node => node.Kind == ArtifactGraphNodeKind.Source);
            if (sourceNode is not null)
            {
                edges.Add(new ArtifactGraphEdge(sourceNode.Id, afterNode.Id, "rendered-as"));
            }

            if (!baselineNodes.TryGetValue(capture.Profile.Key, out var beforeNode)
                || string.IsNullOrWhiteSpace(beforeNode.ArtifactId)
                || _artifacts.GetBytes(beforeNode.ArtifactId) is not { Length: > 0 } beforeBytes)
            {
                findings.Add(new VisualFinding
                {
                    Id = "finding_" + Guid.NewGuid().ToString("N"),
                    Kind = VisualFindingKind.SizeMismatch,
                    Severity = VisualFindingSeverity.Error,
                    Rule = "visual.matrix-baseline",
                    Message = $"No baseline capture exists for {capture.Profile.DisplayText}.",
                    ProfileKey = capture.Profile.Key,
                    Anchor = capture.Source ?? SourceAnchor(request),
                });
                continue;
            }

            var result = _evaluation.Evaluate(
                new VisualCapture
                {
                    Profile = capture.Profile,
                    PngBytes = beforeBytes,
                    Source = beforeNode.Source,
                },
                capture);
            var report = result.Report with
            {
                PrivacyRoute = request.Sensitive ? "offline_rules_sensitive_local_only" : request.PrivacyRoute,
                LocalModelSummary = Clip(request.LocalModelSummary, 4_000),
                Findings = request.LocalModelSummary is null
                    ? result.Report.Findings
                    : result.Report.Findings.Append(new VisualFinding
                    {
                        Id = "finding_" + Guid.NewGuid().ToString("N"),
                        Kind = VisualFindingKind.VisualModel,
                        Severity = VisualFindingSeverity.Info,
                        Rule = "visual.local-model",
                        Message = Clip(request.LocalModelSummary, 500),
                        ProfileKey = capture.Profile.Key,
                        Anchor = capture.Source ?? SourceAnchor(request),
                    }).ToArray(),
            };
            findings.AddRange(report.Findings);

            var diffArtifact = _artifacts.CreateBytes(
                ArtifactKind.Image,
                $"Visual diff · {request.Title} · {capture.Profile.DisplayText}",
                result.DiffPng,
                "image/png",
                ArtifactSource(request),
                taskId: request.TaskId,
                correlationId: document.GraphId,
                description: "Offline pixel diff; red pixels identify changed regions.",
                retention: ArtifactRetentionPolicy.Pinned);
            ArtifactGraphNode? diffNode = null;
            if (diffArtifact is not null)
            {
                diffNode = new ArtifactGraphNode
                {
                    Id = "diff_" + Guid.NewGuid().ToString("N"),
                    Kind = ArtifactGraphNodeKind.Diff,
                    Label = $"Diff · {capture.Profile.DisplayText}",
                    ArtifactId = diffArtifact.Id,
                    ContentHash = Hash(result.DiffPng),
                    MediaType = "image/png",
                    Theme = capture.Profile.Theme,
                    DpiScale = capture.Profile.DpiScale,
                    Width = capture.Profile.Width,
                    Height = capture.Profile.Height,
                    Source = capture.Source ?? SourceAnchor(request),
                };
                nodes.Add(diffNode);
                edges.Add(new ArtifactGraphEdge(beforeNode.Id, diffNode.Id, "compared-in"));
                edges.Add(new ArtifactGraphEdge(afterNode.Id, diffNode.Id, "compared-in"));
            }

            var reportArtifact = _artifacts.CreateText(
                ArtifactKind.Json,
                $"Visual evaluation · {request.Title} · {capture.Profile.DisplayText}",
                JsonSerializer.Serialize(report, JsonOptions),
                ArtifactSource(request),
                taskId: request.TaskId,
                correlationId: document.GraphId,
                description: report.Summary,
                tags: ["visual-evaluation", $"artifact-graph:{document.GraphId}"],
                retention: ArtifactRetentionPolicy.Pinned);
            if (reportArtifact is not null)
            {
                var reportNode = new ArtifactGraphNode
                {
                    Id = "evaluation_" + Guid.NewGuid().ToString("N"),
                    Kind = ArtifactGraphNodeKind.Evaluation,
                    Label = report.Summary,
                    ArtifactId = reportArtifact.Id,
                    ContentHash = reportArtifact.ContentHash,
                    MediaType = "application/json",
                    Theme = capture.Profile.Theme,
                    DpiScale = capture.Profile.DpiScale,
                    Source = capture.Source ?? SourceAnchor(request),
                };
                nodes.Add(reportNode);
                edges.Add(new ArtifactGraphEdge(afterNode.Id, reportNode.Id, "evaluated-by"));
                if (diffNode is not null)
                {
                    edges.Add(new ArtifactGraphEdge(diffNode.Id, reportNode.Id, "reported-by"));
                }
            }
        }

        var testArtifact = PersistTestReceipt(document.GraphId, request, findings);
        if (testArtifact is not null)
        {
            nodes.Add(testArtifact);
            foreach (var evaluationNode in nodes.Where(node => node.Kind == ArtifactGraphNodeKind.Evaluation))
            {
                edges.Add(new ArtifactGraphEdge(evaluationNode.Id, testArtifact.Id, "summarized-by"));
            }
        }
        var provenance = PersistProvenance(document.GraphId, request, document.Revision + 1, "comparison", nodes);
        if (provenance is not null)
        {
            nodes.Add(provenance);
            var provenanceSource = testArtifact
                                   ?? nodes.FirstOrDefault(node => node.Kind == ArtifactGraphNodeKind.Source);
            if (provenanceSource is not null)
            {
                edges.Add(new ArtifactGraphEdge(provenanceSource.Id, provenance.Id, "described-by"));
            }
        }

        var errors = findings.Count(finding => finding.Severity == VisualFindingSeverity.Error);
        var warnings = findings.Count(finding => finding.Severity == VisualFindingSeverity.Warning);
        return _graphs.Save(document with
        {
            Revision = document.Revision + 1,
            Summary = $"{request.Captures.Count} before/after matrix pairs · {errors} errors · {warnings} warnings",
            Nodes = nodes,
            Edges = edges,
            Findings = findings,
            Reproduction = Recipe(request),
        });
    }

    private ArtifactGraphNode CreateSourceNode(
        string graphId,
        VisualArtifactRequest request,
        ArtifactSourceAnchor source)
    {
        ArtifactRecord? artifact = null;
        var fingerprint = EffectiveSourceFingerprint(request);
        if (!string.IsNullOrWhiteSpace(request.SourcePath))
        {
            try
            {
                var fullPath = Path.GetFullPath(request.SourcePath);
                if (File.Exists(fullPath))
                {
                    if (new FileInfo(fullPath).Length <= MaximumSourceSnapshotBytes)
                    {
                        artifact = _artifacts.CreateText(
                            ArtifactKind.CodeSnippet,
                            $"Source · {Path.GetFileName(fullPath)}",
                            File.ReadAllText(fullPath),
                            ArtifactSource(request),
                            taskId: request.TaskId,
                            correlationId: graphId,
                            description: "Pinned source snapshot for a reproducible visual artifact graph.",
                            tags: ["visual-source", $"artifact-graph:{graphId}"],
                            retention: ArtifactRetentionPolicy.Pinned);
                    }
                    artifact ??= _artifacts.CreateFileReference(
                        ArtifactKind.CodeSnippet,
                        $"Source reference · {Path.GetFileName(fullPath)}",
                        fullPath,
                        ArtifactSource(request),
                        taskId: request.TaskId,
                        correlationId: graphId);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                artifact = null;
            }
        }
        return new ArtifactGraphNode
        {
            Id = "source_" + Guid.NewGuid().ToString("N"),
            Kind = ArtifactGraphNodeKind.Source,
            Label = string.IsNullOrWhiteSpace(request.SourcePath)
                ? "UI source"
                : $"Source · {Path.GetFileName(request.SourcePath)}",
            ArtifactId = artifact?.Id,
            ContentHash = artifact?.ContentHash ?? fingerprint,
            MediaType = artifact?.ContentType,
            Source = source,
        };
    }

    private ArtifactGraphNode? PersistScreenshot(
        string graphId,
        VisualArtifactRequest request,
        VisualCapture capture,
        string phase)
    {
        var artifact = _artifacts.CreateBytes(
            ArtifactKind.Screenshot,
            $"{phase} · {request.Title} · {capture.Profile.DisplayText}",
            capture.PngBytes,
            "image/png",
            ArtifactSource(request),
            taskId: request.TaskId,
            correlationId: graphId,
            description: request.Sensitive
                ? "Sensitive visual validation capture; persisted locally and never routed to a cloud model."
                : "Local visual validation capture.",
            retention: ArtifactRetentionPolicy.Pinned);
        return artifact is null
            ? null
            : new ArtifactGraphNode
            {
                Id = $"screenshot_{phase}_" + Guid.NewGuid().ToString("N"),
                Kind = ArtifactGraphNodeKind.Screenshot,
                Label = $"{phase} · {capture.Profile.DisplayText}",
                ArtifactId = artifact.Id,
                ContentHash = Hash(capture.PngBytes),
                MediaType = "image/png",
                Phase = phase,
                Theme = capture.Profile.Theme,
                DpiScale = capture.Profile.DpiScale,
                Width = capture.Profile.Width,
                Height = capture.Profile.Height,
                Source = capture.Source ?? SourceAnchor(request),
            };
    }

    private ArtifactGraphNode? PersistTestReceipt(
        string graphId,
        VisualArtifactRequest request,
        IReadOnlyList<VisualFinding> findings)
    {
        var errors = findings.Count(finding => finding.Severity == VisualFindingSeverity.Error);
        var warnings = findings.Count(finding => finding.Severity == VisualFindingSeverity.Warning);
        var content = $"# Visual validation receipt\n\n" +
                      $"- Rubric: {VisualEvaluationReport.CurrentRubric}\n" +
                      $"- Tool: {request.ToolName}\n" +
                      $"- Model: {request.ModelName}\n" +
                      $"- Matrix captures: {request.Captures.Count}\n" +
                      $"- Errors: {errors}\n" +
                      $"- Warnings: {warnings}\n" +
                      $"- Privacy route: {(request.Sensitive ? "offline/local-only" : request.PrivacyRoute)}\n";
        var artifact = _artifacts.CreateText(
            ArtifactKind.Report,
            $"Visual test receipt · {request.Title}",
            content,
            ArtifactSource(request),
            taskId: request.TaskId,
            correlationId: graphId,
            description: errors == 0 ? "Visual rubric completed without errors." : "Visual rubric requires attention.",
            tags: ["visual-test", $"artifact-graph:{graphId}"],
            retention: ArtifactRetentionPolicy.Pinned);
        return artifact is null
            ? null
            : new ArtifactGraphNode
            {
                Id = "test_" + Guid.NewGuid().ToString("N"),
                Kind = ArtifactGraphNodeKind.Test,
                Label = errors == 0 ? $"Visual test passed · {warnings} warnings" : $"Visual test · {errors} errors",
                ArtifactId = artifact.Id,
                ContentHash = artifact.ContentHash,
                MediaType = "text/markdown",
                Source = SourceAnchor(request),
            };
    }

    private ArtifactGraphNode? PersistProvenance(
        string graphId,
        VisualArtifactRequest request,
        int revision,
        string phase,
        IReadOnlyList<ArtifactGraphNode> nodes)
    {
        var payload = new
        {
            schema = ArtifactReproductionRecipe.CurrentSchema,
            graph_id = graphId,
            revision,
            phase,
            generated_utc = DateTimeOffset.UtcNow,
            tool = request.ToolName,
            model = request.ModelName,
            worktree = request.WorktreeId,
            working_directory = request.WorkingDirectory,
            commands = request.ReproductionCommands.Take(32).ToArray(),
            data_sources = DataSources(request),
            source_fingerprint = EffectiveSourceFingerprint(request),
            matrix = request.Captures.Select(capture => capture.Profile).ToArray(),
            node_hashes = nodes.Where(node => node.ContentHash is not null)
                .Select(node => new { node.Id, node.ContentHash }).ToArray(),
            privacy = new
            {
                sensitive = request.Sensitive,
                pixels_remain_local = true,
                route = request.Sensitive ? "offline_rules_sensitive_local_only" : request.PrivacyRoute,
            },
        };
        var artifact = _artifacts.CreateText(
            ArtifactKind.Json,
            $"Visual provenance · {request.Title} · r{revision}",
            JsonSerializer.Serialize(payload, JsonOptions),
            ArtifactSource(request),
            taskId: request.TaskId,
            correlationId: graphId,
            description: "Reproduction metadata and content hashes; contains no pixels.",
            tags: ["visual-provenance", $"artifact-graph:{graphId}"],
            retention: ArtifactRetentionPolicy.Pinned);
        return artifact is null
            ? null
            : new ArtifactGraphNode
            {
                Id = "provenance_" + Guid.NewGuid().ToString("N"),
                Kind = ArtifactGraphNodeKind.Provenance,
                Label = $"Provenance · {phase} · r{revision}",
                ArtifactId = artifact.Id,
                ContentHash = artifact.ContentHash,
                MediaType = "application/json",
                Source = SourceAnchor(request),
            };
    }

    private static ArtifactReproductionRecipe Recipe(VisualArtifactRequest request) => new()
    {
        Tool = Clip(request.ToolName, 128),
        Model = Clip(request.ModelName, 256),
        WorkingDirectory = request.WorkingDirectory,
        SourceFingerprint = EffectiveSourceFingerprint(request),
        WorktreeId = request.WorktreeId,
        Commands = request.ReproductionCommands.Take(32).ToArray(),
        DataSources = DataSources(request),
        CaptureMatrix = request.Captures.Select(capture => capture.Profile).Distinct().ToArray(),
        PixelsRemainLocal = true,
    };

    private static IReadOnlyList<string> DataSources(VisualArtifactRequest request) =>
        request.DataSources
            .Append(request.SourcePath)
            .Concat(request.Captures.Select(capture => capture.Source?.FilePath))
            .Concat(request.Captures.Select(capture => capture.Source?.PageUrl))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => Clip(value, 2_000))
            .Distinct(StringComparer.Ordinal)
            .Take(64)
            .ToArray();

    private static string? EffectiveSourceFingerprint(VisualArtifactRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.SourceFingerprint))
        {
            return request.SourceFingerprint;
        }
        if (string.IsNullOrWhiteSpace(request.SourcePath))
        {
            return null;
        }
        try
        {
            var fullPath = Path.GetFullPath(request.SourcePath);
            if (!File.Exists(fullPath))
            {
                return null;
            }
            using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                64 * 1024,
                FileOptions.SequentialScan);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static ArtifactSourceAnchor SourceAnchor(VisualArtifactRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.HunkId))
        {
            return new ArtifactSourceAnchor
            {
                Kind = ArtifactAnchorKind.Hunk,
                FilePath = request.SourcePath,
                Line = request.SourceLine,
                HunkId = request.HunkId,
            };
        }
        if (!string.IsNullOrWhiteSpace(request.SourcePath))
        {
            return new ArtifactSourceAnchor
            {
                Kind = ArtifactAnchorKind.File,
                FilePath = request.SourcePath,
                Line = request.SourceLine,
            };
        }
        return new ArtifactSourceAnchor { Kind = ArtifactAnchorKind.None };
    }

    private static ArtifactSource ArtifactSource(VisualArtifactRequest request) => new(
        string.IsNullOrWhiteSpace(request.TaskId) ? ArtifactSourceType.Manual : ArtifactSourceType.Task,
        request.TaskId ?? request.SessionId);

    private static string ProfileKey(ArtifactGraphNode node) =>
        $"{node.Theme?.Trim().ToLowerInvariant()}@{node.DpiScale:0.##}";

    private static string NormalizeGraphId(string? graphId)
    {
        var safe = new string((graphId ?? string.Empty)
            .Where(character => char.IsLetterOrDigit(character) || character is '-' or '_')
            .Take(96)
            .ToArray());
        return safe.Length == 0 ? "visual_" + Guid.NewGuid().ToString("N") : safe;
    }

    private static string Hash(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string Clip(string? value, int maximum)
    {
        var safe = (value ?? string.Empty).Trim();
        return safe.Length <= maximum ? safe : safe[..maximum] + "…";
    }

    private static void Validate(VisualArtifactRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Title);
        if (request.Captures.Count == 0 || request.Captures.Count > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "A visual artifact request requires 1 to 32 captures.");
        }
        if (request.Captures.Any(capture => capture.PngBytes.Length == 0
                                            || capture.Profile.Width <= 0
                                            || capture.Profile.Height <= 0
                                            || capture.Profile.DpiScale is < 0.5 or > 4))
        {
            throw new InvalidDataException("A visual capture is empty or has invalid dimensions/DPI.");
        }
    }
}
