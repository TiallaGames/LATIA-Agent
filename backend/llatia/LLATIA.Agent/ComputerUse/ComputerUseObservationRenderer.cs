using SkiaSharp;

namespace LLATIA.Agent.ComputerUse;

internal static class ComputerUseObservationRenderer
{
    public static ComputerUseFrame MaskOutsideRegions(
        ComputerUseFrame frame,
        IReadOnlyList<ComputerUseNormalizedRegion> regions)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(regions);
        if (regions.Any(region => region.IsFull))
        {
            return frame;
        }

        using var source = SKBitmap.Decode(frame.Bytes)
            ?? throw new InvalidDataException("The native backend returned an unreadable screenshot.");
        using var surface = SKSurface.Create(new SKImageInfo(source.Width, source.Height))
            ?? throw new InvalidOperationException("The normalized-region surface could not be created.");
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Black);
        foreach (var region in regions.Where(region => region.IsValid))
        {
            var rectangle = SKRect.Create(
                (float)(region.X * source.Width),
                (float)(region.Y * source.Height),
                (float)(region.Width * source.Width),
                (float)(region.Height * source.Height));
            canvas.Save();
            canvas.ClipRect(rectangle);
            canvas.DrawBitmap(source, 0, 0);
            canvas.Restore();
        }

        using var image = surface.Snapshot();
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidDataException("The normalized-region screenshot could not be encoded.");
        return new ComputerUseFrame(encoded.ToArray(), "image/png", source.Width, source.Height);
    }

    public static ComputerUseFrame RenderSetOfMarks(ComputerUseObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        var frame = observation.Frame
            ?? throw new InvalidOperationException("Set-of-marks rendering requires a screenshot.");
        if (observation.Elements.Count == 0)
        {
            return frame;
        }

        using var source = SKBitmap.Decode(frame.Bytes)
            ?? throw new InvalidDataException("The native backend returned an unreadable screenshot.");
        using var surface = SKSurface.Create(new SKImageInfo(source.Width, source.Height))
            ?? throw new InvalidOperationException("The set-of-marks surface could not be created.");
        var canvas = surface.Canvas;
        canvas.DrawBitmap(source, 0, 0);
        using var outline = new SKPaint
        {
            Color = new SKColor(30, 129, 202, 235),
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 2,
        };
        using var badge = new SKPaint
        {
            Color = new SKColor(21, 111, 174, 245),
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
        };
        using var label = new SKPaint
        {
            Color = SKColors.White,
            IsAntialias = true,
        };
        using var typeface = SKTypeface.FromFamilyName("Arial", SKFontStyle.Bold);
        using var font = new SKFont(typeface, 14);

        foreach (var element in observation.Elements.Take(100))
        {
            var bounds = element.Bounds;
            if (bounds.IsEmpty) continue;
            var rect = SKRect.Create(bounds.X, bounds.Y, bounds.Width, bounds.Height);
            canvas.DrawRoundRect(rect, 3, 3, outline);
            var text = element.Index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var textWidth = font.MeasureText(text);
            var badgeRect = SKRect.Create(
                Math.Max(0, bounds.X),
                Math.Max(0, bounds.Y - 20),
                Math.Max(22, textWidth + 10),
                20);
            canvas.DrawRoundRect(badgeRect, 4, 4, badge);
            canvas.DrawText(text, badgeRect.Left + 5, badgeRect.Bottom - 5, SKTextAlign.Left, font, label);
        }

        using var image = surface.Snapshot();
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidDataException("The set-of-marks screenshot could not be encoded.");
        return new ComputerUseFrame(encoded.ToArray(), "image/png", source.Width, source.Height);
    }
}
