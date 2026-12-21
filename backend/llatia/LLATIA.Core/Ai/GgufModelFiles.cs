using System.Text.RegularExpressions;

namespace LLATIA.Core.Ai;

public sealed record GgufModelFiles(string Path, IReadOnlyList<string> Shards, long TotalBytes, string? ProjectorPath)
{
    public static GgufModelFiles Inspect(params string[] selected)
    {
        if (selected.Length == 0 || selected.Length > 1024) throw new ArgumentException("请选择 GGUF 主模型文件。");
        var paths = selected.Select(System.IO.Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var projectors = paths.Where(IsProjector).ToArray();
        var models = paths.Where(path => !IsProjector(path)).ToArray();
        if (models.Length == 0) throw new ArgumentException("mmproj 是视觉投影文件，不是主模型。请选择模型的 00001-of-xxxxx.gguf 或单文件 GGUF。");
        var families = models.Select(Resolve).ToArray();
        var first = families[0];
        if (families.Any(set => !string.Equals(set[0], first[0], StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("一次只能选择一个模型的分片，请勿混选不同模型或不同量化版本。");
        var missing = first.Where(path => !File.Exists(path)).ToArray();
        if (missing.Length > 0) throw new FileNotFoundException("模型分片不完整，缺少：" + string.Join("、", missing.Select(System.IO.Path.GetFileName)));
        Span<byte> magic = stackalloc byte[4];
        foreach (var path in first.Concat(projectors))
        {
            if (!string.Equals(System.IO.Path.GetExtension(path), ".gguf", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("请选择 GGUF 文件。");
            using var stream = File.OpenRead(path);
            if (stream.Read(magic) != 4 || !magic.SequenceEqual("GGUF"u8)) throw new InvalidDataException("文件不是有效的 GGUF：" + System.IO.Path.GetFileName(path));
        }
        return new(first[0], first, first.Sum(path => new FileInfo(path).Length), projectors.FirstOrDefault() ?? FindSiblingProjector(first[0]));
    }

    public static string? FindSiblingProjector(string modelPath)
    {
        var directory = System.IO.Path.GetDirectoryName(modelPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return null;
        return Directory.EnumerateFiles(directory, "mmproj*.gguf")
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    public static bool IsProjectorFile(string path) => IsProjector(path);

    private static bool IsProjector(string path) => System.IO.Path.GetFileName(path).StartsWith("mmproj", StringComparison.OrdinalIgnoreCase);

    private static string[] Resolve(string path)
    {
        var match = Regex.Match(System.IO.Path.GetFileName(path), @"^(.*)-(\d{5})-of-(\d{5})\.gguf$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (!match.Success) return [path];
        var part = int.Parse(match.Groups[2].Value); var count = int.Parse(match.Groups[3].Value);
        if (part < 1 || count < 1 || part > count || count > 1024) throw new ArgumentException("GGUF 分片编号无效。");
        return Enumerable.Range(1, count).Select(index => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, $"{match.Groups[1].Value}-{index:D5}-of-{count:D5}.gguf")).ToArray();
    }
}
