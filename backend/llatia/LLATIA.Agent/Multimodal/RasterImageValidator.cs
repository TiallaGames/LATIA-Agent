using System.Runtime.InteropServices;
using SkiaSharp;

namespace LLATIA.Agent.Multimodal;

internal static class RasterImageValidator
{
    internal const int MaximumFrames = 100;
    internal const long MaximumAggregatePixels = 100_000_000;

    private static readonly SemaphoreSlim DecodeGate = new(
        Math.Clamp(Environment.ProcessorCount / 2, 1, 2),
        Math.Clamp(Environment.ProcessorCount / 2, 1, 2));

    public static Task ValidateBytesAsync(
        byte[] bytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return ValidateArraySegmentAsync(bytes, 0, bytes.Length, cancellationToken);
    }

    public static Task ValidateBytesAsync(
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken = default)
    {
        if (MemoryMarshal.TryGetArray(bytes, out var segment)
            && segment.Array is not null)
        {
            return ValidateArraySegmentAsync(
                segment.Array,
                segment.Offset,
                segment.Count,
                cancellationToken);
        }

        var copy = bytes.ToArray();
        return ValidateArraySegmentAsync(copy, 0, copy.Length, cancellationToken);
    }

    public static async Task<RasterCropResult> CropValidatedBytesAsync(
        byte[] bytes,
        int x1,
        int y1,
        int x2,
        int y2,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        await DecodeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(
                    () => CropValidatedBytesCore(bytes, x1, y1, x2, y2, cancellationToken),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            DecodeGate.Release();
        }
    }

    private static Task ValidateArraySegmentAsync(
        byte[] bytes,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        return ValidateAsync(
            () =>
            {
                var stream = new MemoryStream(
                    bytes,
                    offset,
                    count,
                    writable: false,
                    publiclyVisible: true);
                try
                {
                    var codec = SKCodec.Create(stream, out var result);
                    return (codec, result);
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
            },
            cancellationToken);
    }

    private static async Task ValidateAsync(
        Func<(SKCodec? Codec, SKCodecResult CreateResult)> createCodec,
        CancellationToken cancellationToken)
    {
        await DecodeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(
                    () => ValidateCore(createCodec, cancellationToken),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            DecodeGate.Release();
        }
    }

    private static void ValidateCore(
        Func<(SKCodec? Codec, SKCodecResult CreateResult)> createCodec,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var (codec, createResult) = createCodec();
            using (codec)
            {
                if (codec is null)
                {
                    throw InvalidImage(createResult);
                }

                var sourceInfo = codec.Info;
                if (sourceInfo.Width <= 0 || sourceInfo.Height <= 0)
                {
                    throw new InvalidDataException("The image has invalid pixel dimensions.");
                }

                var encodedFrameCount = codec.FrameCount;
                var frameCount = Math.Max(encodedFrameCount, 1);
                if (frameCount > MaximumFrames)
                {
                    throw new InvalidDataException(
                        $"The image contains {frameCount:N0} frames; at most {MaximumFrames:N0} can be validated.");
                }

                long pixelsPerFrame;
                long aggregatePixels;
                try
                {
                    pixelsPerFrame = checked((long)sourceInfo.Width * sourceInfo.Height);
                    aggregatePixels = checked(pixelsPerFrame * frameCount);
                }
                catch (OverflowException exception)
                {
                    throw new InvalidDataException("The image dimensions exceed the validation limit.", exception);
                }

                if (aggregatePixels > MaximumAggregatePixels)
                {
                    throw new InvalidDataException(
                        "The image exceeds the decoded-pixel safety limit " +
                        $"({aggregatePixels:N0} across {frameCount:N0} frame(s); " +
                        $"maximum {MaximumAggregatePixels:N0}).");
                }

                var decodeInfo = new SKImageInfo(
                    sourceInfo.Width,
                    sourceInfo.Height,
                    SKColorType.Bgra8888,
                    SKAlphaType.Premul);
                using var bitmap = new SKBitmap(decodeInfo);
                if (bitmap.GetPixels() == IntPtr.Zero)
                {
                    throw new InvalidDataException("The image could not allocate a bounded decode buffer.");
                }

                for (var frameIndex = 0; frameIndex < frameCount; frameIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bitmap.Erase(SKColors.Transparent);
                    var options = encodedFrameCount > 0
                        ? new SKCodecOptions(frameIndex)
                        : SKCodecOptions.Default;
                    var result = codec.GetPixels(
                        decodeInfo,
                        bitmap.GetPixels(),
                        bitmap.RowBytes,
                        options);
                    if (result != SKCodecResult.Success)
                    {
                        throw InvalidImage(result, frameIndex, frameCount);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new InvalidDataException(
                "The image could not be fully decoded under the validation limits.",
                exception);
        }
    }

    private static RasterCropResult CropValidatedBytesCore(
        byte[] bytes,
        int x1,
        int y1,
        int x2,
        int y2,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var bitmap = SKBitmap.Decode(bytes)
                           ?? throw new InvalidDataException("The validated image could not be decoded for cropping.");
        var width = bitmap.Width;
        var height = bitmap.Height;
        if (width <= 0 || height <= 0)
        {
            throw new InvalidDataException("The image has invalid pixel dimensions.");
        }

        var croppedX1 = Math.Clamp(x1, 0, width);
        var croppedY1 = Math.Clamp(y1, 0, height);
        var croppedX2 = Math.Clamp(x2, 0, width);
        var croppedY2 = Math.Clamp(y2, 0, height);
        if (croppedX2 <= croppedX1 || croppedY2 <= croppedY1)
        {
            throw new RasterRegionException(
                $"Invalid region [{x1}, {y1}, {x2}, {y2}]: it has no area after clamping to " +
                $"the {width}x{height} image. Use x1<x2 and y1<y2 inside [0, 0, {width}, {height}].");
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var image = SKImage.FromBitmap(bitmap);
        using var cropped = image.Subset(new SKRectI(croppedX1, croppedY1, croppedX2, croppedY2))
                            ?? throw new InvalidDataException("The requested image region could not be cropped.");
        using var encoded = cropped.Encode(SKEncodedImageFormat.Png, 100)
                            ?? throw new InvalidDataException("The cropped image could not be encoded.");
        var output = encoded.ToArray();
        if (output.Length == 0)
        {
            throw new InvalidDataException("The cropped image is empty.");
        }

        return new RasterCropResult(
            output,
            width,
            height,
            croppedX1,
            croppedY1,
            croppedX2,
            croppedY2);
    }

    private static InvalidDataException InvalidImage(
        SKCodecResult result,
        int frameIndex = 0,
        int frameCount = 1)
    {
        var frame = frameCount > 1 ? $" frame {frameIndex + 1:N0}/{frameCount:N0}" : string.Empty;
        return result switch
        {
            SKCodecResult.IncompleteInput =>
                new InvalidDataException($"The image{frame} is truncated or incomplete."),
            SKCodecResult.ErrorInInput or SKCodecResult.InvalidInput =>
                new InvalidDataException($"The image{frame} contains invalid encoded data."),
            _ => new InvalidDataException(
                $"The image{frame} could not be fully decoded ({result})."),
        };
    }

    internal sealed record RasterCropResult(
        byte[] Bytes,
        int OriginalWidth,
        int OriginalHeight,
        int X1,
        int Y1,
        int X2,
        int Y2);

    internal sealed class RasterRegionException(string message) : Exception(message);
}
