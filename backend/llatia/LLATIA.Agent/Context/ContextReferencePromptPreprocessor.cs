
using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Sandbox;
using LLATIA.Agent.Security;
using LLATIA.Agent.Tools;

namespace LLATIA.Agent.Context;

public enum ContextReferenceKind
{
    File,
    Folder,
    Git,
    Diff,
    Staged,
    Url,
}

public sealed record ContextReference(
    string Raw,
    ContextReferenceKind Kind,
    string Target,
    int Start,
    int End,
    int? LineStart = null,
    int? LineEnd = null);

public sealed record ContextReferenceResult(
    string Message,
    string OriginalMessage,
    IReadOnlyList<ContextReference> References,
    IReadOnlyList<string> Warnings,
    long InjectedTokens,
    bool Expanded,
    bool Blocked);

public sealed record ContextReferenceUrlFetchResult(
    string Content,
    string? Error = null)
{
    public bool Success => string.IsNullOrWhiteSpace(Error)
        && !string.IsNullOrWhiteSpace(Content);

    public static ContextReferenceUrlFetchResult Failure(string error) =>
        new(string.Empty, error);
}

public interface IContextReferenceUrlFetcher
{
    ValueTask<ContextReferenceUrlFetchResult> FetchAsync(
        string url,
        int characterLimit,
        CancellationToken cancellationToken = default);
}

public sealed class ContextReferenceBudgetException : InvalidOperationException
{
    public ContextReferenceBudgetException(ContextReferenceResult result)
        : base(string.Join(
            Environment.NewLine,
            result.Warnings.Count == 0
                ? ["Context injection refused."]
                : result.Warnings))
    {
        Result = result;
    }

    public ContextReferenceResult Result { get; }
}

public sealed class ContextReferencePromptPreprocessor : IUserPromptPreprocessor
{
    public const int FolderEntryLimit = 200;
    public const int MaximumReferences = 32;
    public const int MaximumConcurrentExpansions = 8;
    public const int MaximumCapturedCharacters = 8 * 1024 * 1024;
    public const int MaximumWarningCharacters = 2_000;
    public const int UrlExtractCharacters = 15_000;

    private const string TrailingPunctuation = ",.;!?";

    private static readonly Regex ReferencePattern = new(
        "(?<![\\w/])@(?:(?<simple>diff|staged)\\b|(?<kind>file|folder|git|url):" +
        "(?<value>(?:`[^`\\r\\n]+`|\"[^\"\\r\\n]+\"|'[^'\\r\\n]+')" +
        "(?::\\d+(?:-\\d+)?)?|\\S+))",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex QuotedFilePattern = new(
        "^(?<quote>`|\"|')(?<path>.+?)\\k<quote>(?::(?<start>\\d+)(?:-(?<end>\\d+))?)?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex FileRangePattern = new(
        "^(?<path>.+):(?<start>\\d+)(?:-(?<end>\\d+))?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex RepeatedWhitespace = new(
        "\\s{2,}",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex SpaceBeforePunctuation = new(
        "\\s+([,.;:!?])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    private static readonly HashSet<string> TextExtensions = new(
        [
            ".c", ".cc", ".cpp", ".cs", ".css", ".csv", ".go", ".h", ".hpp",
            ".html", ".java", ".js", ".json", ".jsx", ".kt", ".md", ".mdc",
            ".php", ".ps1", ".py", ".rb", ".rs", ".sh", ".sql", ".svg",
            ".toml", ".ts", ".tsx", ".txt", ".xml", ".yaml", ".yml",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyDictionary<string, string> FenceLanguages =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".cs"] = "csharp",
            [".py"] = "python",
            [".js"] = "javascript",
            [".ts"] = "typescript",
            [".tsx"] = "tsx",
            [".jsx"] = "jsx",
            [".json"] = "json",
            [".md"] = "markdown",
            [".sh"] = "bash",
            [".ps1"] = "powershell",
            [".yml"] = "yaml",
            [".yaml"] = "yaml",
            [".toml"] = "toml",
        };

    private static readonly IReadOnlyDictionary<string, string> MimeTypes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".bmp"] = "image/bmp",
            [".gif"] = "image/gif",
            [".jpeg"] = "image/jpeg",
            [".jpg"] = "image/jpeg",
            [".pdf"] = "application/pdf",
            [".png"] = "image/png",
            [".webp"] = "image/webp",
            [".wav"] = "audio/wav",
            [".mp3"] = "audio/mpeg",
            [".mp4"] = "video/mp4",
            [".zip"] = "application/zip",
        };

    private readonly FileSafetyPolicy _fileSafety;
    private readonly string _workingDirectory;
    private readonly string _allowedRoot;
    private readonly Func<int> _contextLengthProvider;
    private readonly IContextReferenceUrlFetcher? _urlFetcher;
    private readonly IExecutionBroker? _executionBroker;

