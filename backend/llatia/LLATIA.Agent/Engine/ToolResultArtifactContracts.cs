namespace LLATIA.Agent.Engine;

public sealed record ToolResultArtifactRequest(
    string SessionId,
    string ToolCallId,
    string ToolName,
    string SanitizedContent,
    string Sha256);

public sealed record ToolResultArtifactReceipt(
    string ArtifactId,
    string Sha256,
    int OriginalCharacters,
    int PartCount);

public interface IToolResultArtifactSink
{
    ValueTask<ToolResultArtifactReceipt?> StoreAsync(
        ToolResultArtifactRequest request,
        CancellationToken cancellationToken = default);
}
