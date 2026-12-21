namespace LLATIA.Core.Automations;

public static class ProactiveCompanionCandidateSelector
{
    private sealed record SceneDefinition(
        string SceneId,
        int BaseScore,
        TimeSpan Cooldown,
        int Priority,
        int Order);

    private static readonly SceneDefinition Morning = new(
        ProactiveCompanionScenes.MorningGreeting,
        BaseScore: 52,
        Cooldown: TimeSpan.FromHours(23),
        Priority: 4,
        Order: 0);

    private static readonly SceneDefinition Evening = new(
        ProactiveCompanionScenes.EveningCheckin,
        BaseScore: 44,
        Cooldown: TimeSpan.FromHours(8),
        Priority: 4,
        Order: 1);

    private static readonly SceneDefinition BackFromAway = new(
        ProactiveCompanionScenes.BackFromAway,
        BaseScore: 68,
        Cooldown: TimeSpan.FromHours(4),
        Priority: 1,
        Order: 2);

    private static readonly SceneDefinition WorkBreak = new(
        ProactiveCompanionScenes.WorkBreak,
        BaseScore: 56,
        Cooldown: TimeSpan.FromHours(3),
        Priority: 2,
        Order: 3);

    public static ProactiveCompanionState Observe(
        ProactiveCompanionRuntimeSnapshot snapshot,
        ProactiveCompanionState state)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(state);

        DateTimeOffset? activeStarted = state.ActiveSessionStartedAtUtc;
        if (snapshot.UserIdleTime >= ProactiveCompanionLimits.ActiveThreshold)
        {
            activeStarted = null;
        }
        else if (activeStarted is null)
        {
            activeStarted = snapshot.NowUtc.ToUniversalTime();
        }

