using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Engine;
using LLATIA.Core.Artifacts;

namespace LLATIA.Services.Agent;

internal sealed class CoreToolResultArtifactSink(IArtifactStore artifacts)
    : IToolResultArtifactSink
{
    private const int ChunkCharacters = 4_000_000;
    private const int MaximumArtifactCharacters = 32_000_000;

    public ValueTask<ToolResultArtifactReceipt?> StoreAsync(
        ToolResultArtifactRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.SanitizedContent.Length == 0
            || request.SanitizedContent.Length > MaximumArtifactCharacters)
        {
            return ValueTask.FromResult<ToolResultArtifactReceipt?>(null);
        }

        var createdIds = new List<string>();
        try
        {
            var expectedParts = (int)Math.Ceiling(
                request.SanitizedContent.Length / (double)ChunkCharacters);
            var offset = 0;
            var part = 0;
            while (offset < request.SanitizedContent.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var length = Math.Min(
                    ChunkCharacters,
                    request.SanitizedContent.Length - offset);
                if (offset + length < request.SanitizedContent.Length
                    && char.IsHighSurrogate(request.SanitizedContent[offset + length - 1]))
                {
                    length--;
                }

                part++;
                var artifact = artifacts.CreateText(
                    ArtifactKind.PlainText,
                    $"Tool result · {SafeToolName(request.ToolName)} · {part}/{expectedParts}",
                    request.SanitizedContent.Substring(offset, length),
                    new ArtifactSource(ArtifactSourceType.Task, "agent-tool-result"),
                    taskId: request.SessionId,
                    correlationId: request.ToolCallId,
                    description: "Complete sanitized tool output retained outside model context.",
                    tags: ["agent-tool-result", "sanitized", "full-output"],
                    retention: ArtifactRetentionPolicy.Default);
                if (artifact is null)
                {
                    DeleteCreated(createdIds);
                    return ValueTask.FromResult<ToolResultArtifactReceipt?>(null);
                }

                createdIds.Add(artifact.Id);
                offset += length;
            }

            var receiptId = createdIds[0];
            if (createdIds.Count > 1)
            {
                var manifest = artifacts.CreateText(
                    ArtifactKind.Json,
                    $"Tool result manifest · {SafeToolName(request.ToolName)}",
                    JsonSerializer.Serialize(new
                    {
                        kind = "llatia.agent.tool-result-manifest",
                        sha256 = request.Sha256,
                        characters = request.SanitizedContent.Length,
                        parts = createdIds,
                    }),
                    new ArtifactSource(ArtifactSourceType.Task, "agent-tool-result"),
                    taskId: request.SessionId,
                    correlationId: request.ToolCallId,
                    description: "Manifest for chunked sanitized tool output.",
                    tags: ["agent-tool-result", "manifest"],
                    retention: ArtifactRetentionPolicy.Default);
                if (manifest is null)
                {
                    DeleteCreated(createdIds);
                    return ValueTask.FromResult<ToolResultArtifactReceipt?>(null);
                }

                receiptId = manifest.Id;
            }

            return ValueTask.FromResult<ToolResultArtifactReceipt?>(new(
                receiptId,
                request.Sha256,
                request.SanitizedContent.Length,
                createdIds.Count));
        }
        catch
        {
            DeleteCreated(createdIds);
            return ValueTask.FromResult<ToolResultArtifactReceipt?>(null);
        }
    }

    private void DeleteCreated(IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            _ = artifacts.Delete(id);
        }
    }

    private static string SafeToolName(string name)
    {
        var normalized = (name ?? string.Empty)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        return normalized.Length switch
        {
            0 => "tool",
            > 64 => normalized[..64],
            _ => normalized,
        };
    }
}
