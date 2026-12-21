using System.Text;

namespace LLATIA.Agent.Tools;

internal static class SymlinkSafeSpillWriter
{
    private static readonly UTF8Encoding Utf8WithoutBom = new(
        encoderShouldEmitUTF8Identifier: false);

    public static async Task WriteTextAsync(
        string directory,
        string path,
        string content,
        CancellationToken cancellationToken)
    {
        var fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var fullPath = Path.GetFullPath(path);
        if (!string.Equals(
                Path.GetDirectoryName(fullPath),
                fullDirectory,
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal))
        {
            throw new IOException("The spill target must be a direct child of its cache directory.");
        }

        EnsureRealDirectory(fullDirectory);

        var temporary = Path.Combine(
            fullDirectory,
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(
                             temporary,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             16 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            await using (var writer = new StreamWriter(
                             stream,
                             Utf8WithoutBom,
                             16 * 1024,
                             leaveOpen: false))
            {
                await writer.WriteAsync(content.AsMemory(), cancellationToken).ConfigureAwait(false);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            RemoveExistingLeaf(fullPath);
            File.Move(temporary, fullPath, overwrite: false);
            temporary = string.Empty;
        }
        finally
        {
            if (temporary.Length > 0)
            {
                try
                {
                    File.Delete(temporary);
                }
                catch
                {
                }
            }
        }
    }

    private static void EnsureRealDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        var info = new DirectoryInfo(directory);
        info.Refresh();
        if (!info.Exists
            || info.Attributes.HasFlag(FileAttributes.ReparsePoint)
            || info.LinkTarget is not null)
        {
            throw new IOException("The spill cache directory cannot be a link or reparse point.");
        }
    }

    private static void RemoveExistingLeaf(string path)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return;
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }

        if (attributes.HasFlag(FileAttributes.Directory))
        {
            throw new IOException("Refusing to replace a directory with a spill file.");
        }

        File.Delete(path);
    }
}