        return state with
        {
            LastObservedIdleSeconds = Math.Max(0, snapshot.UserIdleTime.TotalSeconds),
            ActiveSessionStartedAtUtc = activeStarted?.ToUniversalTime(),
        };
    }

    public static IReadOnlyList<ProactiveCompanionCandidate> RankCandidates(
        ProactiveCompanionRuntimeSnapshot snapshot,
        ProactiveCompanionState stateBeforeObservation)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(stateBeforeObservation);
        if (!ProactiveCompanionPolicy.IsValidSnapshot(snapshot))
        {
            return [];
        }

        var observed = Observe(snapshot, stateBeforeObservation);
        var opportunities = new List<(ProactiveCompanionCandidate Candidate, int Order)>();

        AddTimeCandidate(
            opportunities,
            Morning,
            snapshot,
            observed,
            startMinute: 7 * 60,
            endMinute: 10 * 60 + 30);
        AddTimeCandidate(
            opportunities,
            Evening,
            snapshot,
            observed,
            startMinute: 18 * 60,
            endMinute: 22 * 60);

        var previousIdle = stateBeforeObservation.LastObservedIdleSeconds;
        if (previousIdle is { } previousIdleSeconds
            && double.IsFinite(previousIdleSeconds)
            && previousIdleSeconds >= ProactiveCompanionLimits.AwayThreshold.TotalSeconds
            && snapshot.UserIdleTime < ProactiveCompanionLimits.ActiveThreshold)
        {
            var urgency = Clamp(
                Round(previousIdleSeconds / 60d),
                minimum: 0,
                maximum: 20);
            Add(
                opportunities,
                BackFromAway,
                Score(BackFromAway.BaseScore, fit: 0, urgency, observed, snapshot),
                $"base={BackFromAway.BaseScore} fit=0 urgency={urgency}");
        }

        if (observed.ActiveSessionStartedAtUtc is { } activeStarted)
        {
            var activeDuration = snapshot.NowUtc - activeStarted;
            if (activeDuration >= ProactiveCompanionLimits.WorkBreakThreshold)
            {
                var extraHalfHours =
                    (activeDuration - ProactiveCompanionLimits.WorkBreakThreshold).TotalMinutes / 30d;
                var urgency = Clamp(Round(extraHalfHours) * 4, 0, 20);
                Add(
                    opportunities,
                    WorkBreak,
                    Score(WorkBreak.BaseScore, fit: 0, urgency, observed, snapshot),
                    $"base={WorkBreak.BaseScore} fit=0 urgency={urgency}");
            }
        }

        return opportunities
            .Where(item => item.Candidate.Score >= ProactiveCompanionLimits.MinimumCandidateScore)
            .OrderByDescending(item => item.Candidate.Score)
            .ThenBy(item => item.Candidate.Priority)
            .ThenBy(item => item.Order)
            .Select(item => item.Candidate)
            .ToArray();
    }

    private static void AddTimeCandidate(
        List<(ProactiveCompanionCandidate Candidate, int Order)> opportunities,
        SceneDefinition scene,
        ProactiveCompanionRuntimeSnapshot snapshot,
        ProactiveCompanionState state,
        int startMinute,
        int endMinute)
    {
        var fit = TimeWindowFit(
            snapshot.LocalHour,
            snapshot.LocalMinute,
            startMinute,
            endMinute);
        if (fit <= 0)
        {
            return;
        }
        Add(
            opportunities,
            scene,
            Score(scene.BaseScore, fit, urgency: 0, state, snapshot),
            $"base={scene.BaseScore} fit={fit} urgency=0");
    }

    private static void Add(
        List<(ProactiveCompanionCandidate Candidate, int Order)> opportunities,
        SceneDefinition scene,
        int score,
        string reason) =>
        opportunities.Add((
            new ProactiveCompanionCandidate(
                scene.SceneId,
                score,
                scene.Cooldown,
                scene.Priority,
                reason),
            scene.Order));

    private static int Score(
        int baseScore,
        int fit,
        int urgency,
        ProactiveCompanionState state,
        ProactiveCompanionRuntimeSnapshot snapshot)
    {
        return Clamp(
            baseScore + fit + urgency + SilenceBonus(state, snapshot),
            0,
            100);
    }

    private static int SilenceBonus(
        ProactiveCompanionState state,
        ProactiveCompanionRuntimeSnapshot snapshot)
    {
        var lastActivity = Latest(
            Latest(
                state.LastNormalConversationEndedAtUtc,
                snapshot.LastNormalConversationAtUtc),
            state.LastProactiveAtUtc);
        if (lastActivity is null)
        {
            return 12;
        }

        var elapsed = snapshot.NowUtc - lastActivity.Value;
        if (elapsed < ProactiveCompanionLimits.NormalConversationQuietPeriod)
        {
            return 0;
        }
        if (elapsed >= ProactiveCompanionLimits.GlobalCooldown)
        {
            return 12;
        }
        var numerator =
            (elapsed - ProactiveCompanionLimits.NormalConversationQuietPeriod).TotalMilliseconds;
        var denominator =
            (ProactiveCompanionLimits.GlobalCooldown
                - ProactiveCompanionLimits.NormalConversationQuietPeriod).TotalMilliseconds;
        return Clamp(Round(numerator / denominator * 12d), 0, 12);
    }

    private static int TimeWindowFit(
        int hour,
        int minute,
        int startMinute,
        int endMinute)
    {
        var current = hour * 60 + minute;
        if (current < startMinute || current > endMinute || endMinute <= startMinute)
        {
            return 0;
        }
        var center = (startMinute + endMinute) / 2d;
        var half = (endMinute - startMinute) / 2d;
        if (half <= 0)
        {
            return current == startMinute ? 15 : 0;
        }
        var distance = Math.Abs(current - center);
        return Clamp(Round((1d - distance / half) * 15d), 0, 15);
    }

    private static int Round(double value) =>
        (int)Math.Round(value, MidpointRounding.AwayFromZero);

    private static DateTimeOffset? Latest(DateTimeOffset? left, DateTimeOffset? right)
    {
        if (left is null)
        {
            return right;
        }
        if (right is null)
        {
            return left;
        }
        return left.Value >= right.Value ? left : right;
    }

    private static int Clamp(int value, int minimum, int maximum) =>
        Math.Max(minimum, Math.Min(maximum, value));
}
