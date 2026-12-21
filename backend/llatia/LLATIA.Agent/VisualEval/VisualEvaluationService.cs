using System.Globalization;
using SkiaSharp;

namespace LLATIA.Agent.ArtifactGraph;

public sealed class VisualEvaluationService
{
    private const int MaximumEvaluationWidth = 2_048;
    private const int MaximumEvaluationHeight = 2_048;
    private const int PixelDeltaThreshold = 18;

    public VisualEvaluationResult Evaluate(VisualCapture baseline, VisualCapture current)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(current);
        using var beforeDecoded = Decode(baseline.PngBytes);
        using var afterDecoded = Decode(current.PngBytes);
        var targetWidth = Math.Clamp(Math.Max(beforeDecoded.Width, afterDecoded.Width), 1, MaximumEvaluationWidth);
        var targetHeight = Math.Clamp(Math.Max(beforeDecoded.Height, afterDecoded.Height), 1, MaximumEvaluationHeight);
        using var before = Scale(beforeDecoded, targetWidth, targetHeight);
        using var after = Scale(afterDecoded, targetWidth, targetHeight);
        using var diff = new SKBitmap(targetWidth, targetHeight, SKColorType.Rgba8888, SKAlphaType.Premul);

        long changed = 0;
        double totalDelta = 0;
        var minX = targetWidth;
        var minY = targetHeight;
        var maxX = -1;
        var maxY = -1;
        for (var y = 0; y < targetHeight; y++)
        {
            for (var x = 0; x < targetWidth; x++)
            {
                var left = before.GetPixel(x, y);
                var right = after.GetPixel(x, y);
                var delta = Math.Abs(left.Red - right.Red)
                            + Math.Abs(left.Green - right.Green)
                            + Math.Abs(left.Blue - right.Blue)
                            + Math.Abs(left.Alpha - right.Alpha);
                totalDelta += delta / 1_020d;
                if (delta >= PixelDeltaThreshold)
                {
                    changed++;
                    minX = Math.Min(minX, x);
                    minY = Math.Min(minY, y);
                    maxX = Math.Max(maxX, x);
                    maxY = Math.Max(maxY, y);
                    diff.SetPixel(x, y, Blend(right, new SKColor(255, 48, 96), 0.72));
                }
                else
                {
                    var gray = (byte)Math.Round((right.Red + right.Green + right.Blue) / 3d);
                    diff.SetPixel(x, y, new SKColor(gray, gray, gray, 90));
                }
            }
        }

        var pixels = (long)targetWidth * targetHeight;
        var ratio = pixels == 0 ? 0 : changed / (double)pixels;
        var mean = pixels == 0 ? 0 : totalDelta / pixels;
        var findings = EvaluateElements(current).ToList();
        if (beforeDecoded.Width != afterDecoded.Width || beforeDecoded.Height != afterDecoded.Height)
        {
            findings.Add(Finding(
                VisualFindingKind.SizeMismatch,
                VisualFindingSeverity.Warning,
                "visual.viewport-size",
                $"Baseline is {beforeDecoded.Width}×{beforeDecoded.Height}; current is {afterDecoded.Width}×{afterDecoded.Height}.",
                current.Profile,
                current.Source));
        }
        if (changed > 0)
        {
            findings.Add(new VisualFinding
            {
                Id = "finding_" + Guid.NewGuid().ToString("N"),
                Kind = VisualFindingKind.PixelDifference,
                Severity = ratio > 0.5 ? VisualFindingSeverity.Warning : VisualFindingSeverity.Info,
                Rule = "visual.pixel-diff",
                Message = $"{ratio:P2} of evaluated pixels changed.",
                ProfileKey = current.Profile.Key,
                Anchor = current.Source,
                X = minX / (double)targetWidth,
                Y = minY / (double)targetHeight,
                Width = (maxX - minX + 1) / (double)targetWidth,
                Height = (maxY - minY + 1) / (double)targetHeight,
            });
        }

