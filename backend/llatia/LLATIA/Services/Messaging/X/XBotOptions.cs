using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;

namespace LLATIA.Services.Messaging.X;

internal sealed record XBotOptions
{
    public const int MaximumXReplyCharacters = 140;

    public required bool Enabled { get; init; }
    public required bool AiReplyApprovalConfirmed { get; init; }
    public required bool AutomatedAccountLabelConfirmed { get; init; }
    public required string AiReplyApprovalReference { get; init; }
    public required string UserAccessToken { get; init; }
    public required IReadOnlySet<string> AllowedUserIds { get; init; }
    public required TimeSpan PollInterval { get; init; }
    public required int MaximumInputCharacters { get; init; }
    public required int MaximumReplyCharacters { get; init; }
    public string? Personality { get; init; }

    public bool AllowsUser(string userId)
        => AllowedUserIds.Contains("*") || AllowedUserIds.Contains(userId.Trim());

    public static async Task<XBotOptions> LoadAsync(
        AgentHome home,
        CancellationToken cancellationToken)
    {
        var snapshot = await AgentConfigSnapshot.LoadAsync(
            home,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new XBotOptions
        {
            Enabled = Boolean(snapshot.Resolve("messaging.x.enabled")),
            AiReplyApprovalConfirmed = Boolean(snapshot.Resolve(
                "messaging.x.ai_reply_approval_confirmed")),
            AutomatedAccountLabelConfirmed = Boolean(snapshot.Resolve(
                "messaging.x.automated_account_label_confirmed")),
            AiReplyApprovalReference = Text(snapshot.Resolve(
                "messaging.x.ai_reply_approval_reference",
                "X_AI_REPLY_APPROVAL_REFERENCE")),
            UserAccessToken = Text(snapshot.Resolve(
                "messaging.x.user_access_token",
                "X_USER_ACCESS_TOKEN")),
            AllowedUserIds = Strings(snapshot.Resolve(
                "messaging.x.allowed_user_ids",
                "X_ALLOWED_USER_IDS")),
            PollInterval = TimeSpan.FromSeconds(Integer(
                snapshot.Resolve("messaging.x.poll_interval_seconds"),
                fallback: 60,
                minimum: 15,
                maximum: 900)),
            MaximumInputCharacters = Integer(
                snapshot.Resolve("messaging.x.max_input_characters"),
                fallback: 16_000,
                minimum: 280,
                maximum: 100_000),
            MaximumReplyCharacters = Integer(
                snapshot.Resolve("messaging.x.max_reply_characters"),
                fallback: MaximumXReplyCharacters,
                minimum: 1,
                maximum: MaximumXReplyCharacters),
            Personality = Optional(snapshot.Resolve("messaging.x.personality")),
        };
    }

    private static bool Boolean(object? value)
    {
        if (value is bool flag)
        {
            return flag;
        }

        return Text(value).ToLowerInvariant() is "true" or "1" or "yes" or "on";
    }

    private static int Integer(object? value, int fallback, int minimum, int maximum)
        => int.TryParse(Text(value), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, minimum, maximum)
            : fallback;

    private static IReadOnlySet<string> Strings(object? value)
    {
        IEnumerable<object?> values = value switch
        {
            null => Array.Empty<object?>(),
            string text => text.Split(
                [',', ';', '\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            IEnumerable sequence => sequence.Cast<object?>(),
            _ => [value],
        };
        return values
            .Select(Text)
            .Where(candidate => candidate.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string Text(object? value)
        => Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;

    private static string? Optional(object? value)
    {
        var text = Text(value);
        return text.Length == 0 ? null : text;
    }
}
