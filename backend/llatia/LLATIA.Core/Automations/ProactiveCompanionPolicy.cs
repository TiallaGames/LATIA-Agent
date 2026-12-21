namespace LLATIA.Core.Automations;

public static class ProactiveCompanionPolicy
{
    public static ProactiveCompanionPolicyDecision CanStart(
        ProactiveCompanionRuntimeSnapshot snapshot,
        ProactiveCompanionState state,
        ProactiveCompanionCandidate? candidate = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(state);

        if (!IsValidSnapshot(snapshot))
        {
            return Block(ProactiveCompanionBlockReason.InvalidRuntimeSnapshot);
        }
        if (!snapshot.Enabled)
        {
            return Block(ProactiveCompanionBlockReason.Disabled);
        }
        if (snapshot.ScreenLocked)
        {
            return Block(ProactiveCompanionBlockReason.ScreenLocked);
        }
        if (snapshot.ConversationBusy)
        {
            return Block(ProactiveCompanionBlockReason.ConversationBusy);
        }
        if (snapshot.GenerationBusy)
        {
            return Block(ProactiveCompanionBlockReason.GenerationBusy);
        }
        if (state.PendingDelivery is not null)
        {
            return Block(ProactiveCompanionBlockReason.DeliveryUncertain);
        }
        if (IsNight(snapshot.LocalHour)
            && snapshot.UserIdleTime >= ProactiveCompanionLimits.NightActiveIdleLimit)
        {
            return Block(ProactiveCompanionBlockReason.NightInactive);
        }
        if (state.UnansweredCount >= 2)
        {
            return Block(ProactiveCompanionBlockReason.UnansweredLimit);
        }
        var latestNormalConversation = Later(
            state.LastNormalConversationEndedAtUtc,
            snapshot.LastNormalConversationAtUtc);
        if (ElapsedSince(snapshot.NowUtc, latestNormalConversation)
            is { } normalQuiet
            && normalQuiet < ProactiveCompanionLimits.NormalConversationQuietPeriod)
        {
            return Block(ProactiveCompanionBlockReason.NormalQuietPeriod);
        }
        if (ElapsedSince(snapshot.NowUtc, state.LastProactiveAtUtc) is { } globalElapsed
            && globalElapsed < ProactiveCompanionLimits.GlobalCooldown)
        {
            return Block(ProactiveCompanionBlockReason.GlobalCooldown);
        }

        if (candidate is null)
        {
            return ProactiveCompanionPolicyDecision.Allow;
        }

        if (state.LastFiredAtUtc.TryGetValue(candidate.SceneId, out var sceneLastFired)
            && ElapsedSince(snapshot.NowUtc, sceneLastFired) is { } sceneElapsed
            && sceneElapsed < candidate.SceneCooldown)
        {
            return Block(ProactiveCompanionBlockReason.SceneCooldown);
        }

        if (state.UnansweredCount == 1)
        {
            if (ElapsedSince(snapshot.NowUtc, state.LastProactiveAtUtc) is { } followupElapsed
                && followupElapsed < ProactiveCompanionLimits.FollowupCooldown)
            {
                return Block(ProactiveCompanionBlockReason.FollowupCooldown);
            }
            if (string.Equals(
                state.LastProactiveScene,
                candidate.SceneId,
                StringComparison.Ordinal))
            {
                return Block(ProactiveCompanionBlockReason.FollowupSameScene);
            }
            if (candidate.Score < ProactiveCompanionLimits.FollowupMinimumScore)
            {
                return Block(ProactiveCompanionBlockReason.FollowupScoreTooLow);
            }
        }

        return ProactiveCompanionPolicyDecision.Allow;
    }