        using var image = SKImage.FromBitmap(diff);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return new VisualEvaluationResult(
            new VisualEvaluationReport
            {
                Profile = current.Profile,
                ChangedPixelRatio = ratio,
                MeanColorDelta = mean,
                Similarity = Math.Clamp(1 - mean, 0, 1),
                Findings = findings,
            },
            encoded.ToArray());
    }

    public IReadOnlyList<VisualFinding> EvaluateElements(VisualCapture capture)
    {
        var findings = new List<VisualFinding>();
        foreach (var element in capture.Elements.Where(element => element.IsVisible).Take(2_000))
        {
            var anchor = element.Anchor ?? capture.Source;
            var role = element.Role.Trim().ToLowerInvariant();
            if (NeedsAccessibleName(role, element.IsFocusable) && string.IsNullOrWhiteSpace(element.Name))
            {
                findings.Add(Finding(
                    VisualFindingKind.AccessibleName,
                    VisualFindingSeverity.Error,
                    "a11y.name",
                    $"Focusable {role} has no accessible name.",
                    capture.Profile,
                    anchor,
                    element));
            }

            var dpi = Math.Max(0.5, capture.Profile.DpiScale);
            if (element.IsFocusable && (element.Width < 24 * dpi || element.Height < 24 * dpi))
            {
                findings.Add(Finding(
                    VisualFindingKind.TargetSize,
                    VisualFindingSeverity.Warning,
                    "a11y.target-size",
                    $"{Label(element)} is {element.Width / dpi:0}×{element.Height / dpi:0} DIP; interactive targets should be at least 24×24 DIP.",
                    capture.Profile,
                    anchor,
                    element));
            }

            var outside = element.X < -0.5
                          || element.Y < -0.5
                          || element.X + element.Width > capture.Profile.Width + 0.5
                          || element.Y + element.Height > capture.Profile.Height + 0.5;
            if (outside || element.HasContentOverflow)
            {
                findings.Add(Finding(
                    VisualFindingKind.Overflow,
                    outside ? VisualFindingSeverity.Error : VisualFindingSeverity.Warning,
                    outside ? "layout.viewport-overflow" : "layout.content-overflow",
                    outside
                        ? $"{Label(element)} extends beyond the {capture.Profile.Width}×{capture.Profile.Height} viewport."
                        : $"{Label(element)} clips or scrolls its own content.",
                    capture.Profile,
                    anchor,
                    element));
            }

            if (TryColor(element.Foreground, out var foreground)
                && TryColor(element.Background, out var background))
            {
                var ratio = ContrastRatio(foreground, background);
                var threshold = element.FontSize >= 18 * dpi || element.FontSize >= 14 * dpi && element.IsBold ? 3d : 4.5d;
                if (ratio + 0.01 < threshold)
                {
                    findings.Add(Finding(
                        VisualFindingKind.Contrast,
                        VisualFindingSeverity.Error,
                        "a11y.text-contrast",
                        $"{Label(element)} has {ratio:0.00}:1 contrast; this text requires {threshold:0.0}:1.",
                        capture.Profile,
                        anchor,
                        element));
                }
            }
        }
        return findings;
    }

    private static SKBitmap Decode(byte[] bytes)
    {
        if (bytes is not { Length: > 0 })
        {
            throw new InvalidDataException("Visual capture is empty.");
        }
        return SKBitmap.Decode(bytes)
               ?? throw new InvalidDataException("Visual capture is not a supported raster image.");
    }

    private static SKBitmap Scale(SKBitmap source, int width, int height)
    {
        var result = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(result);
        canvas.Clear(SKColors.Transparent);
        using var paint = new SKPaint { IsAntialias = true };
        canvas.DrawBitmap(source, new SKRect(0, 0, width, height), paint);
        return result;
    }

    private static SKColor Blend(SKColor source, SKColor overlay, double amount)
    {
        byte Mix(byte left, byte right) => (byte)Math.Clamp(Math.Round(left * (1 - amount) + right * amount), 0, 255);
        return new SKColor(Mix(source.Red, overlay.Red), Mix(source.Green, overlay.Green), Mix(source.Blue, overlay.Blue), 255);
    }

    private static VisualFinding Finding(
        VisualFindingKind kind,
        VisualFindingSeverity severity,
        string rule,
        string message,
        VisualCaptureProfile profile,
        ArtifactSourceAnchor? anchor,
        VisualAuditElement? element = null) => new()
        {
            Id = "finding_" + Guid.NewGuid().ToString("N"),
            Kind = kind,
            Severity = severity,
            Rule = rule,
            Message = message,
            ProfileKey = profile.Key,
            Anchor = anchor,
            X = element is null ? null : Math.Clamp(element.X / Math.Max(1, profile.Width), 0, 1),
            Y = element is null ? null : Math.Clamp(element.Y / Math.Max(1, profile.Height), 0, 1),
            Width = element is null ? null : Math.Clamp(element.Width / Math.Max(1, profile.Width), 0, 1),
            Height = element is null ? null : Math.Clamp(element.Height / Math.Max(1, profile.Height), 0, 1),
        };

    private static bool NeedsAccessibleName(string role, bool focusable) =>
        focusable || role is "button" or "link" or "textbox" or "checkbox" or "radio" or "switch" or "combobox";

    private static string Label(VisualAuditElement element) => string.IsNullOrWhiteSpace(element.Name)
        ? element.Role
        : $"{element.Role} ‘{element.Name.Trim()}’";

    private static bool TryColor(string? value, out SKColor color)
    {
        color = default;
        var text = value?.Trim();
        if (string.IsNullOrWhiteSpace(text) || text.Equals("transparent", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (text[0] == '#')
        {
            var hex = text[1..];
            if (hex.Length == 3)
            {
                hex = string.Concat(hex.Select(character => new string(character, 2)));
            }
            if (hex.Length == 8)
            {
                hex = hex[2..];
            }
            if (hex.Length == 6 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            {
                color = new SKColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
                return true;
            }
        }
        if ((text.StartsWith("rgb(", StringComparison.OrdinalIgnoreCase)
             || text.StartsWith("rgba(", StringComparison.OrdinalIgnoreCase))
            && text.IndexOf('(') is var open
            && text.LastIndexOf(')') is var close
            && close > open)
        {
            var parts = text[(open + 1)..close].Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length >= 3
                && byte.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var red)
                && byte.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var green)
                && byte.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var blue))
            {
                color = new SKColor(red, green, blue);
                return true;
            }
        }
        return false;
    }

    private static double ContrastRatio(SKColor first, SKColor second)
    {
        var lighter = Math.Max(Luminance(first), Luminance(second));
        var darker = Math.Min(Luminance(first), Luminance(second));
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double Luminance(SKColor color)
    {
        static double Channel(byte channel)
        {
            var value = channel / 255d;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(color.Red) + 0.7152 * Channel(color.Green) + 0.0722 * Channel(color.Blue);
    }
}
