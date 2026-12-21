
using System;
using System.Text.RegularExpressions;

namespace LLATIA.Core.Learning;

public sealed record LearningClassification(
    LearningProposalType Type,
    double Confidence,
    LearningRiskLevel Risk,
    bool RequiresReview,
    string Reason)
{
    public string ExpectedBenefit { get; init; } = "";

    public static LearningClassification None(string reason) =>
        new(LearningProposalType.NoLearning, 0.0, LearningRiskLevel.Low, false, reason);
}

public static class LearningClassifier
{
    private static readonly TimeSpan RxTimeout = TimeSpan.FromMilliseconds(100);
    private const RegexOptions Rx = RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant;

    private static readonly Regex SecretRx = new(
        @"(sk-[A-Za-z0-9]{8,})|(\bapi[_-]?key\b)|(\bbearer\s+[A-Za-z0-9\-_\.]{12,})|(-----BEGIN)|(\bpassword\s*[:=])|(\btoken\s*[:=]\s*\S{12,})|(\bsecret\s*[:=])", Rx, RxTimeout);

    private static readonly Regex GreetingRx = new(
        @"^(hi|hello|hey|yo|thanks|thank you|ok|okay|cool|nice|lol|haha|good (morning|evening|night)|你好|您好|谢谢|晚安|早上好|哈哈|好的)[\s!,.。！~]*$", Rx, RxTimeout);

    private static readonly Regex PreferenceRx = new(
        @"\b(i (prefer|like|love|hate|dislike)|my (favorite|favourite)|always|never|please (use|write|answer|reply)|call me|don'?t (use|mention|call)|from now on|in (the )?future)\b|我(喜欢|讨厌|偏好)|以后|总是|不要|请用|叫我", Rx, RxTimeout);

    private static readonly Regex SafetyRx = new(
        @"\b(never (store|save|remember|share|send)|do not (store|save|remember|learn|share)|don'?t (store|save|remember|learn)|forget (this|that|it)|stop learning|delete my|private|confidential)\b|不要(记住|保存|学习|分享)|忘掉|保密|隐私", Rx, RxTimeout);

    private static readonly Regex CorrectionRx = new(
        @"\b(actually|correction|that'?s wrong|not correct|i meant|should be|instead of)\b|其实|更正|错了|应该是|我是说", Rx, RxTimeout);

    private static bool Hit(Regex rx, string text)
    {
        try { return rx.IsMatch(text); } catch (RegexMatchTimeoutException) { return false; }
    }

    public static bool LooksSecretLike(string? text) =>
        !string.IsNullOrEmpty(text) && Hit(SecretRx, text!);

    public static LearningClassification Classify(LearningSignal signal, LearningPolicy? policy = null)
    {
        if (signal is null) return LearningClassification.None("null signal");
        var text = (signal.Summary ?? string.Empty).Trim();

        if (text.Length == 0)
            return LearningClassification.None("empty signal");
        if (LooksSecretLike(text))
            return LearningClassification.None("secret-like content — rejected from learning");
        if (text.Length <= 24 && Hit(GreetingRx, text))
            return LearningClassification.None("small talk — nothing durable to learn");

        var c = ClassifyBySource(signal, text);
        if (c.Type == LearningProposalType.NoLearning) return c;

        if (signal.FromUntrustedContent)
            c = c with
            {
                Risk = c.Risk < LearningRiskLevel.Medium ? LearningRiskLevel.Medium : c.Risk,
                RequiresReview = true,
                Confidence = Math.Min(c.Confidence, 0.6),
            };

        if (c.Type is LearningProposalType.Preference or LearningProposalType.MemoryCandidate && !signal.UserAuthored)
            c = c with
            {
                Risk = c.Risk < LearningRiskLevel.Medium ? LearningRiskLevel.Medium : c.Risk,
                RequiresReview = true,
                Confidence = Math.Min(c.Confidence, 0.55),
            };

        return c;
    }

