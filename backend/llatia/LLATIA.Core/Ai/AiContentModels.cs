
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace LLATIA.Core.Ai;

public enum AiContentPartKind { Text, ImageUrl, ImageArtifactRef, ScreenshotArtifactRef, AudioArtifactRef, FileArtifactRef }

public enum AiMediaSourceKind { UserUpload, UnityScreenshot, BrowserScreenshot, DesktopCapture, Artifact, File, Clipboard }

public enum AiMediaTrust { Trusted, Untrusted }

public sealed record AiMediaMetadata
{
    public string MimeType { get; init; } = "";
    public string Title { get; init; } = "";
    public long? SizeBytes { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public int? DurationMs { get; init; }
    public int? SampleRate { get; init; }
    public AiMediaSourceKind Source { get; init; } = AiMediaSourceKind.UserUpload;
    public AiMediaTrust Trust { get; init; } = AiMediaTrust.Untrusted;
    public bool Sensitive { get; init; }

    public string RedactedSummary =>
        $"{(string.IsNullOrEmpty(Title) ? "(untitled)" : Title)} · {(string.IsNullOrEmpty(MimeType) ? "?" : MimeType)}" +
        (SizeBytes is { } b ? $" · {b / 1024} KB" : "") +
        (Width is { } w && Height is { } h ? $" · {w}x{h}" : "") +
        (DurationMs is { } d ? $" · {d} ms" : "") +
        $" · {Source} · {Trust}{(Sensitive ? " · SENSITIVE" : "")}";
}

public sealed record AiMediaRef
{
    public string ArtifactId { get; init; } = "";
    public string Url { get; init; } = "";
    public AiMediaMetadata Metadata { get; init; } = new();

    public bool IsArtifact => ArtifactId.Length > 0;

    public string RedactedDisplay
    {
        get
        {
            if (IsArtifact) return "artifact:" + ArtifactId;
            if (Url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var semi = Url.IndexOf(';');
                return "data-url (" + (semi > 5 ? Url[5..semi] : "binary") + $", {Url.Length / 1024} KB)";
            }
            try { var u = new Uri(Url, UriKind.Absolute); return $"{u.Scheme}://{u.Host}/…"; }
            catch { return "(invalid url)"; }
        }
    }

    public static AiMediaRef ForArtifact(string artifactId, AiMediaMetadata? metadata = null) =>
        new() { ArtifactId = artifactId ?? "", Metadata = metadata ?? new AiMediaMetadata { Source = AiMediaSourceKind.Artifact } };
    public static AiMediaRef ForUrl(string url, AiMediaMetadata? metadata = null) =>
        new() { Url = url ?? "", Metadata = metadata ?? new AiMediaMetadata() };
}

public abstract record AiContentPart
{
    public abstract AiContentPartKind Kind { get; }
    public abstract string RedactedDisplay { get; }
}

public sealed record AiTextPart(string Text) : AiContentPart
{
    public override AiContentPartKind Kind => AiContentPartKind.Text;
    public override string RedactedDisplay => $"text ({(Text ?? "").Length} ch)";
}

public sealed record AiImagePart(AiMediaRef Media) : AiContentPart
{
    public override AiContentPartKind Kind => Media.IsArtifact ? AiContentPartKind.ImageArtifactRef : AiContentPartKind.ImageUrl;
    public override string RedactedDisplay => "image " + Media.RedactedDisplay;
}

public sealed record AiScreenshotPart(AiMediaRef Media) : AiContentPart
{
    public override AiContentPartKind Kind => AiContentPartKind.ScreenshotArtifactRef;
    public override string RedactedDisplay => "screenshot " + Media.RedactedDisplay;
}

public sealed record AiAudioPart(AiMediaRef Media) : AiContentPart
{
    public override AiContentPartKind Kind => AiContentPartKind.AudioArtifactRef;
    public override string RedactedDisplay => "audio " + Media.RedactedDisplay;
}

public sealed record AiFilePart(AiMediaRef Media) : AiContentPart
{
    public override AiContentPartKind Kind => AiContentPartKind.FileArtifactRef;
    public override string RedactedDisplay => "file " + Media.RedactedDisplay;
}

public static class AiContentParts
{
    public static bool HasMedia(IReadOnlyList<AiContentPart>? parts) =>
        parts is { Count: > 0 } && parts.Any(p => p.Kind != AiContentPartKind.Text);

    public static bool HasImage(IReadOnlyList<AiContentPart>? parts) =>
        parts is { Count: > 0 } && parts.Any(p => p.Kind is AiContentPartKind.ImageUrl or AiContentPartKind.ImageArtifactRef or AiContentPartKind.ScreenshotArtifactRef);

    public static bool HasAudio(IReadOnlyList<AiContentPart>? parts) =>
        parts is { Count: > 0 } && parts.Any(p => p.Kind == AiContentPartKind.AudioArtifactRef);

    public static string Describe(IReadOnlyList<AiContentPart>? parts, int maxParts = 6)
    {
        if (parts is not { Count: > 0 }) return "";
        var sb = new StringBuilder();
        foreach (var p in parts.Take(maxParts)) sb.Append('[').Append(p.RedactedDisplay).Append("] ");
        if (parts.Count > maxParts) sb.Append($"(+{parts.Count - maxParts} more)");
        return sb.ToString().TrimEnd();
    }
}
