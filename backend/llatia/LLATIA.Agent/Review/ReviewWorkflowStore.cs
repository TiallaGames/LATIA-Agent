using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LLATIA.Agent.Review;

public sealed class ReviewWorkflowStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly string _directory;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ReviewWorkflowStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(_directory);
    }

    public async Task<ReviewWorkflowState> LoadAsync(
        string worktreeId,
        CancellationToken cancellationToken = default)
    {
        ValidateWorktreeId(worktreeId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await LoadUnsafeAsync(worktreeId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<ReviewWorkflowState> AddCommentAsync(
        string worktreeId,
        ReviewInlineComment comment,
        CancellationToken cancellationToken = default)
        => MutateAsync(
            worktreeId,
            state => state with
            {
                Comments = state.Comments
                    .Where(item => !string.Equals(item.Id, comment.Id, StringComparison.Ordinal))
                    .Append(comment)
                    .OrderBy(item => item.CreatedUtc)
                    .ToArray(),
            },
            cancellationToken);

    public Task<ReviewWorkflowState> UpdateSuggestionAsync(
        string worktreeId,
        string commentId,
        ReviewSuggestionState suggestionState,
        CancellationToken cancellationToken = default)
        => MutateAsync(
            worktreeId,
            state => state with
            {
                Comments = state.Comments.Select(comment =>
                        string.Equals(comment.Id, commentId, StringComparison.Ordinal)
                            ? comment with
                            {
                                SuggestionState = suggestionState,
                                UpdatedUtc = DateTimeOffset.UtcNow,
                            }
                            : comment)
                    .ToArray(),
            },
            cancellationToken);

    public Task<ReviewWorkflowState> SaveValidationPlanAsync(
        string worktreeId,
        ReviewValidationPlan plan,
        CancellationToken cancellationToken = default)
        => MutateAsync(
            worktreeId,
            state => state with { ValidationPlan = plan },
            cancellationToken);

    public Task<ReviewWorkflowState> SaveValidationResultAsync(
        string worktreeId,
        ReviewValidationResult result,
        CancellationToken cancellationToken = default)
        => MutateAsync(
            worktreeId,
            state => state with
            {
                ValidationResults = state.ValidationResults
                    .Where(item => !string.Equals(item.Id, result.Id, StringComparison.Ordinal))
                    .Append(result)
                    .OrderByDescending(item => item.StartedUtc)
                    .Take(200)
                    .ToArray(),
            },
            cancellationToken);

    public Task<ReviewWorkflowState> SaveChangeSummaryAsync(
        string worktreeId,
        StructuredChangeSummary summary,
        CancellationToken cancellationToken = default)
        => MutateAsync(
            worktreeId,
            state => state with { ChangeSummary = summary },
            cancellationToken);

    public Task<ReviewWorkflowState> SaveCheckpointAsync(
        string worktreeId,
        ReviewCheckpoint checkpoint,
        CancellationToken cancellationToken = default)
        => MutateAsync(
            worktreeId,
            state => state with { Checkpoint = checkpoint },
            cancellationToken);

    public async Task<bool> HasValidCheckpointAsync(
        string worktreeId,
        string fingerprint,
        CancellationToken cancellationToken = default)
    {
        var state = await LoadAsync(worktreeId, cancellationToken).ConfigureAwait(false);
        return state.Checkpoint is { } checkpoint
               && string.Equals(checkpoint.WorktreeId, worktreeId, StringComparison.Ordinal)
               && string.Equals(checkpoint.Fingerprint, fingerprint, StringComparison.Ordinal);
    }

    public async Task<bool> HasValidCheckpointAsync(
        ReviewCheckpointContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var state = await LoadAsync(context.WorktreeId, cancellationToken).ConfigureAwait(false);
        var checkpoint = state.Checkpoint;
        return checkpoint is not null
               && string.Equals(checkpoint.WorktreeId, context.WorktreeId, StringComparison.Ordinal)
               && string.Equals(
                   Path.GetFullPath(checkpoint.RepositoryRoot),
                   Path.GetFullPath(context.RepositoryRoot),
                   StringComparison.OrdinalIgnoreCase)
               && string.Equals(checkpoint.Branch, context.Branch, StringComparison.Ordinal)
               && string.Equals(checkpoint.HeadCommit, context.HeadCommit, StringComparison.OrdinalIgnoreCase)
               && string.Equals(checkpoint.BaseCommit, context.BaseCommit, StringComparison.OrdinalIgnoreCase)
               && string.Equals(checkpoint.DiffFingerprint, context.DiffFingerprint, StringComparison.Ordinal)
               && string.Equals(
                   checkpoint.ChangeSummaryFingerprint,
                   context.ChangeSummaryFingerprint,
                   StringComparison.Ordinal)
               && string.Equals(checkpoint.Fingerprint, context.Fingerprint, StringComparison.Ordinal);
    }

    private async Task<ReviewWorkflowState> MutateAsync(
        string worktreeId,
        Func<ReviewWorkflowState, ReviewWorkflowState> mutation,
        CancellationToken cancellationToken)
    {
        ValidateWorktreeId(worktreeId);
        ArgumentNullException.ThrowIfNull(mutation);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = await LoadUnsafeAsync(worktreeId, cancellationToken).ConfigureAwait(false);
            var updated = mutation(state) with { WorktreeId = worktreeId };
            await SaveUnsafeAsync(worktreeId, updated, cancellationToken).ConfigureAwait(false);
            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ReviewWorkflowState> LoadUnsafeAsync(
        string worktreeId,
        CancellationToken cancellationToken)
    {
        var path = ResolvePath(worktreeId);
        if (!File.Exists(path))
        {
            return new ReviewWorkflowState { WorktreeId = worktreeId };
        }

        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            return await JsonSerializer.DeserializeAsync<ReviewWorkflowState>(stream, JsonOptions, cancellationToken)
                       .ConfigureAwait(false)
                   ?? new ReviewWorkflowState { WorktreeId = worktreeId };
        }
        catch (JsonException)
        {
            return new ReviewWorkflowState { WorktreeId = worktreeId };
        }
    }

    private async Task SaveUnsafeAsync(
        string worktreeId,
        ReviewWorkflowState state,
        CancellationToken cancellationToken)
    {
        var path = ResolvePath(worktreeId);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(
                             temporary,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             64 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, state, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private string ResolvePath(string worktreeId)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(worktreeId)))
            .ToLowerInvariant();
        return Path.Combine(_directory, hash + ".json");
    }

    private static void ValidateWorktreeId(string worktreeId)
        => ArgumentException.ThrowIfNullOrWhiteSpace(worktreeId);
}