    private static LearningClassification ClassifyBySource(LearningSignal s, string text)
    {
        switch (s.Source)
        {
            case LearningSignalSource.UserFeedback:
                if (Hit(CorrectionRx, text) || s.Key.Contains("correct", StringComparison.OrdinalIgnoreCase))
                    return new(LearningProposalType.MemoryCandidate, 0.8, LearningRiskLevel.Low, false,
                        "user correction — durable fact")
                    { ExpectedBenefit = "Future answers use the corrected fact." };
                if (Hit(SafetyRx, text))
                    return new(LearningProposalType.SafetyRule, 0.7, LearningRiskLevel.High, true,
                        "user-stated privacy/safety boundary")
                    { ExpectedBenefit = "The assistant respects this boundary going forward." };
                if (Hit(PreferenceRx, text))
                    return new(LearningProposalType.Preference, 0.8, LearningRiskLevel.Low, false,
                        "explicit user preference in feedback")
                    { ExpectedBenefit = "Answers follow the stated preference." };
                return LearningClassification.None("feedback already applied by the feedback system");

            case LearningSignalSource.ChatCompleted:
                if (s.UserAuthored && Hit(SafetyRx, text))
                    return new(LearningProposalType.SafetyRule, 0.7, LearningRiskLevel.High, true,
                        "user-stated safety/privacy instruction in chat")
                    { ExpectedBenefit = "The assistant respects this boundary going forward." };
                if (s.UserAuthored && Hit(PreferenceRx, text))
                    return new(LearningProposalType.Preference, 0.75, LearningRiskLevel.Low, false,
                        "explicit user preference in chat")
                    { ExpectedBenefit = "Answers follow the stated preference." };
                return LearningClassification.None("routine chat — memory extraction already covers it");

            case LearningSignalSource.AgentTaskCompleted:
            case LearningSignalSource.AutomationCompleted:
                if (!s.Succeeded)
                    return LearningClassification.None("failed run — nothing proven to learn");
                if (s.Occurrences >= 2 && s.Key.StartsWith("tools:", StringComparison.OrdinalIgnoreCase))
                    return new(LearningProposalType.ToolWorkflow, 0.75, LearningRiskLevel.Medium, false,
                        $"successful tool sequence seen {s.Occurrences}×")
                    { ExpectedBenefit = "A reusable skill draft captures the proven workflow." };
                if (s.Occurrences >= 2)
                    return new(LearningProposalType.ProceduralSkill, 0.7, LearningRiskLevel.Medium, false,
                        $"repeated successful procedure ({s.Occurrences}×)")
                    { ExpectedBenefit = "A reusable skill draft captures the proven procedure." };
                return LearningClassification.None("single success — wait for repetition before learning");

            case LearningSignalSource.ResearchCompleted:
                if (!s.Succeeded)
                    return LearningClassification.None("research run did not complete");
                return new(LearningProposalType.ResearchFinding, 0.65, LearningRiskLevel.Medium, true,
                    "completed research run with citable sources")
                { ExpectedBenefit = "The conclusion + source bundle stays available to later tasks." };

            case LearningSignalSource.EvalRun:
                if (s.Key.Contains("failed", StringComparison.OrdinalIgnoreCase) || !s.Succeeded)
                    return new(LearningProposalType.EvalCase, 0.7, LearningRiskLevel.Medium, true,
                        "failed eval — candidate regression case")
                    { ExpectedBenefit = "A draft eval case guards against this regression." };
                return LearningClassification.None("eval passed — nothing to add");

            case LearningSignalSource.PersonaProfileCorrection:
                return new(LearningProposalType.PersonaAdjustment, 0.65, LearningRiskLevel.High, true,
                    "user corrected persona/profile-facing behavior")
                { ExpectedBenefit = "A reviewed persona adjustment aligns behavior with the correction." };

            case LearningSignalSource.MemoryCurationApplied:
            case LearningSignalSource.SkillLearningApproved:
                return LearningClassification.None("already a learning outcome of an existing system");

            case LearningSignalSource.Manual:
            default:
                if (Hit(SafetyRx, text))
                    return new(LearningProposalType.SafetyRule, 0.7, LearningRiskLevel.High, true,
                        "stated safety/privacy boundary")
                    { ExpectedBenefit = "The assistant respects this boundary going forward." };
                if (Hit(PreferenceRx, text))
                    return new(LearningProposalType.Preference, 0.75, LearningRiskLevel.Low, false,
                        "explicit preference")
                    { ExpectedBenefit = "Answers follow the stated preference." };
                if (Hit(CorrectionRx, text))
                    return new(LearningProposalType.MemoryCandidate, 0.7, LearningRiskLevel.Low, false,
                        "stated correction — durable fact")
                    { ExpectedBenefit = "Future answers use the corrected fact." };
                return LearningClassification.None("no learnable pattern detected");
        }
    }
}