    public ContextReferencePromptPreprocessor(
        FileSafetyPolicy fileSafety,
        string workingDirectory,
        Func<int> contextLengthProvider,
        IContextReferenceUrlFetcher? urlFetcher = null,
        string? allowedRoot = null,
        IExecutionBroker? executionBroker = null)
    {
        _fileSafety = fileSafety ?? throw new ArgumentNullException(nameof(fileSafety));
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        _contextLengthProvider = contextLengthProvider
            ?? throw new ArgumentNullException(nameof(contextLengthProvider));
        _workingDirectory = _fileSafety.ResolvePath(workingDirectory, workingDirectory);
        _allowedRoot = _fileSafety.ResolvePath(
            string.IsNullOrWhiteSpace(allowedRoot) ? _workingDirectory : allowedRoot,
            _workingDirectory);
        _urlFetcher = urlFetcher;
        _executionBroker = executionBroker;
    }

    public static IReadOnlyList<ContextReference> Parse(string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return [];
        }

        var references = new List<ContextReference>();
        foreach (Match match in ReferencePattern.Matches(message))
        {
            if (match.Groups["simple"].Success)
            {
                var simpleKind = string.Equals(
                    match.Groups["simple"].Value,
                    "diff",
                    StringComparison.Ordinal)
                        ? ContextReferenceKind.Diff
                        : ContextReferenceKind.Staged;
                references.Add(new ContextReference(
                    match.Value,
                    simpleKind,
                    string.Empty,
                    match.Index,
                    match.Index + match.Length));
                continue;
            }

            var kindValue = match.Groups["kind"].Value;
            var value = StripTrailingPunctuation(match.Groups["value"].Value);
            var target = StripWrappers(value);
            int? lineStart = null;
            int? lineEnd = null;
            var kind = kindValue switch
            {
                "file" => ContextReferenceKind.File,
                "folder" => ContextReferenceKind.Folder,
                "git" => ContextReferenceKind.Git,
                "url" => ContextReferenceKind.Url,
                _ => throw new InvalidOperationException("Unsupported context reference kind."),
            };
            if (kind == ContextReferenceKind.File)
            {
                (target, lineStart, lineEnd) = ParseFileValue(value);
            }

            references.Add(new ContextReference(
                match.Value,
                kind,
                target,
                match.Index,
                match.Index + match.Length,
                lineStart,
                lineEnd));
        }

