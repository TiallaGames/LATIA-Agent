
using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.Engine;
using LLATIA.Agent.SafetyTwin;
using LLATIA.Agent.Sandbox;
using YamlDotNet.Serialization;

namespace LLATIA.Agent.Tools;

public interface IFileMutationCheckpoint
{
    string? Warning => null;

    void Commit();

    void Fail(string message);
}

public interface IFileMutationCheckpointSink
{
    ValueTask<IFileMutationCheckpoint?> CaptureAsync(
        string sessionId,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default);
}

public sealed record FileToolOptions
{
    public int ReadResultCharacters { get; init; } = FileToolService.MaxResultCharacters;

    public int MaxReadLines { get; init; } = FileToolService.MaxReadLines;

    public int MaxLineLength { get; init; } = FileToolService.MaxLineLength;

    public bool IncludeReadLineNumbers { get; init; } = true;
}

public sealed partial class FileToolService
{
    public const int DefaultReadOffset = 1;
    public const int DefaultReadLimit = 500;
    public const int MaxReadLines = 2000;
    public const int MaxLineLength = 2000;
    public const int DefaultSearchOffset = 0;
    public const int DefaultSearchLimit = 50;
    public const int MaxResultCharacters = 100_000;
    public const int MaxSearchRenderedLineLength = 500;
    public const int MaxSearchLimit = MaxResultCharacters / MaxSearchRenderedLineLength;
    public const int MaxSearchContextLines = 20;
    public const int MaxSearchResultWindow = MaxSearchLimit * 100;
    public const int MaxSearchEntriesScanned = MaxSearchResultWindow;
    public const long MaxSearchFileBytes = 4L * 1024 * 1024;
    public const long MaxSearchBytesScanned = MaxSearchFileBytes * 16;
    private const int MaxMissingFileSuggestionEntries = 5_000;

    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding StrictUtf16LittleEndian = new(
        bigEndian: false,
        byteOrderMark: false,
        throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding StrictUtf16BigEndian = new(
        bigEndian: true,
        byteOrderMark: false,
        throwOnInvalidBytes: true);
    private static readonly TextEncodingProbe Utf16LittleEndian = new(
        StrictUtf16LittleEndian,
        "UTF-16 LE");
    private static readonly TextEncodingProbe Utf16BigEndian = new(
        StrictUtf16BigEndian,
        "UTF-16 BE");
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpegSignature = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] XzSignature = [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00];
    private static readonly byte[] SevenZipSignature = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];
    private static readonly byte[] MachO64Signature = [0xCF, 0xFA, 0xED, 0xFE];
    private static readonly byte[] MachOFatSignature = [0xCA, 0xFE, 0xBA, 0xBE];
    private static readonly TimeSpan SearchRegexTimeout = TimeSpan.FromSeconds(1);
    private static readonly SemaphoreSlim SearchConcurrencyGate = new(1, 1);
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly IApprovalPipeline _approvals;
    private readonly FileSafetyPolicy _safety;
    private readonly FileStateRegistry _state;
    private readonly FileToolOptions _options;
    private readonly IFileMutationCheckpointSink? _checkpoints;
    private readonly IExecutionBroker _executionBroker;
    private readonly IDocumentTextExtractor _documentExtractor;

    public FileToolService(
        IApprovalPipeline approvals,
        FileSafetyPolicy safety,
        FileStateRegistry? state = null,
        FileToolOptions? options = null,
        IFileMutationCheckpointSink? checkpoints = null,
        IExecutionBroker? executionBroker = null,
        IDocumentTextExtractor? documentExtractor = null)
    {
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _safety = safety ?? throw new ArgumentNullException(nameof(safety));
        _state = state ?? FileStateRegistry.Shared;
        _options = options ?? new FileToolOptions();
        _checkpoints = checkpoints;
        _executionBroker = executionBroker ?? new DefaultExecutionBroker();
        _documentExtractor = documentExtractor ?? new DocumentTextExtractionService();
        if (_options.ReadResultCharacters < 1_000
            || _options.MaxReadLines < 1
            || _options.MaxLineLength < 80)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "File output limits are outside their supported range.");
        }
    }

    public void Register(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new ToolEntry(
            "read_file",
            "file",
            ReadFileSchema(),
            HandleReadFileAsync,
            IsAsync: true,
            Emoji: "📖",
            MaxResultSizeCharacters: _options.ReadResultCharacters,
            Parallelism: ToolParallelismKind.PathScoped,
            ParallelScopeArgument: "path"));
        registry.Register(new ToolEntry(
            "write_file",
            "file",
            WriteFileSchema(),
            HandleWriteFileAsync,
            IsAsync: true,
            Emoji: "✍️",
            MaxResultSizeCharacters: _options.ReadResultCharacters,
            Preflight: PreflightWriteFileAsync,
            Parallelism: ToolParallelismKind.PathScoped,
            ParallelScopeArgument: "path"));
        registry.Register(new ToolEntry(
            "patch",
            "file",
            PatchSchema(),
            HandlePatchAsync,
            IsAsync: true,
            Emoji: "🔧",
            MaxResultSizeCharacters: _options.ReadResultCharacters,
            Preflight: PreflightPatchAsync,
            Parallelism: ToolParallelismKind.PathScoped,
            ParallelScopeArgument: "path"));
        registry.Register(new ToolEntry(
            "search_files",
            "file",
            SearchFilesSchema(),
            HandleSearchFilesAsync,
            IsAsync: true,
            Emoji: "🔎",
            MaxResultSizeCharacters: _options.ReadResultCharacters,
            Parallelism: ToolParallelismKind.Sequential));
    }

    private async ValueTask<ToolResult> HandleReadFileAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var path = GetString(call.Arguments, "path");
        if (string.IsNullOrWhiteSpace(path))
        {
            return Error("read_file: missing required field 'path'.");
        }

        var offset = Math.Max(DefaultReadOffset, GetInt(call.Arguments, "offset", DefaultReadOffset));
        var limit = Math.Clamp(
            GetInt(call.Arguments, "limit", DefaultReadLimit),
            1,
            _options.MaxReadLines);

        string resolved;
        try
        {
            resolved = _safety.ResolvePath(path, context.WorkingDirectory);
        }
        catch (Exception exception) when (IsExpectedFileException(exception))
        {
            return Error($"Invalid file path: {SafeExceptionMessage(exception)}");
        }

        var safetyError = _safety.GetReadBlockError(path, resolved);
        if (safetyError is not null)
        {
            return Error(safetyError);
        }

        SandboxLease? lease = null;
        ExecutionReceipt? readReceipt = null;
        try
        {
            lease = await AcquireFileLeaseAsync(call, context, write: false, cancellationToken).ConfigureAwait(false);
            resolved = AuthorizeFilePath(context, resolved, ExecutionPathAccess.Read, lease);

            string? unicodeResolutionNote = null;
            if (!File.Exists(resolved)
                && TryResolveUnicodeEquivalentPath(lease, resolved) is { } equivalent)
            {
                var equivalentBlock = _safety.GetReadBlockError(equivalent, equivalent);
                if (equivalentBlock is not null)
                {
                    return Error(equivalentBlock);
                }

                equivalent = AuthorizeFilePath(context, equivalent, ExecutionPathAccess.Read, lease);
                unicodeResolutionNote = $"'{path}' was not found byte-for-byte; read the single Unicode-equivalent file '{equivalent}' instead (NFC/NFD or a visually equivalent space/quote differed).";
                resolved = equivalent;
            }

            using var pathGuard = SafePathOperationGuard.OpenExistingFile(
                lease,
                resolved,
                FileAccess.Read);
            var fileSize = pathGuard.Length;
            DocumentExtractionResult? extractedDocument = null;
            if (_documentExtractor.Supports(resolved))
            {
                try
                {
                    extractedDocument = await _documentExtractor.ExtractAsync(
                        pathGuard.Stream,
                        resolved,
                        fileSize,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (DocumentNeedsOcrException exception)
                {
                    readReceipt = RecordFileReceipt(
                        lease,
                        "file.read.document",
                        resolved,
                        succeeded: true,
                        "PDF text layer is unavailable; returned local OCR recovery guidance.",
                        ExecutionCapability.WorkspaceRead);
                    return NeedsOcrResult(exception, fileSize, readReceipt);
                }
                catch (DocumentExtractionException)
                    when (string.Equals(
                        Path.GetExtension(resolved),
                        ".ipynb",
                        StringComparison.OrdinalIgnoreCase))
                {
                    pathGuard.Stream.Position = 0;
                }
                catch (DocumentExtractionException exception)
                {
                    readReceipt = RecordFileReceipt(
                        lease,
                        "file.read.document",
                        resolved,
                        succeeded: false,
                        exception.Message,
                        ExecutionCapability.WorkspaceRead);
                    return Error(
                        $"Cannot read '{path}' ({Path.GetExtension(resolved).ToLowerInvariant()}): "
                        + $"document extraction failed - {exception.Message}");
                }
            }

            var hasBinaryExtension = extractedDocument is null
                                     && BinaryFileExtensions.HasBinaryExtension(resolved);
            var binaryProbe = extractedDocument is null && !hasBinaryExtension
                ? await ProbeBinaryAsync(
                    pathGuard,
                    cancellationToken,
                    recognizeUtf16Text: true)
                : BinaryProbe.Text;
            if (hasBinaryExtension || binaryProbe.IsBinary)
            {
                readReceipt = RecordFileReceipt(
                    lease,
                    "file.read",
                    resolved,
                    succeeded: false,
                    "Binary content was rejected.",
                    ExecutionCapability.WorkspaceRead);
                var description = hasBinaryExtension
                    ? $"{Path.GetExtension(resolved).ToLowerInvariant()} file, {FormatFileSize(fileSize)}"
                    : $"{binaryProbe.Kind}, {FormatFileSize(fileSize)}";
                return Error($"Cannot display '{path}' as text: binary file ({description}).");
            }

            var rendered = new List<string>(limit);
            var totalLines = 0;
            var budgetUsed = 0;
            var truncatedByBudget = false;
            var nextOffset = offset;
            var endLine = (int)Math.Min(int.MaxValue, (long)offset + limit - 1L);

            TextReader reader;
            if (extractedDocument is null)
            {
                pathGuard.Stream.Position = 0;
                reader = new StreamReader(
                    pathGuard.Stream,
                    binaryProbe.TextEncoding?.Encoding ?? StrictUtf8,
                    detectEncodingFromByteOrderMarks: true,
                    bufferSize: 4096,
                    leaveOpen: true);
            }
            else
            {
                reader = new StringReader(extractedDocument.Text);
            }
            using (reader)
            {

                while (await reader.ReadLineAsync(cancellationToken) is { } line)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    totalLines++;
                    if (truncatedByBudget || totalLines < offset || totalLines > endLine)
                    {
                        continue;
                    }

                    var lineLimit = Math.Min(_options.MaxLineLength, _options.ReadResultCharacters - 64);
                    if (line.Length > lineLimit)
                    {
                        line = line[..lineLimit] + "... [truncated]";
                    }

                    var displayedLine = _options.IncludeReadLineNumbers ? $"{totalLines}|{line}" : line;
                    var added = displayedLine.Length + (rendered.Count == 0 ? 0 : 1);
                    if (budgetUsed + added > _options.ReadResultCharacters)
                    {
                        truncatedByBudget = true;
                        nextOffset = totalLines;
                        continue;
                    }

                    rendered.Add(displayedLine);
                    budgetUsed += added;
                    nextOffset = totalLines + 1;
                }
            }

            var truncated = truncatedByBudget || totalLines > endLine;
            _state.RecordRead(
                context.SessionId,
                resolved,
                partial: offset > 1 || truncated);
            readReceipt = RecordFileReceipt(
                lease,
                "file.read",
                resolved,
                succeeded: true,
                requiredCapability: ExecutionCapability.WorkspaceRead);

            var payload = new JsonObject
            {
                ["content"] = string.Join('\n', rendered),
                ["total_lines"] = totalLines,
                ["file_size"] = fileSize,
                ["truncated"] = truncated,
                ["execution_receipt"] = ReceiptPayload(readReceipt),
            };
            if (!_options.IncludeReadLineNumbers)
            {
                payload["start_line"] = offset;
                payload["line_numbers"] = false;
            }
            if (extractedDocument is not null)
            {
                payload["extracted_document"] = true;
                payload["document_format"] = extractedDocument.Format;
                payload["coverage_warning"] = extractedDocument.HasCoverageWarning;
                if (extractedDocument.TextlessPages is { Count: > 0 } textlessPages)
                {
                    AddPageRangeMetadata(payload, "textless", textlessPages);
                }
            }
            if (truncatedByBudget)
            {
                payload["truncated_by"] = "bytes";
                payload["next_offset"] = nextOffset;
                payload["hint"] = $"Output truncated at the {_options.ReadResultCharacters:N0}-character read budget. Use offset={nextOffset} to continue.";
            }
            else if (totalLines > endLine)
            {
                payload["next_offset"] = endLine + 1;
                payload["hint"] = $"Use offset={endLine + 1} to continue reading (showing {offset}-{Math.Min(endLine, totalLines)} of {totalLines} lines).";
            }

            if (extractedDocument is null && fileSize == 0)
            {
                AppendHint(payload, "File is empty (0 bytes).");
            }
            else if (rendered.Count == 0 && totalLines > 0 && offset > totalLines)
            {
                AppendHint(
                    payload,
                    $"Offset {offset} is beyond the end of the file ({totalLines} lines total). Retry with offset <= {totalLines}.");
            }
            if (binaryProbe.TextEncoding is { } sourceEncoding)
            {
                payload["source_encoding"] = sourceEncoding.Name;
                AppendHint(
                    payload,
                    $"Decoded {sourceEncoding.Name} text for display; read_file did not modify the file. "
                    + "Patch keeps its strict UTF-8 contract, and replacing this file with write_file would encode UTF-8.");
            }
            AppendWarning(payload, unicodeResolutionNote);

            if (await DiscoverInstructionsAsync(resolved, context, lease, cancellationToken).ConfigureAwait(false) is { } instructions)
                payload["directory_instructions"] = instructions;

            return Success(payload);
        }
        catch (FileNotFoundException)
        {
            if (lease is not null && readReceipt is null)
            {
                readReceipt = RecordFileReceipt(
                    lease,
                    "file.read",
                    resolved,
                    succeeded: false,
                    "The requested file was not found.",
                    ExecutionCapability.WorkspaceRead);
            }
            return lease is null
                ? Error($"File not found: {path}")
                : MissingFile(lease, path, resolved);
        }
        catch (OperationCanceledException)
        {
            if (lease is not null && readReceipt is null)
            {
                _ = RecordFileReceipt(
                    lease,
                    "file.read",
                    resolved,
                    succeeded: false,
                    "File read was cancelled.",
                    ExecutionCapability.WorkspaceRead,
                    ExecutionTerminationReason.Cancelled);
            }
            throw;
        }
        catch (DecoderFallbackException)
        {
            if (lease is not null && readReceipt is null)
            {
                _ = RecordFileReceipt(
                    lease,
                    "file.read",
                    resolved,
                    succeeded: false,
                    "Text decoding failed.",
                    ExecutionCapability.WorkspaceRead);
            }
            return Error($"Cannot read binary or non-UTF-8 file '{path}'.");
        }
        catch (Exception exception) when (IsExpectedFileException(exception))
        {
            if (lease is not null && readReceipt is null)
            {
                _ = RecordFileReceipt(
                    lease,
                    "file.read",
                    resolved,
                    succeeded: false,
                    SafeFileFailureDetail(exception),
                    ExecutionCapability.WorkspaceRead);
            }
            return Error($"Failed to read file: {SafeFileFailureDetail(exception)}");
        }
        catch (Exception exception)
        {
            if (lease is not null && readReceipt is null)
            {
                _ = RecordFileReceipt(
                    lease,
                    "file.read",
                    resolved,
                    succeeded: false,
                    exception.GetType().Name,
                    ExecutionCapability.WorkspaceRead);
            }
            throw;
        }
        finally
        {
            if (lease is not null)
            {
                await lease.DisposeAsync();
            }
        }
    }

    private async ValueTask<ToolResult> HandleWriteFileAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var path = GetString(call.Arguments, "path");
        if (string.IsNullOrWhiteSpace(path))
        {
            return Error("write_file: missing required field 'path'. Re-emit the call with both path and content.");
        }

        if (!call.Arguments.TryGetPropertyValue("content", out var contentNode))
        {
            return Error("write_file: missing required field 'content'. Re-emit the call with the complete content payload.");
        }

        if (contentNode is not JsonValue contentValue
            || !contentValue.TryGetValue<string>(out var content))
        {
            return Error("write_file: 'content' must be a string.");
        }

        if (LooksLikeLineNumberedReadOutput(content))
        {
            return Error("Refusing to write internal read_file display text. Strip LINE| prefixes before writing.");
        }

        var crossProfile = GetBool(call.Arguments, "cross_profile");
        var resolvedResult = ResolveWritablePath(
            path,
            context,
            crossProfile,
            ExecutionPathAccess.Write);
        if (resolvedResult.Error is not null)
        {
            return Error(resolvedResult.Error);
        }

        var resolved = resolvedResult.Path!;
        await using var pathLock = await _state.AcquirePathAsync(resolved, cancellationToken);
        string? staleWarning = null;
        var validationError = ValidateStructuredContent(resolved, content);
        if (validationError is not null)
        {
            return Error(validationError);
        }

        IFileMutationCheckpoint? checkpoint = null;
        SandboxLease? lease = null;
        SafePathOperationGuard? targetGuard = null;
        SafePathOperationGuard? parentGuard = null;
        ExecutionReceipt? mutationReceipt = null;
        try
        {
            lease = await AcquireFileLeaseAsync(call, context, write: true, cancellationToken).ConfigureAwait(false);
            targetGuard = SafePathOperationGuard.TryOpenExistingFile(
                lease,
                resolved,
                FileAccess.ReadWrite);
            if (targetGuard is null)
            {
                parentGuard = SafePathOperationGuard.OpenDirectory(
                    lease,
                    Path.GetDirectoryName(resolved)!,
                    write: true,
                    create: true);
            }
            if (targetGuard is not null)
            {
                staleWarning = _state.CheckStale(context.SessionId, resolved);
            }
            string? before = string.Empty;
            if (targetGuard is not null)
            {
                if (BinaryFileExtensions.HasBinaryExtension(resolved)
                    || await IsLikelyBinaryAsync(targetGuard, cancellationToken))
                {
                    before = null;
                }
                else
                {
                    try
                    {
                        before = await ReadAllTextStrictAsync(targetGuard, cancellationToken);
                    }
                    catch (DecoderFallbackException)
                    {
                        before = null;
                    }
                }
            }

            checkpoint = _checkpoints is null
                ? null
                : await _checkpoints.CaptureAsync(
                    context.SessionId,
                    [resolved],
                    cancellationToken);
            targetGuard?.Dispose();
            targetGuard = null;
            var write = await WriteAtomicAsync(lease, resolved, content, cancellationToken);
            if (parentGuard?.DirectoriesCreated > 0)
            {
                write = write with { DirectoriesCreated = true };
            }
            SafetyTwinRuntime.CommitPath(resolved, ExecutionPathAccess.Write);
            mutationReceipt = RecordMutationReceipt(
                lease,
                "file.write",
                resolved,
                succeeded: true);
            checkpoint?.Commit();
            _state.NoteWrite(context.SessionId, resolved);
            var payload = new JsonObject
            {
                ["bytes_written"] = write.BytesWritten,
                ["dirs_created"] = write.DirectoriesCreated,
                ["resolved_path"] = resolved,
                ["files_modified"] = new JsonArray(resolved),
                ["execution_receipt"] = ReceiptPayload(mutationReceipt),
            };
            AppendToolWarning(payload, staleWarning);
            AppendToolWarning(payload, checkpoint?.Warning);

            return Success(
                payload,
                before is null ? null : UnifiedDiff(before, content, resolved));
        }
        catch (OperationCanceledException)
        {
            checkpoint?.Fail("File mutation was cancelled.");
            if (lease is not null && mutationReceipt is null)
            {
                _ = RecordMutationReceipt(
                    lease,
                    "file.write",
                    resolved,
                    succeeded: false,
                    "File mutation was cancelled.",
                    ExecutionTerminationReason.Cancelled);
            }
            throw;
        }
        catch (Exception exception) when (IsExpectedFileException(exception))
        {
            checkpoint?.Fail(SafeFileFailureDetail(exception));
            if (lease is not null && mutationReceipt is null)
            {
                _ = RecordMutationReceipt(
                    lease,
                    "file.write",
                    resolved,
                    succeeded: false,
                    SafeFileFailureDetail(exception));
            }
            return Error($"Failed to write file: {SafeFileFailureDetail(exception)}");
        }
        catch (Exception exception)
        {
            checkpoint?.Fail(SafeExceptionMessage(exception));
            if (lease is not null && mutationReceipt is null)
            {
                _ = RecordMutationReceipt(
                    lease,
                    "file.write",
                    resolved,
                    succeeded: false,
                    SafeExceptionMessage(exception));
            }
            throw;
        }
        finally
        {
            targetGuard?.Dispose();
            parentGuard?.Dispose();
            if (lease is not null)
            {
                await lease.DisposeAsync();
            }
        }
    }

    private async ValueTask<ToolResult> HandlePatchAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var mode = GetString(call.Arguments, "mode") ?? "replace";
        if (string.Equals(mode, "patch", StringComparison.Ordinal))
        {
            var patch = GetString(call.Arguments, "patch");
            return await HandleV4aPatchAsync(
                call,
                context,
                patch,
                GetBool(call.Arguments, "cross_profile"),
                cancellationToken);
        }

        if (!string.Equals(mode, "replace", StringComparison.Ordinal))
        {
            return Error($"Unknown patch mode: {mode}");
        }

        var path = GetString(call.Arguments, "path");
        var oldString = GetString(call.Arguments, "old_string");
        var newString = GetString(call.Arguments, "new_string");
        if (string.IsNullOrWhiteSpace(path))
        {
            return Error("patch replace mode requires 'path'.");
        }

        if (oldString is null || newString is null)
        {
            return Error("patch replace mode requires 'old_string' and 'new_string'.");
        }

        var resolvedResult = ResolveWritablePath(
            path,
            context,
            GetBool(call.Arguments, "cross_profile"),
            ExecutionPathAccess.Write);
        if (resolvedResult.Error is not null)
        {
            return Error(resolvedResult.Error);
        }

        var resolved = resolvedResult.Path!;
        await using var pathLock = await _state.AcquirePathAsync(resolved, cancellationToken);
        IFileMutationCheckpoint? checkpoint = null;
        SandboxLease? lease = null;
        SafePathOperationGuard? targetGuard = null;
        ExecutionReceipt? mutationReceipt = null;
        try
        {
            lease = await AcquireFileLeaseAsync(call, context, write: true, cancellationToken).ConfigureAwait(false);
            targetGuard = SafePathOperationGuard.OpenExistingFile(
                lease,
                resolved,
                FileAccess.ReadWrite);
            if (BinaryFileExtensions.HasBinaryExtension(resolved)
                || await IsLikelyBinaryAsync(targetGuard, cancellationToken))
            {
                mutationReceipt = RecordMutationReceipt(
                    lease,
                    "file.patch",
                    resolved,
                    succeeded: false,
                    "Binary content was rejected.");
                return Error($"Cannot patch binary file '{path}'.");
            }

            var before = await ReadAllTextStrictAsync(targetGuard, cancellationToken);
            var fuzzy = FuzzyTextMatcher.FindAndReplace(
                before,
                oldString,
                newString,
                GetBool(call.Arguments, "replace_all"));
            if (!fuzzy.Success)
            {
                if (FuzzyTextMatcher.IsAlreadyApplied(before, oldString, newString))
                {
                    mutationReceipt = RecordFileReceipt(
                        lease,
                        "file.patch.noop",
                        resolved,
                        succeeded: true,
                        "The requested edit was already applied; no write was performed.");
                    return Success(new JsonObject
                    {
                        ["success"] = true,
                        ["no_change"] = true,
                        ["already_applied"] = true,
                        ["note"] = $"File already contains the target text. No write was performed for {path}; do not resend this patch.",
                        ["diff"] = string.Empty,
                        ["files_modified"] = new JsonArray(),
                        ["resolved_path"] = resolved,
                        ["execution_receipt"] = ReceiptPayload(mutationReceipt),
                    });
                }

                var hint = FuzzyTextMatcher.FormatNoMatchHint(
                    fuzzy.Error,
                    fuzzy.MatchCount,
                    oldString,
                    before);
                mutationReceipt = RecordMutationReceipt(
                    lease,
                    "file.patch",
                    resolved,
                    succeeded: false,
                    "The requested patch did not match the secured file.");
                return Error((fuzzy.Error ?? "Could not patch file") + hint);
            }

            var validationError = ValidateStructuredContent(resolved, fuzzy.Content);
            if (validationError is not null)
            {
                mutationReceipt = RecordMutationReceipt(
                    lease,
                    "file.patch",
                    resolved,
                    succeeded: false,
                    "Candidate structured content was invalid.");
                return Error(validationError);
            }

            var staleWarning = _state.CheckStale(context.SessionId, resolved);
            checkpoint = _checkpoints is null
                ? null
                : await _checkpoints.CaptureAsync(
                    context.SessionId,
                    [resolved],
                    cancellationToken);
            targetGuard.Dispose();
            targetGuard = null;
            await WriteAtomicAsync(lease, resolved, fuzzy.Content, cancellationToken);
            SafetyTwinRuntime.CommitPath(resolved, ExecutionPathAccess.Write);
            targetGuard = SafePathOperationGuard.OpenExistingFile(
                lease,
                resolved,
                FileAccess.ReadWrite);
            var verified = await ReadAllTextStrictAsync(targetGuard, cancellationToken);
            if (!EquivalentLineEndings(fuzzy.Content, verified))
            {
                checkpoint?.Fail("Post-write verification failed.");
                mutationReceipt = RecordMutationReceipt(
                    lease,
                    "file.patch",
                    resolved,
                    succeeded: false,
                    "Post-write verification failed.");
                return Error($"Post-write verification failed for {path}: on-disk content differs from the intended patch.");
            }

            mutationReceipt = RecordMutationReceipt(
                lease,
                "file.patch",
                resolved,
                succeeded: true);
            _state.NoteWrite(context.SessionId, resolved);
            checkpoint?.Commit();
            var payload = new JsonObject
            {
                ["success"] = true,
                ["diff"] = UnifiedDiff(before, fuzzy.Content, resolved),
                ["files_modified"] = new JsonArray(resolved),
                ["resolved_path"] = resolved,
                ["execution_receipt"] = ReceiptPayload(mutationReceipt),
            };
            AppendToolWarning(payload, staleWarning);
            AppendToolWarning(payload, checkpoint?.Warning);

            return Success(payload);
        }
        catch (OperationCanceledException)
        {
            checkpoint?.Fail("File patch was cancelled.");
            if (lease is not null && mutationReceipt is null)
            {
                mutationReceipt = RecordMutationReceipt(
                    lease,
                    "file.patch",
                    resolved,
                    succeeded: false,
                    "File patch was cancelled.",
                    ExecutionTerminationReason.Cancelled);
            }
            throw;
        }
        catch (DecoderFallbackException)
        {
            checkpoint?.Fail("The target was not valid UTF-8.");
            if (lease is not null && mutationReceipt is null)
            {
                mutationReceipt = RecordMutationReceipt(
                    lease,
                    "file.patch",
                    resolved,
                    succeeded: false,
                    "The target was not valid UTF-8.");
            }
            return Error($"Cannot patch binary or non-UTF-8 file '{path}'.");
        }
        catch (Exception exception) when (IsExpectedFileException(exception))
        {
            checkpoint?.Fail(SafeFileFailureDetail(exception));
            if (lease is not null && mutationReceipt is null)
            {
                mutationReceipt = RecordMutationReceipt(
                    lease,
                    "file.patch",
                    resolved,
                    succeeded: false,
                    SafeFileFailureDetail(exception));
            }
            return Error($"Patch failed: {SafeFileFailureDetail(exception)}");
        }
        catch (Exception exception)
        {
            checkpoint?.Fail(SafeExceptionMessage(exception));
            if (lease is not null && mutationReceipt is null)
            {
                mutationReceipt = RecordMutationReceipt(
                    lease,
                    "file.patch",
                    resolved,
                    succeeded: false,
                    SafeExceptionMessage(exception));
            }
            throw;
        }
        finally
        {
            targetGuard?.Dispose();
            if (lease is not null)
            {
                await lease.DisposeAsync();
            }
        }
    }

    private async ValueTask<ToolResult> HandleV4aPatchAsync(
        ToolCall call,
        ToolExecutionContext context,
        string? patch,
        bool crossProfile,
        CancellationToken cancellationToken)
    {
        var parsed = V4aPatchParser.Parse(patch ?? string.Empty);
        if (!parsed.Success)
        {
            return Error(parsed.Error!);
        }

        var resolvedOperations = new List<ResolvedV4aOperation>();
        foreach (var operation in parsed.Operations)
        {
            var source = ResolveWritablePath(
                operation.Path,
                context,
                crossProfile,
                SourceAccess(operation.Kind));
            if (source.Error is not null)
            {
                return Error(source.Error);
            }

            string? destination = null;
            if (operation.Destination is not null)
            {
                var target = ResolveWritablePath(
                    operation.Destination,
                    context,
                    crossProfile,
                    ExecutionPathAccess.MoveDestination);
                if (target.Error is not null)
                {
                    return Error(target.Error);
                }

                destination = target.Path;
            }

            resolvedOperations.Add(new ResolvedV4aOperation(operation, source.Path!, destination));
        }

        var paths = resolvedOperations
            .SelectMany(operation => operation.Destination is null
                ? new[] { operation.Path }
                : new[] { operation.Path, operation.Destination })
            .Distinct(PathComparer)
            .Order(PathComparer)
            .ToArray();
        var locks = new List<IAsyncDisposable>();
        IFileMutationCheckpoint? checkpoint = null;
        SandboxLease? lease = null;
        var mutationReceipts = new List<ExecutionReceipt>();
        try
        {
            foreach (var path in paths)
            {
                locks.Add(await _state.AcquirePathAsync(path, cancellationToken));
            }
            lease = await AcquireFileLeaseAsync(call, context, write: true, cancellationToken).ConfigureAwait(false);

            var modified = new List<string>();
            var created = new List<string>();
            var deleted = new List<string>();
            var unchanged = new List<string>();
            var diffs = new List<string>();
            var warnings = new List<string>();
            var validated = new List<ValidatedV4aOperation>();

            foreach (var resolved in resolvedOperations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (resolved.Operation.Kind)
                {
                    case V4aOperationKind.Add:
                        using (var addExistingGuard = SafePathOperationGuard.TryOpenExistingFile(
                                   lease,
                                   resolved.Path,
                                   FileAccess.Read))
                        {
                            if (addExistingGuard is not null)
                            {
                                AddStaleWarning(resolved.Path);
                            }
                        }
                        var addContent = resolved.Operation.AddedContent ?? string.Empty;
                        var addValidation = ValidateStructuredContent(resolved.Path, addContent);
                        if (addValidation is not null)
                        {
                            return Error(addValidation);
                        }

                        validated.Add(new ValidatedV4aOperation(resolved, null, addContent));
                        break;

                    case V4aOperationKind.Update:
                    {
                        using var updateGuard = SafePathOperationGuard.OpenExistingFile(
                            lease,
                            resolved.Path,
                            FileAccess.Read);
                        AddStaleWarning(resolved.Path);
                        var before = await ReadAllTextStrictAsync(updateGuard, cancellationToken);
                        var update = V4aPatchParser.ApplyUpdate(before, resolved.Operation);
                        if (!update.Success)
                        {
                            return Error(update.Error!);
                        }

                        var updateValidation = ValidateStructuredContent(resolved.Path, update.Content);
                        if (updateValidation is not null)
                        {
                            return Error(updateValidation);
                        }

                        validated.Add(new ValidatedV4aOperation(
                            resolved,
                            before,
                            update.Content,
                            update.Strategy == "already_applied"
                            || string.Equals(before, update.Content, StringComparison.Ordinal)));
                        break;
                    }

                    case V4aOperationKind.Delete:
                    {
                        using var deleteReadGuard = SafePathOperationGuard.OpenExistingFile(
                            lease,
                            resolved.Path,
                            FileAccess.Read);
                        AddStaleWarning(resolved.Path);
                        var deletedContent = await ReadAllTextStrictAsync(
                            deleteReadGuard,
                            cancellationToken);
                        validated.Add(new ValidatedV4aOperation(resolved, deletedContent, null));
                        break;
                    }

                    case V4aOperationKind.Move:
                        if (resolved.Destination is null)
                        {
                            return Error($"V4A Move File source does not exist: {resolved.Operation.Path}");
                        }
                        using (var moveReadGuard = SafePathOperationGuard.OpenExistingFile(
                                   lease,
                                   resolved.Path,
                                   FileAccess.Read))
                        {
                            AddStaleWarning(resolved.Path);
                        }
                        if (SecurePathExists(lease, resolved.Destination))
                        {
                            return Error($"V4A Move File destination already exists: {resolved.Operation.Destination}");
                        }

                        validated.Add(new ValidatedV4aOperation(resolved, null, null));
                        break;
                }

                void AddStaleWarning(string guardedPath)
                {
                    var warning = _state.CheckStale(context.SessionId, guardedPath);
                    if (warning is not null)
                    {
                        warnings.Add(warning);
                    }
                }
            }

            var mutationPaths = validated
                .Where(plan => !plan.NoChange)
                .SelectMany(plan => plan.Resolved.Destination is null
                    ? new[] { plan.Resolved.Path }
                    : new[] { plan.Resolved.Path, plan.Resolved.Destination })
                .Distinct(PathComparer)
                .Order(PathComparer)
                .ToArray();
            if (_checkpoints is not null && mutationPaths.Length > 0)
            {
                var checkpointGuards = new List<SafePathOperationGuard>();
                try
                {
                    foreach (var guardedPath in mutationPaths)
                    {
                        var existingGuard = SafePathOperationGuard.TryOpenExistingFile(
                            lease,
                            guardedPath,
                            FileAccess.Read);
                        checkpointGuards.Add(existingGuard
                            ?? SafePathOperationGuard.OpenDirectory(
                                lease,
                                Path.GetDirectoryName(guardedPath)!,
                                write: true,
                                create: true));
                    }
                    checkpoint = await _checkpoints.CaptureAsync(
                        context.SessionId,
                        mutationPaths,
                        cancellationToken);
                    if (!string.IsNullOrWhiteSpace(checkpoint?.Warning))
                    {
                        warnings.Add(checkpoint.Warning);
                    }
                }
                finally
                {
                    for (var index = checkpointGuards.Count - 1; index >= 0; index--)
                    {
                        checkpointGuards[index].Dispose();
                    }
                }
            }
            foreach (var plan in validated)
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (plan.Resolved.Operation.Kind)
                {
                    case V4aOperationKind.Add:
                        await WriteAtomicAsync(lease, plan.Resolved.Path, plan.After!, cancellationToken);
                        SafetyTwinRuntime.CommitPath(
                            plan.Resolved.Path,
                            ExecutionPathAccess.Write);
                        created.Add(plan.Resolved.Path);
                        diffs.Add(UnifiedDiff(string.Empty, plan.After!, plan.Resolved.Path));
                        using (var addStateGuard = SafePathOperationGuard.OpenExistingFile(
                                   lease,
                                   plan.Resolved.Path,
                                   FileAccess.Read))
                        {
                            _state.NoteWrite(context.SessionId, plan.Resolved.Path);
                        }
                        mutationReceipts.Add(RecordMutationReceipt(
                            lease,
                            "file.add",
                            plan.Resolved.Path,
                            succeeded: true));
                        break;

                    case V4aOperationKind.Update:
                        if (plan.NoChange)
                        {
                            unchanged.Add(plan.Resolved.Path);
                            mutationReceipts.Add(RecordFileReceipt(
                                lease,
                                "file.patch.noop",
                                plan.Resolved.Path,
                                succeeded: true,
                                "The requested V4A update was already applied; no write was performed."));
                            break;
                        }

                        await WriteAtomicAsync(lease, plan.Resolved.Path, plan.After!, cancellationToken);
                        SafetyTwinRuntime.CommitPath(
                            plan.Resolved.Path,
                            ExecutionPathAccess.Write);
                        modified.Add(plan.Resolved.Path);
                        diffs.Add(UnifiedDiff(plan.Before!, plan.After!, plan.Resolved.Path));
                        using (var updateStateGuard = SafePathOperationGuard.OpenExistingFile(
                                   lease,
                                   plan.Resolved.Path,
                                   FileAccess.Read))
                        {
                            _state.NoteWrite(context.SessionId, plan.Resolved.Path);
                        }
                        mutationReceipts.Add(RecordMutationReceipt(
                            lease,
                            "file.update",
                            plan.Resolved.Path,
                            succeeded: true));
                        break;

                    case V4aOperationKind.Delete:
                        using (var deleteGuard = SafePathOperationGuard.OpenExistingFile(
                                   lease,
                                   plan.Resolved.Path,
                                   FileAccess.ReadWrite))
                        {
                            deleteGuard.DeleteFile();
                        }
                        SafetyTwinRuntime.CommitPath(
                            plan.Resolved.Path,
                            ExecutionPathAccess.Delete);
                        deleted.Add(plan.Resolved.Path);
                        diffs.Add(UnifiedDiff(plan.Before!, string.Empty, plan.Resolved.Path));
                        mutationReceipts.Add(RecordMutationReceipt(
                            lease,
                            "file.delete",
                            plan.Resolved.Path,
                            succeeded: true));
                        break;

                    case V4aOperationKind.Move:
                        using (var moveGuard = SafePathOperationGuard.OpenExistingFile(
                                   lease,
                                   plan.Resolved.Path,
                                   FileAccess.ReadWrite))
                        {
                            moveGuard.MoveFileTo(plan.Resolved.Destination!);
                        }
                        SafetyTwinRuntime.CommitPath(
                            plan.Resolved.Path,
                            ExecutionPathAccess.MoveSource);
                        SafetyTwinRuntime.CommitPath(
                            plan.Resolved.Destination!,
                            ExecutionPathAccess.MoveDestination);
                        _state.NoteWrite(context.SessionId, plan.Resolved.Destination!);
                        deleted.Add(plan.Resolved.Path);
                        created.Add(plan.Resolved.Destination!);
                        mutationReceipts.Add(RecordMutationReceipt(
                            lease,
                            "file.move",
                            plan.Resolved.Path,
                            succeeded: true,
                            $"destination={plan.Resolved.Destination}"));
                        break;
                }
            }

            checkpoint?.Commit();

            var payload = new JsonObject
            {
                ["success"] = true,
                ["diff"] = string.Join('\n', diffs),
            };
            AddArrayIfAny(payload, "files_modified", modified);
            AddArrayIfAny(payload, "files_created", created);
            AddArrayIfAny(payload, "files_deleted", deleted);
            AddArrayIfAny(payload, "files_unchanged", unchanged);
            var noChange = modified.Count == 0 && created.Count == 0 && deleted.Count == 0;
            payload["no_change"] = noChange;
            if (noChange && unchanged.Count > 0)
            {
                payload["already_applied"] = true;
                payload["note"] = "Every V4A update was already applied. No filesystem write was performed; do not resend this patch.";
            }
            payload["execution_receipts"] = ReceiptPayloads(mutationReceipts);
            if (warnings.Count > 0)
            {
                payload["_warning"] = string.Join(" | ", warnings.Distinct(StringComparer.Ordinal));
            }

            return Success(payload);
        }
        catch (OperationCanceledException)
        {
            checkpoint?.Fail("V4A patch was cancelled.");
            if (lease is not null)
            {
                _ = RecordMutationReceipt(
                    lease,
                    "file.patch",
                    paths.FirstOrDefault(),
                    succeeded: false,
                    "V4A patch was cancelled.",
                    ExecutionTerminationReason.Cancelled);
            }
            throw;
        }
        catch (DecoderFallbackException)
        {
            checkpoint?.Fail("A V4A target was not valid UTF-8.");
            if (lease is not null)
            {
                _ = RecordMutationReceipt(
                    lease,
                    "file.patch",
                    paths.FirstOrDefault(),
                    succeeded: false,
                    "A V4A target was not valid UTF-8.");
            }
            return Error("V4A patch cannot update a binary or non-UTF-8 file.");
        }
        catch (Exception exception) when (IsExpectedFileException(exception))
        {
            checkpoint?.Fail(SafeFileFailureDetail(exception));
            if (lease is not null)
            {
                _ = RecordMutationReceipt(
                    lease,
                    "file.patch",
                    paths.FirstOrDefault(),
                    succeeded: false,
                    SafeFileFailureDetail(exception));
            }
            return Error($"V4A patch failed: {SafeFileFailureDetail(exception)}");
        }
        catch (Exception exception)
        {
            checkpoint?.Fail(SafeExceptionMessage(exception));
            if (lease is not null)
            {
                _ = RecordMutationReceipt(
                    lease,
                    "file.patch",
                    paths.FirstOrDefault(),
                    succeeded: false,
                    SafeExceptionMessage(exception));
            }
            throw;
        }
        finally
        {
            if (lease is not null)
            {
                await lease.DisposeAsync();
            }
            for (var index = locks.Count - 1; index >= 0; index--)
            {
                await locks[index].DisposeAsync();
            }
        }
    }

    private async ValueTask<ToolResult> HandleSearchFilesAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var pattern = GetString(call.Arguments, "pattern");
        if (string.IsNullOrEmpty(pattern))
        {
            return Error("search_files: missing required field 'pattern'.");
        }

        var target = GetString(call.Arguments, "target") ?? "content";
        target = target switch
        {
            "grep" => "content",
            "find" => "files",
            _ => target,
        };
        if (target is not ("content" or "files"))
        {
            return Error("search_files target must be 'content' or 'files'.");
        }

        var path = GetString(call.Arguments, "path") ?? ".";
        string? resolved = null;
        Exception? wholePathResolutionError = null;
        try
        {
            resolved = _safety.ResolvePath(path, context.WorkingDirectory);
        }
        catch (Exception exception) when (IsExpectedFileException(exception))
        {
            wholePathResolutionError = exception;
        }

        var searchRoots = new List<string>();
        string? searchPathWarning = null;
        string? wholePathBlock = null;
        Exception? wholePathAuthorizationError = null;
        string? authorizedWholePath = null;
        if (resolved is not null)
        {
            wholePathBlock = _safety.GetReadBlockError(path, resolved);
            if (wholePathBlock is null)
            {
                try
                {
                    authorizedWholePath = AuthorizeFilePath(context, resolved, ExecutionPathAccess.Read);
                }
                catch (Exception exception) when (IsExpectedFileException(exception))
                {
                    wholePathAuthorizationError = exception;
                }
            }
        }

        var wholePathExists = resolved is not null && SearchPathExists(resolved);
        var splitPaths = wholePathExists
            ? []
            : SplitSearchPathList(path);
        if (splitPaths.Count >= 2)
        {
            var candidates = new List<SearchPathCandidate>(splitPaths.Count);
            foreach (var splitPath in splitPaths)
            {
                string candidate;
                try
                {
                    candidate = _safety.ResolvePath(splitPath, context.WorkingDirectory);
                }
                catch (Exception exception) when (IsExpectedFileException(exception))
                {
                    return Error($"Invalid search path: {SafeExceptionMessage(exception)}");
                }

                var candidateBlock = _safety.GetReadBlockError(splitPath, candidate);
                if (candidateBlock is not null)
                {
                    return Error(candidateBlock);
                }

                string authorized;
                try
                {
                    authorized = AuthorizeFilePath(context, candidate, ExecutionPathAccess.Read);
                }
                catch (Exception exception) when (IsExpectedFileException(exception))
                {
                    return Error($"File search was denied by the execution profile: {SafeExceptionMessage(exception)}");
                }

                candidates.Add(new SearchPathCandidate(
                    splitPath,
                    authorized,
                    SearchPathExists(authorized)));
            }

            if (candidates.Any(candidate => candidate.Exists))
            {
                searchRoots.AddRange(candidates
                    .Where(candidate => candidate.Exists)
                    .Select(candidate => candidate.Resolved)
                    .Distinct(PathComparer));
                var missing = candidates
                    .Where(candidate => !candidate.Exists)
                    .Select(candidate => candidate.Input)
                    .ToArray();
                searchPathWarning = $"path contained {splitPaths.Count} entries; searched {searchRoots.Count} that exist";
                if (missing.Length > 0)
                {
                    searchPathWarning += "; skipped missing: "
                        + string.Join(", ", missing.Take(3));
                    if (missing.Length > 3)
                    {
                        searchPathWarning += $" (+{missing.Length - 3} more)";
                    }
                }
            }
        }

        if (searchRoots.Count == 0)
        {
            if (resolved is null)
            {
                return Error($"Invalid search path: {SafeExceptionMessage(wholePathResolutionError!)}");
            }

            if (wholePathBlock is not null)
            {
                return Error(wholePathBlock);
            }

            if (wholePathAuthorizationError is not null)
            {
                return Error($"File search was denied by the execution profile: {SafeExceptionMessage(wholePathAuthorizationError)}");
            }

            resolved = authorizedWholePath!;
            searchRoots.Add(authorizedWholePath!);
        }
        else
        {
            resolved = searchRoots[0];
        }

        var requestedLimit = GetInt(call.Arguments, "limit", DefaultSearchLimit);
        var requestedOffset = GetInt(call.Arguments, "offset", DefaultSearchOffset);
        var requestedContextLines = GetInt(call.Arguments, "context", 0);
        var limit = Math.Clamp(requestedLimit, 1, MaxSearchLimit);
        var offset = Math.Clamp(requestedOffset, 0, MaxSearchResultWindow);
        var fileGlob = GetString(call.Arguments, "file_glob");
        var outputMode = GetString(call.Arguments, "output_mode") ?? "content";
        var contextLines = Math.Clamp(requestedContextLines, 0, MaxSearchContextLines);
        var limitsClamped = requestedLimit != limit
            || requestedOffset != offset
            || requestedContextLines != contextLines;
        if (outputMode is not ("content" or "files_only" or "count"))
        {
            return Error("search_files output_mode must be content, files_only, or count.");
        }

        Regex? regex = null;
        Regex? ignoreCaseProbeRegex = null;
        if (target == "content")
        {
            try
            {
                regex = new Regex(
                    pattern,
                    RegexOptions.CultureInvariant,
                    SearchRegexTimeout);
                ignoreCaseProbeRegex = new Regex(
                    pattern,
                    RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
                    SearchRegexTimeout);
            }
            catch (ArgumentException exception)
            {
                return Error($"Search failed: invalid regular expression ({SafeExceptionMessage(exception)}).");
            }
        }

        SandboxLease? lease = null;
        ExecutionReceipt? searchReceipt = null;
        var gateAcquired = false;
        try
        {
            lease = await AcquireFileLeaseAsync(call, context, write: false, cancellationToken).ConfigureAwait(false);
            await SearchConcurrencyGate.WaitAsync(cancellationToken);
            gateAcquired = true;
            var enumeration = EnumerateFiles(lease, searchRoots, cancellationToken);
            var files = enumeration.Files.ToArray();
            if (target == "files")
            {
                var result = SearchFileNames(
                    pattern,
                    files,
                    enumeration,
                    lease,
                    limitsClamped,
                    offset,
                    limit,
                    contextLines);
                AppendWarning(result, searchPathWarning);
                searchReceipt = RecordFileReceipt(
                    lease,
                    "file.search",
                    resolved,
                    succeeded: true,
                    requiredCapability: ExecutionCapability.WorkspaceRead);
                result["execution_receipt"] = ReceiptPayload(searchReceipt);
                return Success(result);
            }

            var contentResult = await SearchContentAsync(
                regex!,
                ignoreCaseProbeRegex!,
                pattern,
                files,
                enumeration,
                fileGlob,
                outputMode,
                contextLines,
                offset,
                limit,
                limitsClamped,
                lease,
                cancellationToken);
            AppendWarning(contentResult, searchPathWarning);
            searchReceipt = RecordFileReceipt(
                lease,
                "file.search",
                resolved,
                succeeded: true,
                requiredCapability: ExecutionCapability.WorkspaceRead);
            contentResult["execution_receipt"] = ReceiptPayload(searchReceipt);
            return Success(contentResult);
        }
        catch (RegexMatchTimeoutException)
        {
            if (lease is not null && searchReceipt is null)
            {
                searchReceipt = RecordFileReceipt(
                    lease,
                    "file.search",
                    resolved,
                    succeeded: false,
                    "Regular expression evaluation timed out.",
                    ExecutionCapability.WorkspaceRead,
                    ExecutionTerminationReason.TimedOut);
            }
            return Error("Search failed: regular expression exceeded the safe match timeout.");
        }
        catch (OperationCanceledException)
        {
            if (lease is not null && searchReceipt is null)
            {
                _ = RecordFileReceipt(
                    lease,
                    "file.search",
                    resolved,
                    succeeded: false,
                    "File search was cancelled.",
                    ExecutionCapability.WorkspaceRead,
                    ExecutionTerminationReason.Cancelled);
            }
            throw;
        }
        catch (Exception exception) when (IsExpectedFileException(exception))
        {
            if (lease is not null && searchReceipt is null)
            {
                _ = RecordFileReceipt(
                    lease,
                    "file.search",
                    resolved,
                    succeeded: false,
                    SafeFileFailureDetail(exception),
                    ExecutionCapability.WorkspaceRead);
            }
            return Error($"Search failed: {SafeFileFailureDetail(exception)}");
        }
        catch (Exception exception)
        {
            if (lease is not null && searchReceipt is null)
            {
                _ = RecordFileReceipt(
                    lease,
                    "file.search",
                    resolved,
                    succeeded: false,
                    exception.GetType().Name,
                    ExecutionCapability.WorkspaceRead);
            }
            throw;
        }
        finally
        {
            if (gateAcquired)
            {
                SearchConcurrencyGate.Release();
            }
            if (lease is not null)
            {
                await lease.DisposeAsync();
            }
        }
    }

    private async Task<JsonObject> SearchContentAsync(
        Regex regex,
        Regex ignoreCaseProbeRegex,
        string rawPattern,
        IReadOnlyList<string> files,
        SearchEnumerationResult enumeration,
        string? fileGlob,
        string outputMode,
        int contextLines,
        int offset,
        int limit,
        bool limitsClamped,
        SandboxLease lease,
        CancellationToken cancellationToken)
    {
        var pageMatches = new List<SearchMatch>(limit);
        var matchedFiles = new List<string>();
        var counts = new Dictionary<string, int>(PathComparer);
        var totalContentResults = 0;
        var filesRead = 0;
        var oversizedFilesSkipped = 0;
        var unreadableFilesSkipped = 0;
        long bytesScanned = 0;
        var byteBudgetExhausted = false;
        var hasAnyDirectMatch = false;
        var caseInsensitiveProbeComplete = true;
        var caseInsensitiveMatchingLines = 0;
        var caseInsensitiveMatchingFiles = 0;
        var literalProbeEnabled = PatternContainsRegexMetacharacter(rawPattern);
        var literalMatches = 0;
        var literalMatchingFiles = 0;

        foreach (var file in files.Order(PathComparer))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(fileGlob)
                && !FileSystemName.MatchesSimpleExpression(
                    fileGlob,
                    Path.GetFileName(file),
                    ignoreCase: OperatingSystem.IsWindows()))
            {
                continue;
            }

            if (_safety.GetReadBlockError(file, file) is not null)
            {
                continue;
            }

            try
            {
                if (BinaryFileExtensions.HasBinaryExtension(file))
                {
                    continue;
                }

                using var fileGuard = SafePathOperationGuard.OpenExistingFile(
                    lease,
                    file,
                    FileAccess.Read);
                var fileLength = fileGuard.Length;
                if (fileLength > MaxSearchFileBytes)
                {
                    oversizedFilesSkipped++;
                    continue;
                }

                if (fileLength > MaxSearchBytesScanned - bytesScanned)
                {
                    byteBudgetExhausted = true;
                    break;
                }

                bytesScanned += fileLength;
                if (await IsLikelyBinaryAsync(fileGuard, cancellationToken))
                {
                    continue;
                }

                filesRead++;
                fileGuard.Stream.Position = 0;
                using var reader = new StreamReader(
                    fileGuard.Stream,
                    StrictUtf8,
                    detectEncodingFromByteOrderMarks: true,
                    bufferSize: 4096,
                    leaveOpen: true);
                var recentLines = new Queue<SearchLine>(contextLines);
                var directMatches = 0;
                var contextThroughLine = 0;
                var lastSelectedLine = 0;
                var lineNumber = 0;
                var caseInsensitiveMatchInFile = false;
                var literalMatchInFile = false;
                string? line;
                while ((line = await reader.ReadLineAsync(cancellationToken)) is not null)
                {
                    lineNumber++;
                    var isDirectMatch = regex.IsMatch(line);
                    if (isDirectMatch)
                    {
                        hasAnyDirectMatch = true;
                        directMatches++;
                        if (outputMode == "files_only")
                        {
                            break;
                        }
                    }
                    else if (!hasAnyDirectMatch)
                    {
                        if (caseInsensitiveProbeComplete)
                        {
                            try
                            {
                                if (ignoreCaseProbeRegex.IsMatch(line))
                                {
                                    caseInsensitiveMatchingLines++;
                                    caseInsensitiveMatchInFile = true;
                                }
                            }
                            catch (RegexMatchTimeoutException)
                            {
                                caseInsensitiveProbeComplete = false;
                            }
                        }

                        if (literalProbeEnabled)
                        {
                            var occurrences = CountLiteralOccurrences(line, rawPattern);
                            if (occurrences > 0)
                            {
                                literalMatches += occurrences;
                                literalMatchInFile = true;
                            }
                        }
                    }

                    if (outputMode == "content")
                    {
                        if (isDirectMatch)
                        {
                            foreach (var recent in recentLines)
                            {
                                if (recent.Line > lastSelectedLine)
                                {
                                    AddSelectedLine(recent.Line, recent.Content);
                                    lastSelectedLine = recent.Line;
                                }
                            }

                            if (lineNumber > lastSelectedLine)
                            {
                                AddSelectedLine(lineNumber, line);
                                lastSelectedLine = lineNumber;
                            }

                            contextThroughLine = Math.Max(
                                contextThroughLine,
                                lineNumber + contextLines);
                        }
                        else if (lineNumber <= contextThroughLine
                                 && lineNumber > lastSelectedLine)
                        {
                            AddSelectedLine(lineNumber, line);
                            lastSelectedLine = lineNumber;
                        }

                        if (contextLines > 0)
                        {
                            recentLines.Enqueue(new SearchLine(lineNumber, line));
                            while (recentLines.Count > contextLines)
                            {
                                recentLines.Dequeue();
                            }
                        }
                    }
                }

                if (directMatches > 0)
                {
                    counts[file] = directMatches;
                    matchedFiles.Add(file);
                }
                if (caseInsensitiveMatchInFile)
                {
                    caseInsensitiveMatchingFiles++;
                }
                if (literalMatchInFile)
                {
                    literalMatchingFiles++;
                }
            }
            catch (Exception exception) when (
                exception is IOException
                    or UnauthorizedAccessException
                    or DecoderFallbackException
                    or NotSupportedException)
            {
                unreadableFilesSkipped++;
                continue;
            }

            void AddSelectedLine(int selectedLine, string content)
            {
                if (totalContentResults >= offset && pageMatches.Count < limit)
                {
                    pageMatches.Add(new SearchMatch(
                        file,
                        selectedLine,
                        content.Length <= MaxSearchRenderedLineLength
                            ? content
                            : content[..MaxSearchRenderedLineLength]));
                }

                totalContentResults++;
            }
        }

        JsonObject payload;
        int knownPageSourceCount;
        if (outputMode == "files_only")
        {
            var page = matchedFiles.Skip(offset).Take(limit).ToArray();
            knownPageSourceCount = matchedFiles.Count;
            payload = new JsonObject
            {
                ["total_count"] = matchedFiles.Count,
                ["files"] = ToJsonArray(page),
            };
        }
        else if (outputMode == "count")
        {
            var page = counts.Skip(offset).Take(limit).ToArray();
            knownPageSourceCount = counts.Count;
            var countObject = new JsonObject();
            foreach (var pair in page)
            {
                countObject[pair.Key] = pair.Value;
            }

            payload = new JsonObject
            {
                ["total_count"] = counts.Values.Sum(),
                ["counts"] = countObject,
            };
        }
        else
        {
            knownPageSourceCount = totalContentResults;
            payload = new JsonObject
            {
                ["total_count"] = totalContentResults,
            };
            AddMatches(payload, pageMatches);
        }

        var scanIncomplete = enumeration.Truncated
            || enumeration.UnreadableDirectoriesSkipped > 0
            || byteBudgetExhausted
            || oversizedFilesSkipped > 0
            || unreadableFilesSkipped > 0;
        var hasMoreKnownResults = knownPageSourceCount > offset + limit;
        payload["truncated"] = hasMoreKnownResults || scanIncomplete;
        payload["files_enumerated"] = files.Count;
        payload["entries_scanned"] = enumeration.EntriesScanned;
        payload["files_read"] = filesRead;
        payload["bytes_scanned"] = bytesScanned;
        if (enumeration.UnreadableDirectoriesSkipped > 0)
        {
            payload["unreadable_directories_skipped"] = enumeration.UnreadableDirectoriesSkipped;
        }

        if (oversizedFilesSkipped > 0)
        {
            payload["oversized_files_skipped"] = oversizedFilesSkipped;
        }

        if (unreadableFilesSkipped > 0)
        {
            payload["unreadable_files_skipped"] = unreadableFilesSkipped;
        }

        if (scanIncomplete)
        {
            payload["scan_incomplete"] = true;
            payload["total_count_is_lower_bound"] = true;
            payload["budget_hint"] = $"Search reached a safety budget (max {MaxSearchEntriesScanned} filesystem entries, {MaxSearchBytesScanned} bytes total, {MaxSearchFileBytes} bytes per file) or skipped an unreadable path. Narrow path/file_glob/pattern.";
        }

        AddAppliedSearchLimits(payload, limitsClamped, offset, limit, contextLines);
        if (hasMoreKnownResults)
        {
            payload["next_offset"] = offset + limit;
            payload["hint"] = $"Results truncated. Use offset={offset + limit} to continue, or narrow the pattern/file_glob.";
        }

        if ((outputMode == "content" ? totalContentResults : matchedFiles.Count) == 0)
        {
            if (caseInsensitiveProbeComplete && caseInsensitiveMatchingLines > 0)
            {
                AppendWarning(
                    payload,
                    $"0 exact matches, but {caseInsensitiveMatchingLines} case-insensitive matching line(s) in {caseInsensitiveMatchingFiles} file(s) - the pattern's casing may be wrong.");
            }
            else if (literalProbeEnabled && literalMatches > 0)
            {
                AppendWarning(
                    payload,
                    $"0 regex matches, but {literalMatches} literal match(es) in {literalMatchingFiles} file(s) - the pattern contains regex metacharacters that likely need escaping (or use a simpler substring).");
            }

            if (PatternContainsRegexNewline(rawPattern))
            {
                AppendWarning(
                    payload,
                    "0 results found. search_files is line-oriented; \\n does not match across lines. Use context=N or search for a literal \\\\n.");
            }
        }

        return payload;
    }

    private JsonObject SearchFileNames(
        string pattern,
        IReadOnlyList<string> files,
        SearchEnumerationResult enumeration,
        SandboxLease lease,
        bool limitsClamped,
        int offset,
        int limit,
        int contextLines)
    {
        var leafPattern = pattern.Replace('\\', '/').Split('/').Last();
        if (!leafPattern.StartsWith('*'))
        {
            leafPattern = "*" + leafPattern;
        }
        var unreadableFilesSkipped = 0;
        var matchingFiles = new List<SearchFileCandidate>();
        foreach (var file in files)
        {
            if (!FileSystemName.MatchesSimpleExpression(
                    leafPattern,
                    Path.GetFileName(file),
                    ignoreCase: OperatingSystem.IsWindows())
                || _safety.GetReadBlockError(file, file) is not null)
            {
                continue;
            }

            try
            {
                using var fileGuard = SafePathOperationGuard.OpenExistingFile(
                    lease,
                    file,
                    FileAccess.Read);
                matchingFiles.Add(new SearchFileCandidate(file, File.GetLastWriteTimeUtc(file)));
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                unreadableFilesSkipped++;
            }
        }

        var matches = matchingFiles
            .OrderByDescending(candidate => candidate.LastWriteTimeUtc)
            .ThenBy(candidate => candidate.Path, PathComparer)
            .Select(candidate => candidate.Path)
            .ToArray();
        var page = matches.Skip(offset).Take(limit).ToArray();
        var payload = new JsonObject
        {
            ["total_count"] = matches.Length,
            ["files"] = ToJsonArray(page),
            ["files_enumerated"] = files.Count,
            ["entries_scanned"] = enumeration.EntriesScanned,
        };
        var scanIncomplete = enumeration.Truncated
            || enumeration.UnreadableDirectoriesSkipped > 0
            || unreadableFilesSkipped > 0;
        var hasMoreKnownResults = matches.Length > offset + limit;
        payload["truncated"] = hasMoreKnownResults || scanIncomplete;
        if (unreadableFilesSkipped > 0)
        {
            payload["unreadable_files_skipped"] = unreadableFilesSkipped;
        }

        if (enumeration.UnreadableDirectoriesSkipped > 0)
        {
            payload["unreadable_directories_skipped"] = enumeration.UnreadableDirectoriesSkipped;
        }

        if (scanIncomplete)
        {
            payload["scan_incomplete"] = true;
            payload["total_count_is_lower_bound"] = true;
            payload["budget_hint"] = $"Search reached the {MaxSearchEntriesScanned}-entry safety budget or skipped an unreadable path. Narrow path/pattern.";
        }

        AddAppliedSearchLimits(payload, limitsClamped, offset, limit, contextLines);
        if (hasMoreKnownResults)
        {
            payload["next_offset"] = offset + limit;
            payload["hint"] = $"Results truncated. Use offset={offset + limit} to continue.";
        }

        return payload;
    }

    private static void AddAppliedSearchLimits(
        JsonObject payload,
        bool limitsClamped,
        int offset,
        int limit,
        int contextLines)
    {
        if (!limitsClamped)
        {
            return;
        }

        payload["limits_clamped"] = true;
        payload["applied_offset"] = offset;
        payload["applied_limit"] = limit;
        payload["applied_context"] = contextLines;
    }

    private static bool SearchPathExists(string path) =>
        File.Exists(path) || Directory.Exists(path);

    private static IReadOnlyList<string> SplitSearchPathList(string path) =>
        path.Split(
            [',', ';', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static void AppendWarning(JsonObject payload, string? warning)
    {
        if (string.IsNullOrWhiteSpace(warning))
        {
            return;
        }

        var existing = payload["warning"]?.GetValue<string>();
        payload["warning"] = string.IsNullOrWhiteSpace(existing)
            ? warning
            : existing + " " + warning;
    }

    private static void AppendToolWarning(JsonObject payload, string? warning)
    {
        if (string.IsNullOrWhiteSpace(warning))
        {
            return;
        }

        var existing = payload["_warning"]?.GetValue<string>();
        payload["_warning"] = string.IsNullOrWhiteSpace(existing)
            ? warning
            : existing + " | " + warning;
    }

    private static void AppendHint(JsonObject payload, string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint))
        {
            return;
        }

        var existing = payload["hint"]?.GetValue<string>();
        payload["hint"] = string.IsNullOrWhiteSpace(existing)
            ? hint
            : existing + " " + hint;
    }

    private static int CountLiteralOccurrences(string value, string pattern)
    {
        var count = 0;
        var start = 0;
        while (start <= value.Length - pattern.Length)
        {
            var index = value.IndexOf(pattern, start, StringComparison.Ordinal);
            if (index < 0)
            {
                break;
            }

            count++;
            start = index + pattern.Length;
        }

        return count;
    }

    private static bool PatternContainsRegexMetacharacter(string pattern)
    {
        const string metacharacters = ".[](){}?*+^$\\|";
        return pattern.Any(metacharacters.Contains);
    }

    private static SearchEnumerationResult EnumerateFiles(
        SandboxLease lease,
        IReadOnlyList<string> roots,
        CancellationToken cancellationToken)
    {
        var files = new List<string>();
        var seenFiles = new HashSet<string>(PathComparer);
        var visitedDirectories = new HashSet<string>(PathComparer);
        var entriesScanned = 0;
        var unreadableDirectoriesSkipped = 0;
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rootDirectoryGuard = SafePathOperationGuard.TryOpenDirectory(lease, root);
            if (rootDirectoryGuard is null)
            {
                using var fileGuard = SafePathOperationGuard.OpenExistingFile(
                    lease,
                    root,
                    FileAccess.Read);
                if (seenFiles.Add(root))
                {
                    if (entriesScanned >= MaxSearchEntriesScanned)
                    {
                        return new SearchEnumerationResult(
                            files,
                            entriesScanned,
                            true,
                            unreadableDirectoriesSkipped);
                    }
                    entriesScanned++;
                    files.Add(root);
                }
                continue;
            }
            rootDirectoryGuard.Dispose();

            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.TryPop(out var directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!visitedDirectories.Add(directory))
                {
                    continue;
                }

                IEnumerator<FileSystemInfo>? enumerator;
                SafePathOperationGuard? directoryGuard = null;
                try
                {
                    directoryGuard = SafePathOperationGuard.OpenDirectory(lease, directory);
                    enumerator = new DirectoryInfo(directory)
                        .EnumerateFileSystemInfos()
                        .GetEnumerator();
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
                {
                    directoryGuard?.Dispose();
                    unreadableDirectoriesSkipped++;
                    continue;
                }

                using (directoryGuard)
                using (enumerator)
                {
                    while (true)
                    {
                        FileSystemInfo entry;
                        try
                        {
                            if (!enumerator.MoveNext())
                            {
                                break;
                            }

                            entry = enumerator.Current;
                        }
                        catch (Exception exception) when (
                            exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
                        {
                            unreadableDirectoriesSkipped++;
                            break;
                        }

                        if (entriesScanned >= MaxSearchEntriesScanned)
                        {
                            return new SearchEnumerationResult(
                                files,
                                entriesScanned,
                                true,
                                unreadableDirectoriesSkipped);
                        }
                        entriesScanned++;

                        if (entry is FileInfo)
                        {
                            if (seenFiles.Add(entry.FullName))
                            {
                                files.Add(entry.FullName);
                            }
                            continue;
                        }

                        if (entry is not DirectoryInfo child
                            || child.Name.StartsWith(".", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        try
                        {
                            using var childGuard = SafePathOperationGuard.OpenDirectory(
                                lease,
                                child.FullName);
                        }
                        catch (Exception exception) when (
                            exception is IOException or UnauthorizedAccessException)
                        {
                            unreadableDirectoriesSkipped++;
                            continue;
                        }

                        pending.Push(child.FullName);
                    }
                }
            }
        }

        return new SearchEnumerationResult(
            files,
            entriesScanned,
            false,
            unreadableDirectoriesSkipped);
    }

    private async ValueTask<ToolResult?> PreflightWriteFileAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var path = GetString(call.Arguments, "path");
        if (string.IsNullOrWhiteSpace(path)
            || call.Arguments["content"] is not JsonValue contentValue
            || !contentValue.TryGetValue<string>(out _))
        {
            return null;
        }

        var resolved = ResolveWritablePath(
            path,
            context,
            GetBool(call.Arguments, "cross_profile"),
            ExecutionPathAccess.Write);
        return resolved.Error is null
            ? await RequireEditApprovalAsync(
                call,
                context,
                [new FileMutationTarget(path, resolved.Path!)],
                cancellationToken)
            : null;
    }

    private async ValueTask<ToolResult?> PreflightPatchAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var crossProfile = GetBool(call.Arguments, "cross_profile");
        var mode = GetString(call.Arguments, "mode") ?? "replace";
        if (string.Equals(mode, "replace", StringComparison.Ordinal))
        {
            var path = GetString(call.Arguments, "path");
            if (string.IsNullOrWhiteSpace(path)
                || GetString(call.Arguments, "old_string") is null
                || GetString(call.Arguments, "new_string") is null)
            {
                return null;
            }

            var resolved = ResolveWritablePath(
                path,
                context,
                crossProfile,
                ExecutionPathAccess.Write);
            return resolved.Error is null
                ? await RequireEditApprovalAsync(
                    call,
                    context,
                    [new FileMutationTarget(path, resolved.Path!)],
                    cancellationToken)
                : null;
        }

        if (!string.Equals(mode, "patch", StringComparison.Ordinal))
        {
            return null;
        }

        var parsed = V4aPatchParser.Parse(GetString(call.Arguments, "patch") ?? string.Empty);
        if (!parsed.Success)
        {
            return null;
        }

        var paths = new List<FileMutationTarget>();
        foreach (var operation in parsed.Operations)
        {
            var source = ResolveWritablePath(
                operation.Path,
                context,
                crossProfile,
                SourceAccess(operation.Kind));
            if (source.Error is not null)
            {
                return null;
            }

            paths.Add(new FileMutationTarget(operation.Path, source.Path!));
            if (operation.Destination is not null)
            {
                var destination = ResolveWritablePath(
                    operation.Destination,
                    context,
                    crossProfile,
                    ExecutionPathAccess.MoveDestination);
                if (destination.Error is not null)
                {
                    return null;
                }

                paths.Add(new FileMutationTarget(operation.Destination, destination.Path!));
            }
        }

        return await RequireEditApprovalAsync(
            call,
            context,
            paths,
            cancellationToken);
    }

    private async ValueTask<ToolResult?> RequireEditApprovalAsync(
        ToolCall call,
        ToolExecutionContext context,
        IReadOnlyList<FileMutationTarget> targets,
        CancellationToken cancellationToken)
    {
        var canonicalPaths = targets
            .Select(target => target.ResolvedPath)
            .Distinct(PathComparer)
            .Order(PathComparer)
            .ToArray();
        var protectedReasons = targets
            .Select(target => _safety.GetProtectedInstructionReason(
                target.RequestedPath,
                target.ResolvedPath,
                context.WorkingDirectory))
            .Where(reason => reason is not null)
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var isProtectedInstructionWrite = protectedReasons.Length > 0;
        var requireOnce = isProtectedInstructionWrite;
        var approvalKey = isProtectedInstructionWrite
            ? "protected instruction file write:" + string.Join(
                '|',
                canonicalPaths.Select(CanonicalApprovalPath))
            : FileMutationApprovalKey(context.WorkingDirectory, canonicalPaths);
        var isWorkspaceScope = approvalKey.StartsWith(
            "file mutation workspace:",
            StringComparison.Ordinal);
        var display = canonicalPaths.Length == 1
            ? canonicalPaths[0]
            : string.Join(Environment.NewLine, canonicalPaths);
        var decision = await _approvals.RequestAsync(
            new ApprovalRequest(
                context.SessionId,
                approvalKey,
                isProtectedInstructionWrite
                    ? "Modify protected Agent instruction file(s). These files can steer future Agent behavior and require approval for this operation every time."
                    : isWorkspaceScope
                        ? "Modify files in the current workspace"
                        : "Modify files outside the current workspace",
                display,
                IsCron: context.IsCron,
                AllowPermanent: !requireOnce && !context.RequireExplicitMutationApproval,
                ToolName: call.Name,
                ToolCallId: call.Id,
                ForceOnce: requireOnce,
                OneOperationOnly: requireOnce,
                RequiresHumanConfirmation: requireOnce),
            cancellationToken);
        return decision.Approved
            ? null
            : Error(decision.Message ?? "File edit approval was denied.");
    }

    private bool IsFullHost(ToolExecutionContext context) => _approvals.IsUnrestrictedFullAccess && !context.IsCron
        && context.ExecutionProfileId == ExecutionProfile.WorkspaceWriteProfileId;

    private string AuthorizeFilePath(ToolExecutionContext context, string path, ExecutionPathAccess access, SandboxLease? lease = null)
    {
        if (lease?.IsFullAccess == true || (lease is null && IsFullHost(context)))
        {
            var resolved = Path.GetFullPath(path);
            SafetyTwinRuntime.AuthorizePath(resolved, access);
            return resolved;
        }
        return _executionBroker.NormalizeAndAuthorizePath(context.SandboxRoot, context.ExecutionProfileId, path, access);
    }

    private async ValueTask<SandboxLease> AcquireFileLeaseAsync(ToolCall call, ToolExecutionContext context,
        bool write, CancellationToken cancellationToken)
    {
        if (!IsFullHost(context))
            return _executionBroker.AcquireLease(context.SandboxRoot, context.ExecutionProfileId);

        var capabilities = ExecutionCapability.HostRead | (write ? ExecutionCapability.HostWrite : ExecutionCapability.None);
        var request = new ExecutionCapabilityRequest(context.SessionId, call.Id, call.Name,
            context.SandboxRoot, context.WorkingDirectory, capabilities, context.ExecutionProfileId);
        var decision = await _approvals.RequestAsync(new ApprovalRequest(context.SessionId,
            "full-access:file:" + call.Id, "Authorize file operation", call.Name,
            IsCron: context.IsCron, AllowPermanent: false, ToolName: call.Name, ToolCallId: call.Id,
            ForceOnce: true, CapabilityRequest: request), cancellationToken).ConfigureAwait(false);
        if (!decision.Approved || decision.CapabilityGrant is null)
            throw new UnauthorizedAccessException(decision.Message ?? "File execution authorization was unavailable.");
        try
        {
            return _executionBroker.AcquireLease(new ExecutionLeaseRequest(request.SessionId, request.ToolCallId,
                request.ToolName, request.WorkspaceRoot, request.WorkingDirectory, request.BaseProfileId,
                request.Capabilities, decision.CapabilityGrant));
        }
        finally { decision.CapabilityGrant.Revoke(); }
    }

    private sealed record FileMutationTarget(string RequestedPath, string ResolvedPath);

    private static string FileMutationApprovalKey(
        string workingDirectory,
        IReadOnlyList<string> canonicalPaths)
    {
        var workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory));
        if (canonicalPaths.Count > 0
            && canonicalPaths.All(path => IsWithinDirectory(path, workspace)))
        {
            return "file mutation workspace:" + CanonicalApprovalPath(workspace);
        }

        return "file mutation outside workspace:" + string.Join(
            '|',
            canonicalPaths.Select(CanonicalApprovalPath));
    }

    private static bool IsWithinDirectory(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative)
               && !string.Equals(relative, "..", StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string CanonicalApprovalPath(string path)
        => OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;

    private static ExecutionPathAccess SourceAccess(V4aOperationKind kind) => kind switch
    {
        V4aOperationKind.Update => ExecutionPathAccess.Read | ExecutionPathAccess.Write,
        V4aOperationKind.Delete => ExecutionPathAccess.Read | ExecutionPathAccess.Delete,
        V4aOperationKind.Move => ExecutionPathAccess.Read
                                 | ExecutionPathAccess.Delete
                                 | ExecutionPathAccess.MoveSource,
        _ => ExecutionPathAccess.Write,
    };

    private (string? Path, string? Error) ResolveWritablePath(
        string originalPath,
        ToolExecutionContext context,
        bool crossProfile,
        ExecutionPathAccess access)
    {
        try
        {
            var resolved = _safety.ResolvePath(originalPath, context.WorkingDirectory);
            var hardError = _safety.GetWriteBlockError(originalPath, resolved);
            if (hardError is not null)
            {
                return (null, hardError);
            }

            var softError = _safety.GetSoftWriteGuardError(originalPath, resolved, crossProfile);
            if (softError is not null)
            {
                return (null, softError);
            }

            if (access.HasFlag(ExecutionPathAccess.Write))
            {
                access |= ExecutionPathAccess.Read;
            }
            resolved = AuthorizeFilePath(context, resolved, access);
            return (resolved, null);
        }
        catch (Exception exception) when (IsExpectedFileException(exception))
        {
            return (null, $"Invalid file path: {SafeExceptionMessage(exception)}");
        }
    }

    private static async Task<AtomicWriteResult> WriteAtomicAsync(
        SandboxLease lease,
        string path,
        string content,
        CancellationToken cancellationToken)
    {
        var parent = Path.GetDirectoryName(path)
            ?? throw new IOException("The secured target has no parent directory.");
        using var parentGuard = SafePathOperationGuard.OpenDirectory(
            lease,
            parent,
            write: true,
            create: true);
        using var existingGuard = SafePathOperationGuard.TryOpenExistingFile(
            lease,
            path,
            FileAccess.Read);
        var temporary = Path.Combine(parent, $".llatia-tmp.{Guid.NewGuid():N}");
        using var temporaryGuard = SafePathOperationGuard.CreateNewFileForUpdate(
            lease,
            temporary);
        try
        {
            var write = await WriteGuardedAsync(
                temporaryGuard,
                content,
                cancellationToken,
                existingGuard);
            existingGuard?.Dispose();
            temporaryGuard.ReplaceFileTo(path);
            return write with
            {
                DirectoriesCreated = parentGuard.DirectoriesCreated > 0
                                     || write.DirectoriesCreated,
            };
        }
        catch
        {
            try
            {
                temporaryGuard.DeleteFile();
            }
            catch
            {
            }
            throw;
        }
    }

    private static async Task<AtomicWriteResult> WriteGuardedAsync(
        SafePathOperationGuard guard,
        string content,
        CancellationToken cancellationToken,
        SafePathOperationGuard? formattingSource = null)
    {
        var preserveBom = content.StartsWith('\uFEFF');
        var normalizedContent = preserveBom ? content[1..] : content;
        var source = formattingSource ?? guard;
        if (!source.WasCreated && source.Length > 0)
        {
            var sample = new byte[4096];
            source.Stream.Position = 0;
            var read = await source.Stream.ReadAsync(sample, cancellationToken);
            var existingHasBom = read >= 3
                && sample[0] == 0xEF
                && sample[1] == 0xBB
                && sample[2] == 0xBF;
            preserveBom |= existingHasBom;
            if (ContainsCrLf(sample, read))
            {
                normalizedContent = NormalizeLineEndings(normalizedContent, "\r\n");
            }
        }

        var encoding = new UTF8Encoding(
            encoderShouldEmitUTF8Identifier: preserveBom,
            throwOnInvalidBytes: true);
        var bytes = encoding.GetBytes(normalizedContent);
        guard.Stream.Position = 0;
        guard.Stream.SetLength(0);
        await guard.Stream.WriteAsync(bytes, cancellationToken);
        await guard.Stream.FlushAsync(cancellationToken);
        guard.Stream.Flush(flushToDisk: true);
        return new AtomicWriteResult(guard.Stream.Length, guard.DirectoriesCreated > 0);
    }

    private static bool ContainsCrLf(ReadOnlySpan<byte> bytes, int length)
    {
        for (var index = 1; index < length; index++)
        {
            if (bytes[index - 1] == (byte)'\r' && bytes[index] == (byte)'\n')
            {
                return true;
            }
        }

        return false;
    }

    private static string? ValidateStructuredContent(string path, string content)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        try
        {
            switch (extension)
            {
                case ".json":
                    using (JsonDocument.Parse(content))
                    {
                    }

                    break;
                case ".yaml":
                case ".yml":
                    _ = new DeserializerBuilder().Build().Deserialize<object>(content);
                    break;
            }
        }
        catch (Exception exception) when (
            exception is JsonException or YamlDotNet.Core.YamlException)
        {
            return $"Refusing to write '{path}': candidate content fails {extension} syntax validation. The file was not created or modified.";
        }

        return null;
    }

    private static async Task<string> ReadAllTextStrictAsync(
        SandboxLease lease,
        string path,
        CancellationToken cancellationToken)
    {
        using var guard = SafePathOperationGuard.OpenExistingFile(
            lease,
            path,
            FileAccess.Read);
        return await ReadAllTextStrictAsync(guard, cancellationToken);
    }

    private static async Task<string> ReadAllTextStrictAsync(
        SafePathOperationGuard guard,
        CancellationToken cancellationToken)
    {
        guard.Stream.Position = 0;
        using var reader = new StreamReader(
            guard.Stream,
            StrictUtf8,
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 4096,
            leaveOpen: true);
        var text = await reader.ReadToEndAsync(cancellationToken);
        return text.StartsWith('\uFEFF') ? text[1..] : text;
    }

    private static async Task<bool> IsLikelyBinaryAsync(
        SafePathOperationGuard guard,
        CancellationToken cancellationToken) =>
        (await ProbeBinaryAsync(guard, cancellationToken)).IsBinary;

    private static async Task<BinaryProbe> ProbeBinaryAsync(
        SafePathOperationGuard guard,
        CancellationToken cancellationToken,
        bool recognizeUtf16Text = false)
    {
        var sample = new byte[1000];
        guard.Stream.Position = 0;
        var read = await guard.Stream.ReadAsync(sample, cancellationToken);
        guard.Stream.Position = 0;
        if (read == 0)
        {
            return BinaryProbe.Text;
        }

        var bytes = sample.AsSpan(0, read);
        var kind = IdentifyBinaryKind(bytes);
        if (kind is null
            && recognizeUtf16Text
            && DetectUtf16Text(bytes, guard.Length) is { } textEncoding)
        {
            return new BinaryProbe(false, string.Empty, textEncoding);
        }
        var nonPrintable = 0;
        for (var index = 0; index < read; index++)
        {
            if (sample[index] < 32 && sample[index] is not (9 or 10 or 13))
            {
                nonPrintable++;
            }
        }

        var isBinary = kind is not null || (double)nonPrintable / read > .30;
        return isBinary
            ? new BinaryProbe(true, kind ?? "unknown binary data")
            : BinaryProbe.Text;
    }

    private static TextEncodingProbe? DetectUtf16Text(
        ReadOnlySpan<byte> sample,
        long fileLength)
    {
        if (fileLength < 2 || (fileLength & 1) != 0 || sample.Length < 2)
        {
            return null;
        }

        if (sample.Length >= 4
            && (sample[0] == 0xFF && sample[1] == 0xFE && sample[2] == 0x00 && sample[3] == 0x00
                || sample[0] == 0x00 && sample[1] == 0x00 && sample[2] == 0xFE && sample[3] == 0xFF))
        {
            return null;
        }
        if (sample[0] == 0xFF && sample[1] == 0xFE)
        {
            return Utf16LittleEndian;
        }
        if (sample[0] == 0xFE && sample[1] == 0xFF)
        {
            return Utf16BigEndian;
        }

        var evenZeroes = 0;
        var oddZeroes = 0;
        for (var index = 0; index < sample.Length; index++)
        {
            if (sample[index] != 0)
            {
                continue;
            }

            if ((index & 1) == 0)
            {
                evenZeroes++;
            }
            else
            {
                oddZeroes++;
            }
        }

        if (evenZeroes == 0 && oddZeroes >= 2)
        {
            return Utf16LittleEndian;
        }
        if (oddZeroes == 0 && evenZeroes >= 2)
        {
            return Utf16BigEndian;
        }
        return null;
    }

    private static string? IdentifyBinaryKind(ReadOnlySpan<byte> sample)
    {
        if (sample.StartsWith(PngSignature)) return "PNG image data";
        if (sample.StartsWith(JpegSignature)) return "JPEG image data";
        if (sample.StartsWith("GIF87a"u8) || sample.StartsWith("GIF89a"u8)) return "GIF image data";
        if (sample.StartsWith("%PDF-"u8)) return "PDF document";
        if (sample.StartsWith("PK\x03\x04"u8)) return "ZIP archive (also used by docx/xlsx/jar/apk)";
        if (sample.StartsWith("PK\x05\x06"u8)) return "empty ZIP archive";
        if (sample.StartsWith("\x1f\x8b"u8)) return "gzip compressed data";
        if (sample.StartsWith("BZh"u8)) return "bzip2 compressed data";
        if (sample.StartsWith(XzSignature)) return "xz compressed data";
        if (sample.StartsWith(SevenZipSignature)) return "7-Zip archive";
        if (sample.StartsWith("\x7fELF"u8)) return "ELF executable";
        if (sample.StartsWith("MZ"u8)) return "Windows PE executable";
        if (sample.StartsWith(MachO64Signature)) return "Mach-O executable";
        if (sample.StartsWith(MachOFatSignature)) return "Mach-O universal binary or Java class";
        if (sample.StartsWith("SQLite format 3\0"u8)) return "SQLite database";
        if (sample.StartsWith("OggS"u8)) return "Ogg media container";
        if (sample.StartsWith("fLaC"u8)) return "FLAC audio";
        if (sample.StartsWith("ID3"u8)) return "MP3 audio";
        if (sample.StartsWith("BM"u8)) return "BMP image data";
        if (sample.StartsWith("II*\0"u8) || sample.StartsWith("MM\0*"u8)) return "TIFF image data";
        if (sample.Length >= 12 && sample[4..8].SequenceEqual("ftyp"u8)) return "MP4/MOV media container";
        if (sample.StartsWith("RIFF"u8))
        {
            if (sample.Length >= 12 && sample[8..12].SequenceEqual("WEBP"u8)) return "WebP image data";
            if (sample.Length >= 12 && sample[8..12].SequenceEqual("WAVE"u8)) return "WAV audio";
            if (sample.Length >= 12 && sample[8..12].SequenceEqual("AVI "u8)) return "AVI video";
            return "RIFF media container";
        }
        return null;
    }

    private static string FormatFileSize(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (1024d * 1024d):0.0} MB",
        >= 1024 => $"{bytes / 1024d:0.0} KB",
        _ => $"{bytes} bytes",
    };

    private static bool SecurePathExists(SandboxLease lease, string path)
    {
        if (SafePathOperationGuard.TryOpenDirectory(lease, path) is { } directoryGuard)
        {
            directoryGuard.Dispose();
            return true;
        }
        if (SafePathOperationGuard.TryOpenExistingFile(
                lease,
                path,
                FileAccess.Read) is { } fileGuard)
        {
            fileGuard.Dispose();
            return true;
        }
        return false;
    }

    private static string? TryResolveUnicodeEquivalentPath(
        SandboxLease lease,
        string resolvedPath)
    {
        var directory = Path.GetDirectoryName(resolvedPath);
        var requestedName = Path.GetFileName(resolvedPath);
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(requestedName))
        {
            return null;
        }

        try
        {
            using var directoryGuard = SafePathOperationGuard.OpenDirectory(lease, directory);
            var target = CanonicalizeVisualFileName(requestedName);
            var matches = Directory.EnumerateFileSystemEntries(directory)
                .Take(MaxMissingFileSuggestionEntries)
                .Where(File.Exists)
                .Where(candidate => string.Equals(
                    CanonicalizeVisualFileName(Path.GetFileName(candidate)),
                    target,
                    StringComparison.Ordinal))
                .Take(2)
                .ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }
        catch (Exception exception) when (IsExpectedFileException(exception))
        {
            return null;
        }
    }

    private static string CanonicalizeVisualFileName(string value) => value
        .Normalize(NormalizationForm.FormC)
        .Replace('\u202F', ' ')
        .Replace('\u00A0', ' ')
        .Replace('\u2018', '\'')
        .Replace('\u2019', '\'');

    private ToolResult MissingFile(
        SandboxLease lease,
        string originalPath,
        string resolvedPath)
    {
        var payload = new JsonObject
        {
            ["error"] = $"File not found: {originalPath}",
        };
        var directory = Path.GetDirectoryName(resolvedPath);
        var requestedName = Path.GetFileName(resolvedPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            try
            {
                using var directoryGuard = SafePathOperationGuard.OpenDirectory(
                    lease,
                    directory);
                var suggestions = Directory.EnumerateFileSystemEntries(directory)
                    .Take(MaxMissingFileSuggestionEntries)
                    .Select(candidate => (Path: candidate, Score: FileNameScore(
                        requestedName,
                        Path.GetFileName(candidate))))
                    .Where(candidate => candidate.Score > 0)
                    .OrderByDescending(candidate => candidate.Score)
                    .Take(5)
                    .Select(candidate => candidate.Path)
                    .ToArray();
                if (suggestions.Length > 0)
                {
                    payload["similar_files"] = ToJsonArray(suggestions);
                }
            }
            catch (Exception exception) when (IsExpectedFileException(exception))
            {
            }
        }
        return new ToolResult(payload.ToJsonString(), IsError: true);
    }

    private static int FileNameScore(string requested, string candidate)
    {
        if (string.Equals(requested, candidate, StringComparison.OrdinalIgnoreCase))
        {
            return 100;
        }

        if (string.Equals(
            Path.GetFileNameWithoutExtension(requested),
            Path.GetFileNameWithoutExtension(candidate),
            StringComparison.OrdinalIgnoreCase))
        {
            return 90;
        }

        if (candidate.StartsWith(requested, StringComparison.OrdinalIgnoreCase)
            || requested.StartsWith(candidate, StringComparison.OrdinalIgnoreCase))
        {
            return 70;
        }

        if (candidate.Contains(requested, StringComparison.OrdinalIgnoreCase))
        {
            return 60;
        }

        if (requested.Contains(candidate, StringComparison.OrdinalIgnoreCase)
            && candidate.Length > 2)
        {
            return 40;
        }

        var left = CanonicalizeVisualFileName(requested).ToUpperInvariant();
        var right = CanonicalizeVisualFileName(candidate).ToUpperInvariant();
        var longest = Math.Max(left.Length, right.Length);
        return longest > 0 && LevenshteinDistance(left, right) <= Math.Max(1, longest / 5)
            ? 50
            : 0;
    }

    private static int LevenshteinDistance(string left, string right)
    {
        if (left.Length > right.Length)
        {
            (left, right) = (right, left);
        }

        var previous = new int[left.Length + 1];
        var current = new int[left.Length + 1];
        for (var index = 0; index <= left.Length; index++)
        {
            previous[index] = index;
        }

        for (var rightIndex = 1; rightIndex <= right.Length; rightIndex++)
        {
            current[0] = rightIndex;
            for (var leftIndex = 1; leftIndex <= left.Length; leftIndex++)
            {
                var substitution = previous[leftIndex - 1]
                                   + (left[leftIndex - 1] == right[rightIndex - 1] ? 0 : 1);
                current[leftIndex] = Math.Min(
                    Math.Min(previous[leftIndex] + 1, current[leftIndex - 1] + 1),
                    substitution);
            }
            (previous, current) = (current, previous);
        }

        return previous[left.Length];
    }

    private static string UnifiedDiff(string before, string after, string path)
    {
        var normalizedBefore = NormalizeLineEndings(before, "\n");
        var normalizedAfter = NormalizeLineEndings(after, "\n");
        if (string.Equals(normalizedBefore, normalizedAfter, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        var oldLines = SplitDiffLines(normalizedBefore);
        var newLines = SplitDiffLines(normalizedAfter);
        var commonPrefix = 0;
        while (commonPrefix < oldLines.Length
               && commonPrefix < newLines.Length
               && string.Equals(
                   oldLines[commonPrefix],
                   newLines[commonPrefix],
                   StringComparison.Ordinal))
        {
            commonPrefix++;
        }

        var commonSuffix = 0;
        while (commonSuffix < oldLines.Length - commonPrefix
               && commonSuffix < newLines.Length - commonPrefix
               && string.Equals(
                   oldLines[^(commonSuffix + 1)],
                   newLines[^(commonSuffix + 1)],
                   StringComparison.Ordinal))
        {
            commonSuffix++;
        }

        const int contextLines = 3;
        var oldChangedEnd = oldLines.Length - commonSuffix;
        var newChangedEnd = newLines.Length - commonSuffix;
        var oldHunkStart = Math.Max(0, commonPrefix - contextLines);
        var newHunkStart = Math.Max(0, commonPrefix - contextLines);
        var suffixContext = Math.Min(contextLines, commonSuffix);
        var oldHunkEnd = oldChangedEnd + suffixContext;
        var newHunkEnd = newChangedEnd + suffixContext;
        var output = new StringBuilder();
        output.AppendLine($"--- a/{path}");
        output.AppendLine($"+++ b/{path}");
        output.AppendLine(
            $"@@ -{DiffStart(oldHunkStart, oldHunkEnd - oldHunkStart)},{oldHunkEnd - oldHunkStart} "
            + $"+{DiffStart(newHunkStart, newHunkEnd - newHunkStart)},{newHunkEnd - newHunkStart} @@");
        for (var index = oldHunkStart; index < commonPrefix; index++)
        {
            output.Append(' ').AppendLine(oldLines[index]);
        }

        for (var index = commonPrefix; index < oldChangedEnd; index++)
        {
            output.Append('-').AppendLine(oldLines[index]);
        }

        for (var index = commonPrefix; index < newChangedEnd; index++)
        {
            output.Append('+').AppendLine(newLines[index]);
        }

        for (var index = 0; index < suffixContext; index++)
        {
            output.Append(' ').AppendLine(oldLines[oldChangedEnd + index]);
        }

        return output.ToString();
    }

    private static string[] SplitDiffLines(string value)
    {
        if (value.Length == 0)
        {
            return [];
        }

        var lines = value.Split('\n');
        return lines.Length > 0 && lines[^1].Length == 0
            ? lines[..^1]
            : lines;
    }

    private static int DiffStart(int zeroBasedStart, int count)
        => count == 0 ? zeroBasedStart : zeroBasedStart + 1;

    private static string NormalizeLineEndings(string value, string target)
    {
        var normalized = value.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        return target == "\r\n"
            ? normalized.Replace("\n", "\r\n", StringComparison.Ordinal)
            : normalized;
    }

    private static bool EquivalentLineEndings(string left, string right) =>
        string.Equals(
            NormalizeLineEndings(left.TrimStart('\uFEFF'), "\n"),
            NormalizeLineEndings(right.TrimStart('\uFEFF'), "\n"),
            StringComparison.Ordinal);

    private static bool LooksLikeLineNumberedReadOutput(string content)
    {
        var lines = content.Split('\n');
        if (lines.Length < 2)
        {
            return false;
        }

        var inspected = lines.Where(line => line.Length > 0).Take(20).ToArray();
        return inspected.Length >= 2
            && inspected.Count(line => ReadGutterRegex().IsMatch(line)) * 4 >= inspected.Length * 3;
    }

    [GeneratedRegex("^\\d{1,9}\\|", RegexOptions.CultureInvariant)]
    private static partial Regex ReadGutterRegex();

    private static bool PatternContainsRegexNewline(string pattern)
    {
        if (pattern.Contains('\n'))
        {
            return true;
        }

        for (var index = 0; index + 1 < pattern.Length; index++)
        {
            if (pattern[index] != '\\' || pattern[index + 1] != 'n')
            {
                continue;
            }

            var slashes = 1;
            for (var cursor = index - 1; cursor >= 0 && pattern[cursor] == '\\'; cursor--)
            {
                slashes++;
            }

            if (slashes % 2 == 1)
            {
                return true;
            }
        }

        return false;
    }

    private static void AddMatches(JsonObject payload, IReadOnlyList<SearchMatch> matches)
    {
        if (matches.Count >= 5)
        {
            payload["matches_format"] = "path-grouped: each path, then indented '<line>: <content>' rows";
            var output = new StringBuilder();
            string? currentPath = null;
            foreach (var match in matches)
            {
                if (currentPath is null || !PathComparer.Equals(match.Path, currentPath))
                {
                    if (output.Length > 0)
                    {
                        output.AppendLine();
                    }

                    output.Append(match.Path);
                    currentPath = match.Path;
                }

                output.AppendLine().Append("  ").Append(match.Line).Append(": ").Append(match.Content.TrimEnd());
            }

            payload["matches_text"] = output.ToString();
            return;
        }

        var array = new JsonArray();
        foreach (var match in matches)
        {
            array.Add(new JsonObject
            {
                ["path"] = match.Path,
                ["line"] = match.Line,
                ["content"] = match.Content,
            });
        }

        payload["matches"] = array;
    }

    private static void AddArrayIfAny(JsonObject payload, string name, IReadOnlyList<string> values)
    {
        if (values.Count > 0)
        {
            payload[name] = ToJsonArray(values);
        }
    }

    private static JsonArray ToJsonArray(IEnumerable<string> values)
    {
        var result = new JsonArray();
        foreach (var value in values)
        {
            result.Add(value);
        }

        return result;
    }

    private ExecutionReceipt RecordMutationReceipt(
        SandboxLease lease,
        string operation,
        string? targetPath,
        bool succeeded,
        string? detail = null,
        ExecutionTerminationReason? reason = null)
    {
        var receipt = ExecutionReceipt.ForOperation(
            lease,
            operation,
            targetPath,
            succeeded,
            detail) with
        {
            RequiredCapabilities = ExecutionCapability.WorkspaceWrite,
            Reason = reason ?? (succeeded
                ? ExecutionTerminationReason.Completed
                : ExecutionTerminationReason.Failed),
        };
        return _executionBroker.RecordReceipt(receipt);
    }

    private ExecutionReceipt RecordFileReceipt(
        SandboxLease lease,
        string operation,
        string? targetPath,
        bool succeeded,
        string? detail = null,
        ExecutionCapability requiredCapability = ExecutionCapability.WorkspaceRead,
        ExecutionTerminationReason? reason = null)
    {
        if (requiredCapability == ExecutionCapability.WorkspaceRead
            && !string.IsNullOrWhiteSpace(targetPath)
            && !IsWithinDirectory(targetPath, lease.WorkspaceRoot))
        {
            requiredCapability = ExecutionCapability.HostRead;
        }
        var receipt = ExecutionReceipt.ForOperation(
            lease,
            operation,
            targetPath,
            succeeded,
            detail) with
        {
            RequiredCapabilities = requiredCapability,
            Reason = reason ?? (succeeded
                ? ExecutionTerminationReason.Completed
                : ExecutionTerminationReason.Failed),
        };
        return _executionBroker.RecordReceipt(receipt);
    }

    private static JsonObject ReceiptPayload(ExecutionReceipt receipt) => new()
    {
        ["receipt_id"] = receipt.ReceiptId,
        ["profile_id"] = receipt.ProfileId,
        ["operation"] = receipt.Operation,
        ["backend"] = receipt.Backend.ToString(),
        ["target_path"] = receipt.TargetPath,
        ["succeeded"] = receipt.Succeeded,
    };

    private static JsonArray ReceiptPayloads(IEnumerable<ExecutionReceipt> receipts)
    {
        var result = new JsonArray();
        foreach (var receipt in receipts)
        {
            result.Add(ReceiptPayload(receipt));
        }

        return result;
    }

    private ToolResult Success(JsonObject payload, string? inlineDiff = null)
    {
        if (string.IsNullOrWhiteSpace(inlineDiff)
            && payload["diff"] is JsonValue diffValue
            && diffValue.TryGetValue<string>(out var payloadDiff))
        {
            inlineDiff = payloadDiff;
        }

        if (payload["diff"] is JsonValue modelDiffValue
            && modelDiffValue.TryGetValue<string>(out var modelDiff)
            && modelDiff.Length > _options.ReadResultCharacters / 2)
        {
            var originalCharacters = modelDiff.Length;
            var maximumModelDiffCharacters = Math.Max(
                1_000,
                _options.ReadResultCharacters / 2);
            payload["diff"] = modelDiff[..maximumModelDiffCharacters]
                              + Environment.NewLine
                              + "[… diff truncated; inspect the changed files for the complete result …]";
            payload["diff_truncated"] = true;
            payload["diff_original_characters"] = originalCharacters;
        }

        JsonObject? eventPayload = null;
        if (!string.IsNullOrWhiteSpace(inlineDiff))
        {
            var maximumInlineDiffCharacters = _options.ReadResultCharacters;
            var bounded = inlineDiff.Length <= maximumInlineDiffCharacters
                ? inlineDiff
                : inlineDiff[..maximumInlineDiffCharacters]
                  + Environment.NewLine
                  + "[… inline diff preview truncated …]";
            eventPayload = new JsonObject { ["inline_diff"] = bounded };
        }

        return new ToolResult(payload.ToJsonString(), EventPayload: eventPayload);
    }

    private static ToolResult Error(string message)
    {
        return new ToolResult(
            new JsonObject
            {
                ["error"] = LLATIA.Trust.SecretRedactor.Redact(message),
            }.ToJsonString(),
            IsError: true);
    }

    private static string? GetString(JsonObject arguments, string name)
    {
        return arguments.TryGetPropertyValue(name, out var node)
            && node is JsonValue value
            && value.TryGetValue<string>(out var result)
                ? result
                : null;
    }

    private static int GetInt(JsonObject arguments, string name, int fallback)
    {
        if (!arguments.TryGetPropertyValue(name, out var node) || node is not JsonValue value)
        {
            return fallback;
        }

        if (value.TryGetValue<int>(out var integer))
        {
            return integer;
        }

        if (value.TryGetValue<long>(out var longValue))
        {
            return longValue is > int.MaxValue or < int.MinValue ? fallback : (int)longValue;
        }

        return value.TryGetValue<string>(out var text) && int.TryParse(text, out integer)
            ? integer
            : fallback;
    }

    private static bool GetBool(JsonObject arguments, string name)
    {
        if (!arguments.TryGetPropertyValue(name, out var node) || node is not JsonValue value)
        {
            return false;
        }

        return value.TryGetValue<bool>(out var result) && result;
    }

    private static bool IsExpectedFileException(Exception exception)
    {
        return exception is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException
            or InvalidOperationException;
    }

    private static string SafeExceptionMessage(Exception exception)
    {
        var message = exception.Message
            .Replace("```", "'''", StringComparison.Ordinal)
            .Replace("<tool_response>", "[tool_response]", StringComparison.OrdinalIgnoreCase)
            .Replace("</tool_response>", "[/tool_response]", StringComparison.OrdinalIgnoreCase);
        return message.Length <= 500 ? message : message[..500];
    }

    private static string SafeFileFailureDetail(Exception exception) => exception switch
    {
        UnauthorizedAccessException => "Access was denied by the secured path boundary.",
        FileNotFoundException => "The requested file no longer exists.",
        DirectoryNotFoundException => "A required directory no longer exists.",
        IOException => "The secured file operation could not be completed.",
        _ => SafeExceptionMessage(exception),
    };

    private sealed record TextEncodingProbe(Encoding Encoding, string Name);

    private sealed record BinaryProbe(
        bool IsBinary,
        string Kind,
        TextEncodingProbe? TextEncoding = null)
    {
        public static BinaryProbe Text { get; } = new(false, string.Empty);
    }

    private ToolResult NeedsOcrResult(
        DocumentNeedsOcrException exception,
        long fileSize,
        ExecutionReceipt receipt)
    {
        var pageDescription = DescribePageRanges(exception.Pages);
        var hint =
            "If the missing pages matter, use skills_list to check for a document/OCR workflow. "
            + "Otherwise render only those pages with an installed local PDF renderer, then inspect "
            + "the images with vision_analyze.";
        var payload = new JsonObject
        {
            ["content"] =
                $"[NEEDS OCR: PDF pages {pageDescription} have no extractable text layer; "
                + $"their content is missing. {hint}]",
            ["total_lines"] = 0,
            ["file_size"] = fileSize,
            ["truncated"] = false,
            ["extracted_document"] = true,
            ["document_format"] = "pdf",
            ["code"] = "needs_ocr",
            ["needs_ocr"] = true,
            ["coverage_warning"] = true,
            ["total_pages"] = exception.TotalPages,
            ["hint"] = hint,
            ["execution_receipt"] = ReceiptPayload(receipt),
        };
        AddPageRangeMetadata(payload, "needs_ocr", exception.Pages);
        return Success(payload);
    }

    private static void AddPageRangeMetadata(
        JsonObject payload,
        string prefix,
        IReadOnlyList<int> pages)
    {
        var ranges = GroupPageRanges(pages);
        var rangePayload = new JsonArray();
        foreach (var (start, end) in ranges.Take(20))
        {
            rangePayload.Add(new JsonObject
            {
                ["start"] = start,
                ["end"] = end,
            });
        }

        payload[$"{prefix}_page_count"] = pages.Count;
        payload[$"{prefix}_page_ranges"] = rangePayload;
        if (ranges.Count > rangePayload.Count)
        {
            payload[$"{prefix}_page_ranges_truncated"] = true;
        }
    }

    private static string DescribePageRanges(IReadOnlyList<int> pages)
    {
        var ranges = GroupPageRanges(pages);
        var description = string.Join(
            ", ",
            ranges.Take(20).Select(range => range.Start == range.End
                ? range.Start.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : $"{range.Start}-{range.End}"));
        return ranges.Count > 20 ? description + ", ..." : description;
    }

    private static List<(int Start, int End)> GroupPageRanges(IReadOnlyList<int> pages)
    {
        var ranges = new List<(int Start, int End)>();
        foreach (var page in pages.Order().Distinct())
        {
            if (ranges.Count > 0 && page == ranges[^1].End + 1)
            {
                ranges[^1] = (ranges[^1].Start, page);
            }
            else
            {
                ranges.Add((page, page));
            }
        }
        return ranges;
    }

    private JsonObject ReadFileSchema()
    {
        return Schema(
            (_options.IncludeReadLineNumbers ? "Read text with line numbers and pagination" : "Read plain text with pagination; content contains file text with no line-number prefixes") + " from text files and supported documents (.ipynb, .docx, .xlsx, .pptx, and text-layer PDF). Use offset/limit for large files; other binary files are rejected.",
            new JsonObject
            {
                ["path"] = StringProperty("Path to the file to read (absolute, relative, or ~/path)"),
                ["offset"] = IntegerProperty("Line number to start reading from (1-indexed, default: 1)", DefaultReadOffset, minimum: 1),
                ["limit"] = IntegerProperty($"Maximum lines to read (default: 500, max: {_options.MaxReadLines})", DefaultReadLimit, maximum: _options.MaxReadLines),
            },
            ["path"]);
    }

    private static JsonObject WriteFileSchema()
    {
        return Schema(
            "Write content to a file, completely replacing existing content. Creates parent directories and overwrites atomically. Use patch for targeted edits.",
            new JsonObject
            {
                ["path"] = StringProperty("Path to create or overwrite"),
                ["content"] = StringProperty("Complete content to write"),
                ["cross_profile"] = BooleanProperty("Bypass the cross-profile soft guard only after explicit user direction", false),
            },
            ["path", "content"]);
    }

    private static JsonObject PatchSchema()
    {
        return Schema(
            "Targeted file edits using a nine-strategy fuzzy matcher. replace mode requires path, old_string and new_string; patch mode applies a V4A multi-file patch.",
            new JsonObject
            {
                ["mode"] = EnumProperty("Edit mode", ["replace", "patch"], "replace"),
                ["path"] = StringProperty("Required for replace mode"),
                ["old_string"] = StringProperty("Existing text to locate uniquely"),
                ["new_string"] = StringProperty("Replacement text; empty deletes the match"),
                ["replace_all"] = BooleanProperty("Replace all occurrences", false),
                ["patch"] = StringProperty("V4A patch envelope for patch mode"),
                ["cross_profile"] = BooleanProperty("Bypass the cross-profile soft guard only after explicit user direction", false),
            },
            ["mode"]);
    }

    private static JsonObject SearchFilesSchema()
    {
        return Schema(
            "Search file contents with a line-oriented regex, or find files by glob name. Supports pagination and content/files_only/count output.",
            new JsonObject
            {
                ["pattern"] = StringProperty("Regex for content search or glob for file search"),
                ["target"] = EnumProperty("Search target", ["content", "files"], "content"),
                ["path"] = StringProperty("Directory or file to search", "."),
                ["file_glob"] = StringProperty("Optional filename glob filter for content search"),
                ["limit"] = IntegerProperty($"Maximum results (max: {MaxSearchLimit})", DefaultSearchLimit, minimum: 1, maximum: MaxSearchLimit),
                ["offset"] = IntegerProperty($"Number of results to skip (max: {MaxSearchResultWindow})", DefaultSearchOffset, minimum: 0, maximum: MaxSearchResultWindow),
                ["output_mode"] = EnumProperty("Content-search output", ["content", "files_only", "count"], "content"),
                ["context"] = IntegerProperty($"Context lines before and after a match (max: {MaxSearchContextLines})", 0, minimum: 0, maximum: MaxSearchContextLines),
            },
            ["pattern"]);
    }

    private static JsonObject Schema(
        string description,
        JsonObject properties,
        IEnumerable<string> required)
    {
        var requiredArray = new JsonArray();
        foreach (var name in required)
        {
            requiredArray.Add(name);
        }

        return new JsonObject
        {
            ["description"] = description,
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = requiredArray,
            },
        };
    }

    private static JsonObject StringProperty(string description, string? defaultValue = null)
    {
        var property = new JsonObject
        {
            ["type"] = "string",
            ["description"] = description,
        };
        if (defaultValue is not null)
        {
            property["default"] = defaultValue;
        }

        return property;
    }

    private static JsonObject IntegerProperty(
        string description,
        int defaultValue,
        int? minimum = null,
        int? maximum = null)
    {
        var property = new JsonObject
        {
            ["type"] = "integer",
            ["description"] = description,
            ["default"] = defaultValue,
        };
        if (minimum is not null)
        {
            property["minimum"] = minimum.Value;
        }

        if (maximum is not null)
        {
            property["maximum"] = maximum.Value;
        }

        return property;
    }

    private static JsonObject BooleanProperty(string description, bool defaultValue) =>
        new()
        {
            ["type"] = "boolean",
            ["description"] = description,
            ["default"] = defaultValue,
        };

    private static JsonObject EnumProperty(
        string description,
        IEnumerable<string> choices,
        string defaultValue)
    {
        return new JsonObject
        {
            ["type"] = "string",
            ["description"] = description,
            ["enum"] = ToJsonArray(choices),
            ["default"] = defaultValue,
        };
    }

    private sealed record AtomicWriteResult(long BytesWritten, bool DirectoriesCreated);

    private sealed record SearchMatch(string Path, int Line, string Content);

    private sealed record SearchLine(int Line, string Content);

    private sealed record SearchFileCandidate(string Path, DateTime LastWriteTimeUtc);

    private sealed record SearchPathCandidate(string Input, string Resolved, bool Exists);

    private sealed record SearchEnumerationResult(
        IReadOnlyList<string> Files,
        int EntriesScanned,
        bool Truncated,
        int UnreadableDirectoriesSkipped);

    private sealed record ResolvedV4aOperation(
        V4aOperation Operation,
        string Path,
        string? Destination);

    private sealed record ValidatedV4aOperation(
        ResolvedV4aOperation Resolved,
        string? Before,
        string? After,
        bool NoChange = false);
}
