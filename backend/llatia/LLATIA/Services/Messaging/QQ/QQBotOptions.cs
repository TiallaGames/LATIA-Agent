using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;

namespace LLATIA.Services.Messaging.QQ;

internal sealed record QQBotOptions
{
    private const int DefaultMaximumInputCharacters = 4 * MaximumMessageCharacters;

    public const int MaximumMessageCharacters = 4_000;
    public const int MaximumRepliesPerInboundMessage = 5;

    public required bool Enabled { get; init; }
    public required string AppId { get; init; }
    public required string ClientSecret { get; init; }
    public required IReadOnlySet<string> AllowedUsers { get; init; }
    public required IReadOnlySet<string> AllowedGroups { get; init; }
    public required IReadOnlySet<string> GroupAllowedUsers { get; init; }
    public required int MaximumInputCharacters { get; init; }
    public required int MaximumReplyChunks { get; init; }
    public string? Personality { get; init; }

    public bool AllowsDirect(string userOpenId) => Matches(AllowedUsers, userOpenId);

    public bool AllowsGroup(string groupOpenId, string memberOpenId)
        => Matches(AllowedGroups, groupOpenId) && Matches(GroupAllowedUsers, memberOpenId);

    public static async Task<QQBotOptions> LoadAsync(
        AgentHome home,
        CancellationToken cancellationToken)
    {
        var snapshot = await AgentConfigSnapshot.LoadAsync(
            home,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new QQBotOptions
        {
            Enabled = Boolean(snapshot.Resolve("messaging.qq.enabled")),
            AppId = Text(snapshot.Resolve("messaging.qq.app_id", "QQ_APP_ID")),
            ClientSecret = Text(snapshot.Resolve("messaging.qq.client_secret", "QQ_CLIENT_SECRET")),
            AllowedUsers = Strings(snapshot.Resolve("messaging.qq.allowed_users", "QQ_ALLOWED_USERS")),
            AllowedGroups = Strings(snapshot.Resolve("messaging.qq.allowed_groups", "QQ_ALLOWED_GROUPS")),
            GroupAllowedUsers = Strings(snapshot.Resolve(
                "messaging.qq.group_allowed_users",
                "QQ_GROUP_ALLOWED_USERS")),
            MaximumInputCharacters = Integer(
                snapshot.Resolve("messaging.qq.max_input_characters"),
                DefaultMaximumInputCharacters,
                QQBotOptions.MaximumMessageCharacters,
                100_000),
            MaximumReplyChunks = Integer(
                snapshot.Resolve("messaging.qq.max_reply_chunks"),
                MaximumRepliesPerInboundMessage,
                1,
                MaximumRepliesPerInboundMessage),
            Personality = Optional(snapshot.Resolve("messaging.qq.personality")),
        };
    }

    private static bool Matches(IReadOnlySet<string> entries, string value)
        => entries.Contains("*") || entries.Contains(value.Trim());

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