        return references;
    }

    public async ValueTask<string> ProcessAsync(
        string prompt,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var result = await ExpandAsync(prompt, cancellationToken).ConfigureAwait(false);
        if (result.Blocked)
        {
            throw new ContextReferenceBudgetException(result);
        }

        return result.Message;
    }

    public async ValueTask<ContextReferenceResult> ExpandAsync(
        string message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var references = Parse(message);
        if (references.Count == 0)
        {
            return new ContextReferenceResult(
                message,
                message,
                references,
                [],
                0,
                Expanded: false,
                Blocked: false);
        }
        if (references.Count > MaximumReferences)
        {
            var warning =
                $"@ context injection refused: {references.Count.ToString(CultureInfo.InvariantCulture)} " +
                $"references exceeds the per-prompt limit ({MaximumReferences.ToString(CultureInfo.InvariantCulture)}).";
            return new ContextReferenceResult(
                message,
                message,
                references,
                [warning],
                0,
                Expanded: false,
                Blocked: true);
        }

        var contextLength = Math.Max(1, _contextLengthProvider());
        var hardLimit = Math.Max(1, contextLength / 2);
        var softLimit = Math.Max(1, contextLength / 4);
        using var expansionGate = new SemaphoreSlim(MaximumConcurrentExpansions);
        var tasks = references
            .Select(reference => ExpandReferenceBoundedAsync(
                reference,
                hardLimit,
                expansionGate,
                cancellationToken))
            .ToArray();
        var expansions = await Task.WhenAll(tasks).ConfigureAwait(false);

        var warnings = expansions
            .Where(expansion => !string.IsNullOrWhiteSpace(expansion.Warning))
            .Select(expansion => expansion.Warning!)
            .ToList();
        var blocks = expansions
            .Where(expansion => !string.IsNullOrWhiteSpace(expansion.Block))
            .Select(expansion => expansion.Block!)
            .ToArray();
        var displayDirectives = references
            .Select((reference, index) => (Reference: reference, Expansion: expansions[index]))
            .Where(item => !string.IsNullOrWhiteSpace(item.Expansion.Block))
            .Select(item => DisplayDirective(item.Reference))
            .ToArray();
        var failedReferences = references
            .Where((_, index) => string.IsNullOrWhiteSpace(expansions[index].Block))
            .ToArray();
        var displayOriginal = failedReferences.Length == 0
            ? message
            : RemoveReferenceTokens(message, failedReferences);
        var injectedTokens = expansions.Aggregate(
            0L,
            (total, expansion) => checked(total + expansion.EstimatedTokens));

        if (injectedTokens > hardLimit)
        {
            warnings.Add(
                $"@ context injection refused: {injectedTokens.ToString(CultureInfo.InvariantCulture)} " +
                $"tokens exceeds the 50% hard limit ({hardLimit.ToString(CultureInfo.InvariantCulture)})." );
            return new ContextReferenceResult(
                message,
                message,
                references,
                warnings,
                injectedTokens,
                Expanded: false,
                Blocked: true);
        }

        if (injectedTokens > softLimit)
        {
            warnings.Add(
                $"@ context injection warning: {injectedTokens.ToString(CultureInfo.InvariantCulture)} " +
                $"tokens exceeds the 25% soft limit ({softLimit.ToString(CultureInfo.InvariantCulture)})." );
        }

        var final = new StringBuilder(message);
        if (warnings.Count > 0 || blocks.Length > 0)
        {
            final.AppendLine().AppendLine()
                .AppendLine(ContextReferenceDisplayFormatter.MetadataHeader)
                .Append(ContextReferenceDisplayFormatter.CreateMetadata(
                    displayOriginal,
                    displayDirectives));
        }
        if (warnings.Count > 0)
        {
            final.AppendLine().AppendLine()
                .AppendLine(ContextReferenceDisplayFormatter.WarningsHeader);
            foreach (var warning in warnings)
            {
                final.Append("- ").AppendLine(warning);
            }
        }
        if (blocks.Length > 0)
        {
            final.AppendLine().AppendLine()
                .AppendLine(ContextReferenceDisplayFormatter.AttachedHeader)
                .AppendLine()
                .AppendJoin("\n\n", blocks);
        }

        return new ContextReferenceResult(
            final.ToString().Trim(),
            message,
            references,
            warnings,
            injectedTokens,
            Expanded: blocks.Length > 0 || warnings.Count > 0,
            Blocked: false);
    }

    private async Task<ReferenceExpansion> ExpandReferenceAsync(
        ContextReference reference,
        int hardLimitTokens,
        CancellationToken cancellationToken)
    {
        try
        {
            return reference.Kind switch
            {
                ContextReferenceKind.File => await ExpandFileAsync(
                    reference,
                    hardLimitTokens,
                    cancellationToken).ConfigureAwait(false),
                ContextReferenceKind.Folder => await ExpandFolderAsync(
                    reference,
                    hardLimitTokens,
                    cancellationToken).ConfigureAwait(false),
                ContextReferenceKind.Diff => await ExpandGitAsync(
                    reference,
                    [
                        "--no-pager",
                        "-c",
                        "core.fsmonitor=false",
                        "diff",
                        "--no-ext-diff",
                        "--no-textconv",
                    ],
                    "git diff",
                    hardLimitTokens,
                    cancellationToken).ConfigureAwait(false),
                ContextReferenceKind.Staged => await ExpandGitAsync(
                    reference,
                    [
                        "--no-pager",
                        "-c",
                        "core.fsmonitor=false",
                        "diff",
                        "--staged",
                        "--no-ext-diff",
                        "--no-textconv",
                    ],
                    "git diff --staged",
                    hardLimitTokens,
                    cancellationToken).ConfigureAwait(false),
                ContextReferenceKind.Git => await ExpandGitLogAsync(
                    reference,
                    hardLimitTokens,
                    cancellationToken).ConfigureAwait(false),
                ContextReferenceKind.Url => await ExpandUrlAsync(
                    reference,
                    cancellationToken).ConfigureAwait(false),
                _ => Warning(reference, "unsupported reference type"),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Warning(reference, exception.Message);
        }
    }

    private async Task<ReferenceExpansion> ExpandReferenceBoundedAsync(
        ContextReference reference,
        int hardLimitTokens,
        SemaphoreSlim expansionGate,
        CancellationToken cancellationToken)
    {
        await expansionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExpandReferenceAsync(reference, hardLimitTokens, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            expansionGate.Release();
        }
    }

    private async Task<ReferenceExpansion> ExpandFileAsync(
        ContextReference reference,
        int hardLimitTokens,
        CancellationToken cancellationToken)
    {
        if (reference.LineStart is <= 0)
        {
            return Warning(reference, "line ranges are 1-based and must start at line 1 or later");
        }
        if (reference.LineStart == int.MaxValue || reference.LineEnd == int.MaxValue)
        {
            return Warning(reference, "line range exceeds the supported maximum");
        }
        if (reference.LineStart is { } lineStart
            && reference.LineEnd is { } lineEnd
            && lineEnd < lineStart)
        {
            return Warning(reference, "line range end must be greater than or equal to its start");
        }

        var path = ResolveAllowedPath(reference.Target);
        EnsureReadable(reference.Target, path);
        if (!File.Exists(path))
        {
            return Directory.Exists(path)
                ? Warning(reference, "path is not a file")
                : Warning(reference, "file not found");
        }

        if (await IsBinaryFileAsync(path, cancellationToken).ConfigureAwait(false))
        {
            var binaryBlock = BinaryReferenceBlock(reference, path);
            return Block(binaryBlock);
        }

        var maximumCharacters = CaptureLimitCharacters(hardLimitTokens);
        var read = await ReadTextAsync(
            path,
            reference.LineStart,
            reference.LineEnd,
            maximumCharacters,
            cancellationToken).ConfigureAwait(false);
        if (read.Truncated)
        {
            return new ReferenceExpansion(
                null,
                $"📄 {reference.Raw} exceeds the bounded context-reference read limit.",
                (long)hardLimitTokens + 1);
        }

        var language = FenceLanguages.GetValueOrDefault(Path.GetExtension(path), string.Empty);
        var block =
            $"📄 {reference.Raw} ({EstimateTokens(read.Content).ToString(CultureInfo.InvariantCulture)} tokens)\n" +
            $"```{language}\n{read.Content}\n```";
        return Block(block);
    }

    private async Task<ReferenceExpansion> ExpandFolderAsync(
        ContextReference reference,
        int hardLimitTokens,
        CancellationToken cancellationToken)
    {
        var path = ResolveAllowedPath(reference.Target);
        EnsureReadable(reference.Target, path);
        if (!Directory.Exists(path))
        {
            return File.Exists(path)
                ? Warning(reference, "path is not a folder")
                : Warning(reference, "folder not found");
        }

        var listing = await BuildFolderListingAsync(path, cancellationToken).ConfigureAwait(false);
        var block =
            $"📁 {reference.Raw} ({EstimateTokens(listing).ToString(CultureInfo.InvariantCulture)} tokens)\n" +
            listing;
        var estimated = EstimateTokens(block);
        return estimated > hardLimitTokens
            ? new ReferenceExpansion(null, block, estimated)
            : Block(block);
    }

    private async Task<ReferenceExpansion> ExpandGitLogAsync(
        ContextReference reference,
        int hardLimitTokens,
        CancellationToken cancellationToken)
    {
        if (!int.TryParse(
                reference.Target,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var requested))
        {
            return Warning(reference, "commit count must be an integer from 1 to 10");
        }

        var count = Math.Clamp(requested, 1, 10);
        return await ExpandGitAsync(
            reference,
            [
                "--no-pager",
                "-c",
                "core.fsmonitor=false",
                "log",
                $"-{count.ToString(CultureInfo.InvariantCulture)}",
                "-p",
                "--no-ext-diff",
                "--no-textconv",
            ],
            $"git log -{count.ToString(CultureInfo.InvariantCulture)} -p",
            hardLimitTokens,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<ReferenceExpansion> ExpandGitAsync(
        ContextReference reference,
        IReadOnlyList<string> arguments,
        string label,
        int hardLimitTokens,
        CancellationToken cancellationToken)
    {
        var result = await RunProcessAsync(
            "git",
            arguments,
            _workingDirectory,
            TimeSpan.FromSeconds(30),
            CaptureLimitCharacters(hardLimitTokens),
            cancellationToken).ConfigureAwait(false);
        if (result.TimedOut)
        {
            return Warning(reference, "git command timed out (30s)");
        }
        if (result.StartError is not null)
        {
            return Warning(reference, result.StartError);
        }
        if (result.ExitCode != 0)
        {
            return Warning(
                reference,
                string.IsNullOrWhiteSpace(result.StandardError)
                    ? "git command failed"
                    : result.StandardError.Trim());
        }
        if (result.StandardOutputTruncated)
        {
            return new ReferenceExpansion(
                null,
                $"🧾 {label} exceeded the bounded context-reference output limit.",
                (long)hardLimitTokens + 1);
        }

        var content = result.StandardOutput.Trim();
        if (content.Length == 0)
        {
            content = "(no output)";
        }
        var block =
            $"🧾 {label} ({EstimateTokens(content).ToString(CultureInfo.InvariantCulture)} tokens)\n" +
            $"```diff\n{content}\n```";
        return Block(block);
    }

    private async Task<ReferenceExpansion> ExpandUrlAsync(
        ContextReference reference,
        CancellationToken cancellationToken)
    {
        if (_urlFetcher is null)
        {
            return Warning(reference, "web extraction is unavailable");
        }

        var fetched = await _urlFetcher.FetchAsync(
            reference.Target,
            UrlExtractCharacters,
            cancellationToken).ConfigureAwait(false);
        if (!fetched.Success)
        {
            return Warning(
                reference,
                string.IsNullOrWhiteSpace(fetched.Error)
                    ? "no content extracted"
                    : fetched.Error!);
        }

        var trustedBoundary = ToolOutputTrustPipeline.Apply(
            "web_extract",
            new ToolResult(fetched.Content.Trim()),
            forceWrap: true).Content;
        var block =
            $"🌐 {reference.Raw} ({EstimateTokens(trustedBoundary).ToString(CultureInfo.InvariantCulture)} tokens)\n" +
            trustedBoundary;
        return Block(block);
    }

    private string ResolveAllowedPath(string target)
    {
        var resolved = _fileSafety.ResolvePath(target, _workingDirectory);
        if (!IsWithin(resolved, _allowedRoot))
        {
            throw new InvalidOperationException("path is outside the allowed workspace");
        }

        return resolved;
    }

    private void EnsureReadable(string originalPath, string resolvedPath)
    {
        string? error;
        try
        {
            error = _fileSafety.GetReadBlockError(originalPath, resolvedPath);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                "path could not be verified against the credential deny-list and cannot be attached");
        }

        if (error is not null)
        {
            throw new InvalidOperationException(
                "path is a sensitive credential or internal agent path and cannot be attached");
        }
    }

    private async Task<string> BuildFolderListingAsync(
        string folder,
        CancellationToken cancellationToken)
    {
        var entries = await TryListWithRipgrepAsync(folder, cancellationToken).ConfigureAwait(false)
            ?? ListVisibleEntries(folder);
        var relativeFolder = NormalizeRelative(Path.GetRelativePath(_workingDirectory, folder));
        var lines = new List<string>
        {
            (relativeFolder == "." ? "." : relativeFolder.TrimEnd('/')) + "/",
        };
        foreach (var entry in entries.Take(FolderEntryLimit))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = NormalizeRelative(Path.GetRelativePath(_workingDirectory, entry));
            var folderDepth = Path.GetRelativePath(folder, entry)
                .Split(
                    [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                    StringSplitOptions.RemoveEmptyEntries)
                .Length;
            var indent = new string(' ', Math.Max(0, folderDepth - 1) * 2);
            if (Directory.Exists(entry))
            {
                lines.Add($"{indent}- {Path.GetFileName(entry)}/");
                continue;
            }

            EnsureReadable(relative, entry);
            lines.Add($"{indent}- {Path.GetFileName(entry)} ({FileMetadata(entry)})");
        }
        if (entries.Count >= FolderEntryLimit)
        {
            lines.Add("- ...");
        }

        return string.Join('\n', lines);
    }

    private async Task<IReadOnlyList<string>?> TryListWithRipgrepAsync(
        string folder,
        CancellationToken cancellationToken)
    {
        var relativeFolder = Path.GetRelativePath(_workingDirectory, folder);
        var result = await RunProcessAsync(
            "rg",
            ["--no-config", "--files", relativeFolder],
            _workingDirectory,
            TimeSpan.FromSeconds(10),
            MaximumCapturedCharacters,
            cancellationToken).ConfigureAwait(false);
        if (result.StartError is not null || result.TimedOut || result.ExitCode != 0)
        {
            return null;
        }

        var output = new HashSet<string>(PathComparer);
        var directories = new HashSet<string>(PathComparer);
        foreach (var raw in result.StandardOutput.Split(
                     ['\r', '\n'],
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var full = _fileSafety.ResolvePath(raw, _workingDirectory);
            if (!File.Exists(full) || !IsWithin(full, folder) || !IsWithin(full, _allowedRoot))
            {
                continue;
            }
            if (_fileSafety.GetReadBlockError(raw, full) is not null)
            {
                continue;
            }
            output.Add(full);
            var parent = Directory.GetParent(full);
            while (parent is not null && !PathsEqual(parent.FullName, folder))
            {
                if (!IsWithin(parent.FullName, folder))
                {
                    break;
                }
                directories.Add(parent.FullName);
                parent = parent.Parent;
            }
        }

        return directories
            .Concat(output)
            .OrderBy(path => File.Exists(path))
            .ThenBy(path => path, PathSortComparer)
            .Take(FolderEntryLimit)
            .ToArray();
    }

    private IReadOnlyList<string> ListVisibleEntries(string folder)
    {
        var output = new List<string>();
        var pending = new Stack<string>();
        pending.Push(folder);
        while (pending.Count > 0 && output.Count < FolderEntryLimit)
        {
            var current = pending.Pop();
            IEnumerable<FileSystemInfo> children;
            try
            {
                children = new DirectoryInfo(current)
                    .EnumerateFileSystemInfos()
                    .Where(item => !item.Name.StartsWith(".", StringComparison.Ordinal)
                        && !string.Equals(item.Name, "__pycache__", StringComparison.Ordinal)
                        && !item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    .OrderBy(item => item.Name, StringComparer.Ordinal)
                    .ToArray();
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            var directories = new List<string>();
            foreach (var child in children)
            {
                if (output.Count >= FolderEntryLimit)
                {
                    break;
                }
                var resolved = _fileSafety.ResolvePath(child.FullName, _workingDirectory);
                if (!IsWithin(resolved, folder) || !IsWithin(resolved, _allowedRoot))
                {
                    continue;
                }
                if (!Directory.Exists(resolved)
                    && _fileSafety.GetReadBlockError(child.FullName, resolved) is not null)
                {
                    continue;
                }
                output.Add(resolved);
                if (Directory.Exists(resolved))
                {
                    directories.Add(resolved);
                }
            }

            for (var index = directories.Count - 1; index >= 0; index--)
            {
                pending.Push(directories[index]);
            }
        }

        return output;
    }

    private static async Task<TextReadResult> ReadTextAsync(
        string path,
        int? lineStart,
        int? lineEnd,
        int maximumCharacters,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            16 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(
            stream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
            detectEncodingFromByteOrderMarks: true);
        var output = new StringBuilder(Math.Min(maximumCharacters, 64 * 1024));

        if (lineStart is not null)
        {
            var start = lineStart.Value;
            var end = lineEnd ?? start;
            var lineNumber = 0;
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                lineNumber++;
                if (lineNumber < start)
                {
                    continue;
                }
                if (lineNumber > end)
                {
                    break;
                }
                if (output.Length > 0)
                {
                    output.Append('\n');
                }
                if (output.Length + line.Length > maximumCharacters)
                {
                    return new TextReadResult(output.ToString(), Truncated: true);
                }
                output.Append(line);
            }

            return new TextReadResult(output.ToString(), Truncated: false);
        }

        var buffer = ArrayPool<char>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    return new TextReadResult(output.ToString(), Truncated: false);
                }
                var available = maximumCharacters - output.Length;
                if (read > available)
                {
                    if (available > 0)
                    {
                        output.Append(buffer, 0, available);
                    }
                    return new TextReadResult(output.ToString(), Truncated: true);
                }
                output.Append(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    private static async Task<bool> IsBinaryFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        if (BinaryFileExtensions.HasBinaryExtension(path)
            || (!TextExtensions.Contains(Path.GetExtension(path))
                && MimeTypes.ContainsKey(Path.GetExtension(path))))
        {
            return true;
        }

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, 4096), cancellationToken)
                .ConfigureAwait(false);
            return buffer.AsSpan(0, read).Contains((byte)0);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static string FileMetadata(string path)
    {
        var info = new FileInfo(path);
        if (info.Length > 1024 * 1024)
        {
            return HumanBytes(info.Length);
        }
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var lines = 1L;
            var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
            try
            {
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (buffer.AsSpan(0, read).Contains((byte)0))
                    {
                        return HumanBytes(info.Length);
                    }
                    lines += buffer.AsSpan(0, read).Count((byte)'\n');
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
            return $"{lines.ToString(CultureInfo.InvariantCulture)} lines";
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return HumanBytes(info.Length);
        }
    }

    private static string BinaryReferenceBlock(ContextReference reference, string path)
    {
        var mime = MimeTypes.GetValueOrDefault(
            Path.GetExtension(path),
            "application/octet-stream");
        var size = HumanBytes(new FileInfo(path).Length);
        return
            $"📎 {reference.Raw} ({mime}, {size}) — binary file, not inlined as text. " +
            $"It is available on disk at `{path}`. Use your tools to work with it " +
            "(read or convert it, extract its text, or view/render it as needed); " +
            "do not tell the user the file type is unsupported.";
    }

    private async Task<ProcessResult> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        TimeSpan timeout,
        int maximumCharacters,
        CancellationToken cancellationToken)
    {
        var executable = ResolveExecutableFromPath(fileName, workingDirectory);
        if (executable is null)
        {
            return ProcessResult.StartFailure($"{fileName} is unavailable");
        }
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
        if (string.Equals(fileName, "git", StringComparison.Ordinal))
        {
            startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
            startInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        }

        var broker = _executionBroker ?? new DefaultExecutionBroker();
        var ownsBroker = _executionBroker is null;
        SandboxLease? lease = null;
        BrokeredProcess? process = null;
        try
        {
            lease = broker.AcquireLease(
                _allowedRoot,
                DefaultExecutionBroker.ReadOnlyProfileId,
                timeout + TimeSpan.FromSeconds(5));
            process = await broker.StartProcessAsync(
                startInfo,
                lease,
                new ExecutionProcessOptions
                {
                    Timeout = timeout,
                    MaxOutputBytes = checked(
                        (long)maximumCharacters * 4L
                        + (long)MaximumWarningCharacters * 4L),
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            if (ownsBroker)
            {
                await broker.DisposeAsync().ConfigureAwait(false);
            }
            throw;
        }
        catch (Exception exception) when (
            exception is Win32Exception
                or InvalidOperationException
                or IOException
                or UnauthorizedAccessException)
        {
            if (lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            if (ownsBroker)
            {
                await broker.DisposeAsync().ConfigureAwait(false);
            }
            return ProcessResult.StartFailure($"{fileName} is unavailable");
        }
        catch
        {
            if (lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            if (ownsBroker)
            {
                await broker.DisposeAsync().ConfigureAwait(false);
            }
            throw;
        }

        process.StandardInput.Close();
        var stdoutTask = ReadBoundedAsync(
            process.StandardOutput,
            maximumCharacters,
            process,
            cancellationToken);
        var stderrTask = ReadBoundedAsync(
            process.StandardError,
            MaximumWarningCharacters,
            process,
            cancellationToken);
        try
        {
            ExecutionReceipt receipt;
            try
            {
                receipt = await process.CompleteAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                process.Kill();
                try
                {
                    await process.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }
                await AwaitReadersAfterTerminationAsync(stdoutTask, stderrTask).ConfigureAwait(false);
                throw;
            }

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            if (receipt.Reason is ExecutionTerminationReason.TimedOut
                or ExecutionTerminationReason.LeaseExpired)
            {
                return ProcessResult.Timeout;
            }
            return new ProcessResult(
                receipt.ExitCode ?? -1,
                stdout.Content,
                stderr.Content,
                stdout.Truncated,
                TimedOut: false,
                StartError: null);
        }
        finally
        {
            await process.DisposeAsync().ConfigureAwait(false);
            await lease.DisposeAsync().ConfigureAwait(false);
            if (ownsBroker)
            {
                await broker.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static string? ResolveExecutableFromPath(
        string fileName,
        string workingDirectory)
    {
        var suffixes = OperatingSystem.IsWindows() ? new[] { ".exe" } : new[] { string.Empty };
        var workspace = Path.GetFullPath(workingDirectory);
        foreach (var rawDirectory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = Environment.ExpandEnvironmentVariables(rawDirectory.Trim().Trim('"'));
            if (!Path.IsPathFullyQualified(directory))
            {
                continue;
            }

            foreach (var suffix in suffixes)
            {
                try
                {
                    var candidate = Path.GetFullPath(Path.Combine(directory, fileName + suffix));
                    if (!File.Exists(candidate))
                    {
                        continue;
                    }
                    var resolved = new FileInfo(candidate)
                        .ResolveLinkTarget(returnFinalTarget: true)?.FullName
                        ?? candidate;
                    if (IsWithin(resolved, workspace))
                    {
                        continue;
                    }
                    return Path.GetFullPath(resolved);
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException
                        or ArgumentException or NotSupportedException)
                {
                }
            }
        }

        return null;
    }

    private static async Task<BoundedReadResult> ReadBoundedAsync(
        StreamReader reader,
        int maximumCharacters,
        BrokeredProcess process,
        CancellationToken cancellationToken)
    {
        var output = new StringBuilder(Math.Min(maximumCharacters, 64 * 1024));
        var truncated = false;
        var buffer = ArrayPool<char>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }
                _ = process.AccountOutput(checked((long)read * 4L));
                var available = maximumCharacters - output.Length;
                if (available > 0)
                {
                    output.Append(buffer, 0, Math.Min(read, available));
                }
                truncated |= read > available;
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }

        return new BoundedReadResult(output.ToString(), truncated);
    }

    private static async Task AwaitReadersAfterTerminationAsync(
        Task<BoundedReadResult> stdout,
        Task<BoundedReadResult> stderr)
    {
        try
        {
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static (string Target, int? Start, int? End) ParseFileValue(string value)
    {
        var quoted = QuotedFilePattern.Match(value);
        if (quoted.Success)
        {
            var start = ParseOptionalInteger(quoted.Groups["start"]);
            var end = ParseOptionalInteger(quoted.Groups["end"]) ?? start;
            return (quoted.Groups["path"].Value, start, end);
        }

        var range = FileRangePattern.Match(value);
        if (range.Success)
        {
            var start = ParseOptionalInteger(range.Groups["start"]);
            var end = ParseOptionalInteger(range.Groups["end"]) ?? start;
            return (range.Groups["path"].Value, start, end);
        }

        return (StripWrappers(value), null, null);
    }

    private static int? ParseOptionalInteger(Group group)
    {
        if (!group.Success)
        {
            return null;
        }

        return long.TryParse(
            group.Value,
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var value)
                ? (int)Math.Min(value, int.MaxValue)
                : int.MaxValue;
    }

    private static string StripTrailingPunctuation(string value)
    {
        var stripped = value.TrimEnd(TrailingPunctuation.ToCharArray());
        while (stripped.EndsWith(')') || stripped.EndsWith(']') || stripped.EndsWith('}'))
        {
            var closer = stripped[^1];
            var opener = closer switch { ')' => '(', ']' => '[', _ => '{' };
            if (stripped.Count(character => character == closer)
                <= stripped.Count(character => character == opener))
            {
                break;
            }
            stripped = stripped[..^1];
        }
        return stripped;
    }

    private static string StripWrappers(string value)
    {
        if (value.Length >= 2
            && value[0] == value[^1]
            && value[0] is '`' or '\"' or '\'')
        {
            return value[1..^1];
        }
        return value;
    }

    private static string RemoveReferenceTokens(
        string message,
        IReadOnlyList<ContextReference> references)
    {
        var output = new StringBuilder(message.Length);
        var cursor = 0;
        foreach (var reference in references)
        {
            output.Append(message, cursor, reference.Start - cursor);
            cursor = reference.End;
        }
        output.Append(message, cursor, message.Length - cursor);
        var collapsed = RepeatedWhitespace.Replace(output.ToString(), " ");
        return SpaceBeforePunctuation.Replace(collapsed, "$1").Trim();
    }

    private static ReferenceExpansion Block(string block) =>
        new(null, block, EstimateTokens(block));

    private static ReferenceExpansion Warning(ContextReference reference, string message)
    {
        message = message.Replace('\r', ' ').Replace('\n', ' ');
        var safe = LLATIA.Trust.SecretRedactor.Redact(
            $"{reference.Raw}: {message}").Trim();
        if (safe.Length > MaximumWarningCharacters)
        {
            safe = safe[..MaximumWarningCharacters];
        }
        return new ReferenceExpansion(safe, null, EstimateTokens(safe));
    }

    private static string DisplayDirective(ContextReference reference) =>
        reference.Kind switch
        {
            ContextReferenceKind.Diff => "@diff",
            ContextReferenceKind.Staged => "@staged",
            ContextReferenceKind.Git when int.TryParse(
                reference.Target,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var requested) =>
                $"@git:{Math.Clamp(requested, 1, 10).ToString(CultureInfo.InvariantCulture)}",
            _ => reference.Raw,
        };

    private static int EstimateTokens(string text) =>
        string.IsNullOrEmpty(text) ? 0 : checked((text.Length + 3) / 4);

    private static int CaptureLimitCharacters(int hardLimitTokens)
    {
        var budgetCharacters = Math.Min(
            (long)hardLimitTokens * 4 + 1,
            MaximumCapturedCharacters);
        return Math.Max(1, (int)budgetCharacters);
    }

    private static string HumanBytes(long bytes)
    {
        var size = (double)bytes;
        foreach (var unit in new[] { "B", "KB", "MB", "GB" })
        {
            if (size < 1024 || unit == "GB")
            {
                return unit == "B"
                    ? $"{(long)size} B"
                    : $"{size.ToString("0.0", CultureInfo.InvariantCulture)} {unit}";
            }
            size /= 1024;
        }
        return $"{size.ToString("0.0", CultureInfo.InvariantCulture)} GB";
    }

    private static string NormalizeRelative(string path) => path.Replace('\\', '/');

    private static bool IsWithin(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathFullyQualified(relative)
            && !string.Equals(relative, "..", StringComparison.Ordinal)
            && !relative.StartsWith(
                ".." + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal);
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);

    private static IEqualityComparer<string> PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static IComparer<string> PathSortComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed record ReferenceExpansion(
        string? Warning,
        string? Block,
        long EstimatedTokens);

    private sealed record TextReadResult(string Content, bool Truncated);

    private sealed record BoundedReadResult(string Content, bool Truncated);

    private sealed record ProcessResult(
        int ExitCode,
        string StandardOutput,
        string StandardError,
        bool StandardOutputTruncated,
        bool TimedOut,
        string? StartError)
    {
        public static ProcessResult Timeout { get; } =
            new(-1, string.Empty, string.Empty, false, true, null);

        public static ProcessResult StartFailure(string error) =>
            new(-1, string.Empty, string.Empty, false, false, error);
    }
}
