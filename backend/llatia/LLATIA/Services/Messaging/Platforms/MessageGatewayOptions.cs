using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;

namespace LLATIA.Services.Messaging.Platforms;

public sealed record MessageGatewayPlatformOptions
{
    public required string PlatformId { get; init; }

    public required bool Enabled { get; init; }

    public required string Token { get; init; }

    public required string ConfiguredAccountId { get; init; }

    public required IReadOnlySet<string> AllowedUsers { get; init; }

    public required IReadOnlySet<string> AllowedConversations { get; init; }

    public required IReadOnlyList<string> PollConversations { get; init; }

    public required TimeSpan PollInterval { get; init; }

    public required int MaximumInputCharacters { get; init; }

    public required int MaximumReplyChunks { get; init; }

    public string? Personality { get; init; }

    public bool IsConfigured => Enabled
                                && Token.Length > 0
                                && AllowedUsers.Count > 0
                                && AllowedConversations.Count > 0
                                && (PlatformId == "telegram" || PollConversations.Count > 0);

    public bool Allows(string senderId, string conversationId)
        => Matches(AllowedUsers, senderId) && Matches(AllowedConversations, conversationId);

    public string StableAccountId => ConfiguredAccountId.Length > 0
        ? ConfiguredAccountId
        : $"token-{Fingerprint(Token)}";

    private static bool Matches(IReadOnlySet<string> entries, string value)
        => entries.Contains("*") || entries.Contains(value.Trim());

    private static string Fingerprint(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..12]
            .ToLowerInvariant();
}

public sealed record MessageGatewayOptions(
    IReadOnlyList<MessageGatewayPlatformOptions> Platforms)
{
    public static async Task<MessageGatewayOptions> LoadAsync(
        AgentHome home,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(home);
        var snapshot = await AgentConfigSnapshot.LoadAsync(
            home,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new MessageGatewayOptions(
        [
            Build(snapshot, "slack", "SLACK_BOT_TOKEN", defaultPollSeconds: 4),
            Build(snapshot, "telegram", "TELEGRAM_BOT_TOKEN", defaultPollSeconds: 2),
            Build(snapshot, "discord", "DISCORD_BOT_TOKEN", defaultPollSeconds: 4),
        ]);
    }

    private static MessageGatewayPlatformOptions Build(
        AgentConfigSnapshot snapshot,
        string platform,
        string tokenEnvironmentVariable,
        int defaultPollSeconds)
    {
        var prefix = $"messaging.{platform}.";
        var conversations = Strings(snapshot.Resolve(prefix + "allowed_conversations"));
        var channels = Strings(snapshot.Resolve(prefix + "channels"));
        if (conversations.Count == 0 && channels.Count > 0)
        {
            conversations = channels;
        }

        return new MessageGatewayPlatformOptions
        {
            PlatformId = platform,
            Enabled = Boolean(snapshot.Resolve(prefix + "enabled")),
            Token = Text(snapshot.Resolve(prefix + "bot_token", tokenEnvironmentVariable)),
            ConfiguredAccountId = Text(snapshot.Resolve(prefix + "account_id")),
            AllowedUsers = Strings(snapshot.Resolve(prefix + "allowed_users")),
            AllowedConversations = conversations,
            PollConversations = channels
                .Where(candidate => candidate != "*")
                .Order(StringComparer.Ordinal)
                .ToArray(),
            PollInterval = TimeSpan.FromSeconds(Integer(
                snapshot.Resolve(prefix + "poll_interval_seconds"),
                defaultPollSeconds,
                1,
                120)),
            MaximumInputCharacters = Integer(
                snapshot.Resolve(prefix + "max_input_characters"),
                16_000,
                1,
                100_000),
            MaximumReplyChunks = Integer(
                snapshot.Resolve(prefix + "max_reply_chunks"),
                8,
                1,
                20),
            Personality = Optional(snapshot.Resolve(prefix + "personality")),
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
