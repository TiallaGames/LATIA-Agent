
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Memory.Feedback;

public interface IUserFeedbackService
{
    FeedbackPolicy Policy { get; }

    Task<UserFeedbackRecord?> SubmitAsync(UserFeedbackSubmission submission, CancellationToken cancellationToken = default);

    FeedbackSummary Summarize(UserFeedbackTargetType type, string targetId);

    IReadOnlyDictionary<string, FeedbackSummary> SummarizeMemories(IReadOnlyCollection<string> memoryIds);

    double RankingModifier(FeedbackSummary summary);

    double ResearchAdjustmentFor(string? reference);

    IReadOnlyList<UserFeedbackRecord> History(UserFeedbackTargetType type, string targetId, int max = 50);

    IReadOnlyList<UserFeedbackRecord> Recent(int max = 100);

    int Count();

    event Action? Changed;
}
