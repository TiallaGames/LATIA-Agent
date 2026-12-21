
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace LLATIA.Agent.Multimodal;

public sealed record ImageAttachmentReference(
    string Id,
    string Path,
    string Name,
    string MediaType,
    long Length,
    string Sha256);

public sealed class ImageAttachmentStore
{
    public const long MaxImageBytes = 25L * 1024 * 1024;
    public const long MaxPendingBytes = 100L * 1024 * 1024;
    public const int MaxPendingImages = 16;

    private readonly string _byteAttachmentDirectory;
    private readonly ConcurrentDictionary<string, List<ImageAttachmentReference>> _pending =
        new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public ImageAttachmentStore(string byteAttachmentDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(byteAttachmentDirectory);
        _byteAttachmentDirectory = Path.GetFullPath(byteAttachmentDirectory);
    }

    public async Task<ImageAttachmentReference> AttachPathAsync(
        string sessionId,
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        var info = new FileInfo(fullPath);
        if (!info.Exists)
        {
            throw new FileNotFoundException("The selected image no longer exists.", fullPath);
        }

        await using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        ValidateLength(stream.Length);
        var bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);

        return await AttachBytesAsync(sessionId, bytes, info.Name, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<ImageAttachmentReference> AttachBytesAsync(
        string sessionId,
        ReadOnlyMemory<byte> bytes,
        string? fileName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ValidateLength(bytes.Length);
        var format = DetectFormat(bytes.Span)
            ?? throw new InvalidDataException("Only PNG, JPEG, GIF, WebP, and BMP images are supported.");
        await RasterImageValidator.ValidateBytesAsync(bytes, cancellationToken)
            .ConfigureAwait(false);
        var digest = Convert.ToHexString(SHA256.HashData(bytes.Span)).ToLowerInvariant();
        var safeName = NormalizeName(fileName, digest, format.Extension);
        Directory.CreateDirectory(_byteAttachmentDirectory);
        var persistedPath = Path.Combine(_byteAttachmentDirectory, $"{digest}{format.Extension}");
        if (!File.Exists(persistedPath))
        {
            var temporaryPath = persistedPath + $".{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllBytesAsync(temporaryPath, bytes.ToArray(), cancellationToken)
                    .ConfigureAwait(false);
                try
                {
                    File.Move(temporaryPath, persistedPath, overwrite: false);
                }
                catch (IOException) when (File.Exists(persistedPath))
                {
                }
            }
            finally
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        return AddPending(sessionId, new ImageAttachmentReference(
            digest[..16],
            persistedPath,
            safeName,
            format.MediaType,
            bytes.Length,
            digest));
    }

    public bool Detach(string sessionId, string attachmentIdOrPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(attachmentIdOrPath);
        lock (_gate)
        {
            if (!_pending.TryGetValue(sessionId, out var attachments))
            {
                return false;
            }

            var removed = attachments.RemoveAll(item =>
                string.Equals(item.Id, attachmentIdOrPath, StringComparison.Ordinal)
                || string.Equals(item.Path, attachmentIdOrPath, StringComparison.OrdinalIgnoreCase)) > 0;
            if (attachments.Count == 0)
            {
                _pending.TryRemove(sessionId, out _);
            }

            return removed;
        }
    }

    public IReadOnlyList<ImageAttachmentReference> Consume(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        lock (_gate)
        {
            return _pending.TryRemove(sessionId, out var attachments)
                ? attachments.ToArray()
                : Array.Empty<ImageAttachmentReference>();
        }
    }

    public void Clear(string sessionId)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            lock (_gate)
            {
                _pending.TryRemove(sessionId, out _);
            }
        }
    }

    private ImageAttachmentReference AddPending(
        string sessionId,
        ImageAttachmentReference attachment)
    {
        lock (_gate)
        {
            var attachments = _pending.GetOrAdd(sessionId, static _ => []);
            var duplicate = attachments.FirstOrDefault(item =>
                string.Equals(item.Sha256, attachment.Sha256, StringComparison.Ordinal));
            if (duplicate is not null)
            {
                return duplicate;
            }

            if (attachments.Count >= MaxPendingImages)
            {
                throw new InvalidOperationException($"A prompt can contain at most {MaxPendingImages} images.");
            }

            if (attachments.Sum(item => item.Length) + attachment.Length > MaxPendingBytes)
            {
                throw new InvalidOperationException("The pending images exceed the 100 MiB prompt limit.");
            }

            attachments.Add(attachment);
            return attachment;
        }
    }

    private static void ValidateLength(long length)
    {
        if (length <= 0)
        {
            throw new InvalidDataException("The selected image is empty.");
        }

        if (length > MaxImageBytes)
        {
            throw new InvalidDataException("Each image must be 25 MiB or smaller.");
        }
    }

    private static string NormalizeName(string? fileName, string digest, string extension)
    {
        var name = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(name))
        {
            return $"pasted-{digest[..8]}{extension}";
        }

        return name.Length <= 180 ? name : name[..180];
    }

    internal static (string MediaType, string Extension)? DetectFormat(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 8
            && data[0] == 0x89
            && data[1] == (byte)'P'
            && data[2] == (byte)'N'
            && data[3] == (byte)'G'
            && data[4] == 0x0d
            && data[5] == 0x0a
            && data[6] == 0x1a
            && data[7] == 0x0a)
        {
            return ("image/png", ".png");
        }

        if (data.Length >= 3 && data[0] == 0xff && data[1] == 0xd8 && data[2] == 0xff)
        {
            return ("image/jpeg", ".jpg");
        }

        if (data.Length >= 6 && (data[..6].SequenceEqual("GIF87a"u8) || data[..6].SequenceEqual("GIF89a"u8)))
        {
            return ("image/gif", ".gif");
        }

        if (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            return ("image/webp", ".webp");
        }

        if (data.Length >= 2 && data[..2].SequenceEqual("BM"u8))
        {
            return ("image/bmp", ".bmp");
        }

        return null;
    }
}
