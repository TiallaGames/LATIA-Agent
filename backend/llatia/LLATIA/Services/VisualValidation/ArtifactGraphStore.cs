using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using LLATIA.Core.Artifacts;

namespace LLATIA.Agent.ArtifactGraph;

public sealed class ArtifactGraphStore : IArtifactGraphStore
{
    public const string ManifestTag = "artifact-graph";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly IArtifactStore _artifacts;

    public ArtifactGraphStore(IArtifactStore artifacts)
    {
        _artifacts = artifacts ?? throw new ArgumentNullException(nameof(artifacts));
    }

    public ArtifactGraphSnapshot? Save(ArtifactGraphDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (string.IsNullOrWhiteSpace(document.GraphId)
            || string.IsNullOrWhiteSpace(document.Title)
            || document.Reproduction is null)
        {
            return null;
        }

        var normalized = document with
        {
            GraphId = NormalizeId(document.GraphId),
            Title = Clip(document.Title, 160) ?? "Visual artifact",
            Summary = Clip(document.Summary, 500),
            Revision = Math.Max(1, document.Revision),
            UpdatedUtc = DateTimeOffset.UtcNow,
            Nodes = document.Nodes.Take(500).ToArray(),
            Edges = document.Edges.Take(1_000).ToArray(),
            Annotations = document.Annotations.Take(500).ToArray(),
            Findings = document.Findings.Take(2_000).ToArray(),
        };
        var content = JsonSerializer.Serialize(normalized, JsonOptions);
        var artifact = _artifacts.CreateText(
            ArtifactKind.Json,
            $"Visual artifact graph · {normalized.Title} · r{normalized.Revision}",
            content,
            new ArtifactSource(
                string.IsNullOrWhiteSpace(normalized.TaskId)
                    ? ArtifactSourceType.Manual
                    : ArtifactSourceType.Task,
                normalized.TaskId ?? normalized.SessionId),
            taskId: normalized.TaskId,
            correlationId: normalized.GraphId,
            description: "Versioned source/preview/screenshot/test/diff/provenance graph; independent of chat history.",
            tags:
            [
                ManifestTag,
                $"artifact-graph:{normalized.GraphId}",
                $"artifact-graph-revision:{normalized.Revision}",
            ],
            retention: ArtifactRetentionPolicy.Pinned);
        return artifact is null
            ? null
            : new ArtifactGraphSnapshot(normalized, artifact.Id, artifact.CreatedUtc);
    }

    public ArtifactGraphSnapshot? Get(string graphId)
    {
        var normalized = NormalizeId(graphId);
        return _artifacts.ByCorrelation(normalized)
            .Where(item => item.Kind == ArtifactKind.Json && item.Tags.Contains(ManifestTag))
            .OrderByDescending(item => item.CreatedUtc)
            .Select(Parse)
            .FirstOrDefault(item => item is not null);
    }

    public IReadOnlyList<ArtifactGraphSnapshot> Recent(int maximum = 30)
    {
        var snapshots = _artifacts.ByTag(ManifestTag, Math.Clamp(maximum * 8, 8, 500))
            .Select(Parse)
            .Where(item => item is not null)
            .Cast<ArtifactGraphSnapshot>()
            .GroupBy(item => item.Document.GraphId, StringComparer.Ordinal)
            .Select(group => group
                .OrderByDescending(item => item.Document.Revision)
                .ThenByDescending(item => item.SavedUtc)
                .First())
            .OrderByDescending(item => item.Document.UpdatedUtc)
            .Take(Math.Clamp(maximum, 1, 100))
            .ToArray();
        return snapshots;
    }

    public ArtifactGraphSnapshot? AddAnnotation(string graphId, ArtifactAnnotation annotation)
    {
        ArgumentNullException.ThrowIfNull(annotation);
        var current = Get(graphId);
        if (current is null || current.Document.Nodes.All(node => node.Id != annotation.NodeId))
        {
            return null;
        }

        var safe = annotation with
        {
            Id = string.IsNullOrWhiteSpace(annotation.Id)
                ? "annotation_" + Guid.NewGuid().ToString("N")
                : NormalizeId(annotation.Id),
            Body = Clip(annotation.Body, 2_000) ?? string.Empty,
            X = Math.Clamp(annotation.X, 0, 1),
            Y = Math.Clamp(annotation.Y, 0, 1),
            Width = Math.Clamp(annotation.Width, 0.001, 1),
            Height = Math.Clamp(annotation.Height, 0.001, 1),
        };
        var document = current.Document with
        {
            Revision = current.Document.Revision + 1,
            Annotations = current.Document.Annotations.Append(safe).ToArray(),
            Summary = $"{current.Document.Findings.Count} findings · {current.Document.Annotations.Count + 1} annotations",
        };
        return Save(document);
    }

    private ArtifactGraphSnapshot? Parse(ArtifactMetadata metadata)
    {
        try
        {
            var text = _artifacts.GetText(metadata.Id);
            var document = string.IsNullOrWhiteSpace(text)
                ? null
                : JsonSerializer.Deserialize<ArtifactGraphDocument>(text, JsonOptions);
            return document is null
                ? null
                : new ArtifactGraphSnapshot(document, metadata.Id, metadata.CreatedUtc);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string NormalizeId(string? value)
    {
        var safe = new string((value ?? string.Empty)
            .Trim()
            .Where(character => char.IsLetterOrDigit(character) || character is '-' or '_')
            .Take(96)
            .ToArray());
        return safe.Length == 0 ? "graph_" + Guid.NewGuid().ToString("N") : safe;
    }

    private static string? Clip(string? value, int maximum)
    {
        var safe = value?.Trim();
        if (string.IsNullOrEmpty(safe))
        {
            return safe;
        }
        return safe.Length <= maximum ? safe : safe[..maximum] + "…";
    }
}