    public static ProactiveCompanionPolicyDecision CanCommit(
        ProactiveCompanionRuntimeSnapshot snapshot,
        ProactiveCompanionState state,
        ProactiveCompanionCandidate candidate,
        long generationEpoch)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.ProactiveEpoch != generationEpoch)
        {
            return Block(ProactiveCompanionBlockReason.StaleEpoch);
        }
        return CanStart(snapshot, state, candidate);
    }

    public static ProactiveCompanionState MarkUserActivity(ProactiveCompanionState state) =>
        state with
        {
            ProactiveEpoch = NextEpoch(state.ProactiveEpoch),
            UnansweredCount = 0,
        };

    public static ProactiveCompanionState MarkNormalConversationStarted(
        ProactiveCompanionState state) =>
        state with { ProactiveEpoch = NextEpoch(state.ProactiveEpoch) };

    public static ProactiveCompanionState MarkNormalConversationEnded(
        ProactiveCompanionState state,
        DateTimeOffset endedAtUtc) =>
        state with
        {
            ProactiveEpoch = NextEpoch(state.ProactiveEpoch),
            LastNormalConversationEndedAtUtc = endedAtUtc.ToUniversalTime(),
        };

    public static ProactiveCompanionState Invalidate(ProactiveCompanionState state) =>
        state with { ProactiveEpoch = NextEpoch(state.ProactiveEpoch) };

    public static ProactiveCompanionState MarkCommitted(
        ProactiveCompanionState state,
        ProactiveCompanionCandidate candidate,
        DateTimeOffset committedAtUtc,
        bool incrementUnanswered = true) =>
        MarkCommitted(
            state,
            candidate.SceneId,
            committedAtUtc,
            incrementUnanswered);

    public static ProactiveCompanionState MarkCommitted(
        ProactiveCompanionState state,
        string sceneId,
        DateTimeOffset committedAtUtc,
        bool incrementUnanswered = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sceneId);
        var now = committedAtUtc.ToUniversalTime();
        var fired = Clone(state.LastFiredAtUtc);
        fired[sceneId] = now;
        return state with
        {
            UnansweredCount = incrementUnanswered
                ? Math.Min(2, state.UnansweredCount + 1)
                : state.UnansweredCount,
            LastProactiveAtUtc = now,
            LastProactiveScene = sceneId,
            LastFiredAtUtc = fired,
            PendingDelivery = null,
        };
    }

    public static ProactiveCompanionState ReserveDelivery(
        ProactiveCompanionState state,
        string deliveryId,
        ProactiveCompanionCandidate candidate,
        long generationEpoch,
        DateTimeOffset reservedAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deliveryId);
        ArgumentNullException.ThrowIfNull(candidate);
        if (state.PendingDelivery is not null)
        {
            throw new InvalidOperationException(
                "A proactive delivery is already reserved and must be reconciled first.");
        }
        return state with
        {
            PendingDelivery = new ProactiveCompanionDeliveryReservation(
                deliveryId.Trim(),
                candidate.SceneId,
                generationEpoch,
                reservedAtUtc.ToUniversalTime()),
        };
    }

    public static ProactiveCompanionState ClearDeliveryReservation(
        ProactiveCompanionState state,
        string deliveryId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deliveryId);
        return string.Equals(
                state.PendingDelivery?.DeliveryId,
                deliveryId,
                StringComparison.Ordinal)
            ? state with { PendingDelivery = null }
            : state;
    }

    public static ProactiveCompanionState MarkEvaluated(
        ProactiveCompanionState state,
        string sceneId,
        DateTimeOffset evaluatedAtUtc)
    {
        var evaluated = Clone(state.LastEvaluatedAtUtc);
        evaluated[sceneId] = evaluatedAtUtc.ToUniversalTime();
        return state with { LastEvaluatedAtUtc = evaluated };
    }

    public static bool IsInEvaluationBackoff(
        ProactiveCompanionState state,
        string sceneId,
        DateTimeOffset nowUtc)
    {
        if (!state.LastEvaluatedAtUtc.TryGetValue(sceneId, out var lastEvaluated))
        {
            return false;
        }
        return ElapsedSince(nowUtc, lastEvaluated) is { } elapsed
            && elapsed < ProactiveCompanionLimits.EvaluationBackoff;
    }

    internal static bool IsValidSnapshot(ProactiveCompanionRuntimeSnapshot snapshot) =>
        snapshot.LocalHour is >= 0 and <= 23
        && snapshot.LocalMinute is >= 0 and <= 59
        && snapshot.UserIdleTime >= TimeSpan.Zero;

    private static bool IsNight(int hour) => hour >= 22 || hour < 8;

    private static DateTimeOffset? Later(DateTimeOffset? left, DateTimeOffset? right)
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

    private static TimeSpan? ElapsedSince(DateTimeOffset now, DateTimeOffset? then)
    {
        if (then is null)
        {
            return null;
        }
        var elapsed = now - then.Value;
        return elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
    }

    private static long NextEpoch(long current) =>
        current == long.MaxValue ? 0 : current + 1;

    private static Dictionary<string, DateTimeOffset> Clone(
        IReadOnlyDictionary<string, DateTimeOffset> source)
    {
        var clone = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var pair in source)
        {
            clone[pair.Key] = pair.Value;
        }
        return clone;
    }

    private static ProactiveCompanionPolicyDecision Block(
        ProactiveCompanionBlockReason reason) =>
        ProactiveCompanionPolicyDecision.Block(reason);
}

public static class ProactiveCompanionDecisionParser
{
    public static ProactiveCompanionParsedDecision Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Invalid("empty_output");
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return Invalid("invalid_shape");
            }

            string? decision = null;
            string? text = null;
            var seenDecision = false;
            var seenText = false;
            foreach (var property in root.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "decision" when !seenDecision
                        && property.Value.ValueKind == System.Text.Json.JsonValueKind.String:
                        decision = property.Value.GetString();
                        seenDecision = true;
                        break;
                    case "text" when !seenText
                        && property.Value.ValueKind == System.Text.Json.JsonValueKind.String:
                        text = property.Value.GetString();
                        seenText = true;
                        break;
                    default:
                        return Invalid("unexpected_or_duplicate_property");
                }
            }

            if (!seenDecision || !seenText)
            {
                return Invalid("missing_property");
            }
            if (string.Equals(decision, "silent", StringComparison.Ordinal))
            {
                return string.IsNullOrWhiteSpace(text)
                    ? new ProactiveCompanionParsedDecision(ProactiveCompanionDecisionKind.Silent)
                    : Invalid("silent_text_must_be_empty");
            }
            if (!string.Equals(decision, "send", StringComparison.Ordinal))
            {
                return Invalid("invalid_decision");
            }

            var cleaned = text?.Trim() ?? string.Empty;
            if (cleaned.Length == 0)
            {
                return Invalid("empty_text");
            }
            if (cleaned.Length > ProactiveCompanionLimits.MaximumMessageCharacters)
            {
                return Invalid("text_too_long");
            }
            return new ProactiveCompanionParsedDecision(
                ProactiveCompanionDecisionKind.Send,
                cleaned);
        }
        catch (System.Text.Json.JsonException)
        {
            return Invalid("invalid_json");
        }
    }

    private static ProactiveCompanionParsedDecision Invalid(string reason) =>
        new(ProactiveCompanionDecisionKind.Invalid, Error: reason);
}
