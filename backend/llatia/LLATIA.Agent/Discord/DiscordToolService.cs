
using System.Collections;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Tools;
using SharedTrust = LLATIA.Trust;

namespace LLATIA.Agent.Discord;

public sealed class DiscordToolService
{
    public const string TokenEnvironmentVariable = "DISCORD_BOT_TOKEN";
    public const int MaximumResponseBodyBytes = 4 * 1024 * 1024;
    public const int MaximumErrorBodyBytes = 64 * 1024;
    public const int MaximumResultCharacters = 4 * 1024 * 1024;
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private static readonly Uri DefaultApiBaseUri = new("https://discord.com/api/v10/");

    private static readonly string[] CoreActionNames =
    [
        "search_members", "fetch_messages", "create_thread",
    ];

    private static readonly string[] AdminActionNames =
    [
        "list_guilds", "server_info", "list_channels", "channel_info",
        "list_roles", "member_info", "list_pins", "pin_message",
        "unpin_message", "delete_message", "add_role", "remove_role",
    ];

    private static readonly string[] AllActionNames =
    [
        "list_guilds", "server_info", "list_channels", "channel_info",
        "list_roles", "member_info", "search_members", "fetch_messages",
        "list_pins", "pin_message", "unpin_message", "delete_message",
        "create_thread", "add_role", "remove_role",
    ];

    private static readonly HashSet<string> CoreActionSet =
        new(CoreActionNames, StringComparer.Ordinal);

    private static readonly HashSet<string> AdminActionSet =
        new(AdminActionNames, StringComparer.Ordinal);

    private static readonly HashSet<string> MutationActions = new(
    [
        "pin_message", "unpin_message", "delete_message", "create_thread",
        "add_role", "remove_role",
    ], StringComparer.Ordinal);

    private static readonly HashSet<int> ArchiveDurations = [60, 1440, 4320, 10080];

    private static readonly IReadOnlyDictionary<string, string[]> RequiredParameters =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["server_info"] = ["guild_id"],
            ["list_channels"] = ["guild_id"],
            ["list_roles"] = ["guild_id"],
            ["member_info"] = ["guild_id", "user_id"],
            ["search_members"] = ["guild_id", "query"],
            ["channel_info"] = ["channel_id"],
            ["fetch_messages"] = ["channel_id"],
            ["list_pins"] = ["channel_id"],
            ["pin_message"] = ["channel_id", "message_id"],
            ["unpin_message"] = ["channel_id", "message_id"],
            ["delete_message"] = ["channel_id", "message_id"],
            ["create_thread"] = ["channel_id", "name"],
            ["add_role"] = ["guild_id", "user_id", "role_id"],
            ["remove_role"] = ["guild_id", "user_id", "role_id"],
        };

    private static readonly IReadOnlyDictionary<string, string> ForbiddenHints =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["pin_message"] =
                "Bot lacks MANAGE_MESSAGES permission in this channel. Ask the server admin " +
                "to grant the bot a role with MANAGE_MESSAGES or a per-channel overwrite.",
            ["unpin_message"] = "Bot lacks MANAGE_MESSAGES permission in this channel.",
            ["delete_message"] =
                "Bot lacks MANAGE_MESSAGES permission in this channel, or cannot view the channel/message.",
            ["create_thread"] =
                "Bot lacks CREATE_PUBLIC_THREADS in this channel, or cannot view it.",
            ["add_role"] =
                "Either the bot lacks MANAGE_ROLES, or the target role is above the bot's highest role.",
            ["remove_role"] =
                "Either the bot lacks MANAGE_ROLES, or the target role is above the bot's highest role.",
            ["fetch_messages"] =
                "Bot cannot view this channel (missing VIEW_CHANNEL or READ_MESSAGE_HISTORY).",
            ["list_pins"] =
                "Bot cannot view this channel (missing VIEW_CHANNEL or READ_MESSAGE_HISTORY).",
            ["channel_info"] = "Bot cannot view this channel (missing VIEW_CHANNEL).",
            ["search_members"] =
                "Likely missing the Server Members privileged intent; enable it in the Discord Developer Portal.",
            ["member_info"] =
                "Bot cannot see this guild member (missing Server Members intent or insufficient permissions).",
        };

    private static readonly IReadOnlyDictionary<int, string> ChannelTypeNames =
        new Dictionary<int, string>
        {
            [0] = "text",
            [2] = "voice",
            [4] = "category",
            [5] = "announcement",
            [10] = "announcement_thread",
            [11] = "public_thread",
            [12] = "private_thread",
            [13] = "stage",
            [15] = "forum",
            [16] = "media",
        };

    private static readonly IReadOnlyDictionary<string, (string Signature, string Description)>
        ActionManifest = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["list_guilds"] = ("()", "list servers the bot is in"),
            ["server_info"] = ("(guild_id)", "server details + member counts"),
            ["list_channels"] = ("(guild_id)", "all channels grouped by category"),
            ["channel_info"] = ("(channel_id)", "single channel details"),
            ["list_roles"] = ("(guild_id)", "roles sorted by position"),
            ["member_info"] = ("(guild_id, user_id)", "lookup a specific member"),
            ["search_members"] = ("(guild_id, query)", "find members by name prefix"),
            ["fetch_messages"] = ("(channel_id)", "recent messages; optional before/after snowflakes"),
            ["list_pins"] = ("(channel_id)", "pinned messages in a channel"),
            ["pin_message"] = ("(channel_id, message_id)", "pin a message"),
            ["unpin_message"] = ("(channel_id, message_id)", "unpin a message"),
            ["delete_message"] = ("(channel_id, message_id)", "delete a message"),
            ["create_thread"] = ("(channel_id, name)", "create a public thread; optional message_id anchor"),
            ["add_role"] = ("(guild_id, user_id, role_id)", "assign a role"),
            ["remove_role"] = ("(guild_id, user_id, role_id)", "remove a role"),
        };

    private readonly HttpClient _httpClient;
    private readonly Func<string?> _tokenResolver;
    private readonly IApprovalPipeline? _approvals;
    private readonly Uri _apiBaseUri;
    private readonly HashSet<string>? _configuredAllowlist;
    private readonly string[] _coreActions;
    private readonly string[] _adminActions;

    public DiscordToolService(
        HttpClient httpClient,
        Func<string?> tokenResolver,
        object? configuredActions = null,
        IApprovalPipeline? approvals = null,
        Uri? apiBaseUri = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _tokenResolver = tokenResolver ?? throw new ArgumentNullException(nameof(tokenResolver));
        _approvals = approvals;
        _apiBaseUri = NormalizeBaseUri(apiBaseUri ?? DefaultApiBaseUri);
        _configuredAllowlist = ParseActionAllowlist(configuredActions);
        _coreActions = CoreActionNames.Where(IsConfigured).ToArray();
        _adminActions = AdminActionNames.Where(IsConfigured).ToArray();
    }

    public void Register(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        registry.Register(new ToolEntry(
            "discord",
            "discord",
            BuildSchema(_coreActions, admin: false),
            HandleAsync,
            Check: _ => _coreActions.Length > 0 && ResolveToken() is not null,
            RequiresEnvironment: [TokenEnvironmentVariable],
            Description: "Read and participate in a Discord server through the REST API.",
            Emoji: "💬",
            MaxResultSizeCharacters: MaximumResultCharacters,
            Preflight: PreflightAsync));

        registry.Register(new ToolEntry(
            "discord_admin",
            "discord_admin",
            BuildSchema(_adminActions, admin: true),
            HandleAsync,
            Check: _ => _adminActions.Length > 0 && ResolveToken() is not null,
            RequiresEnvironment: [TokenEnvironmentVariable],
            Description: "Inspect and administer Discord servers through the REST API.",
            Emoji: "🛡️",
            MaxResultSizeCharacters: MaximumResultCharacters,
            Preflight: PreflightAsync));
    }

    private async ValueTask<ToolResult?> PreflightAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var validation = ValidateCall(call);
        if (validation.Error is not null || !MutationActions.Contains(validation.Action!))
        {
            return null;
        }

        if (_approvals is null)
        {
            return Error(
                "Discord mutation requires approval, but no approval pipeline is available.",
                validation.Action,
                "approval_unavailable");
        }

        var action = validation.Action!;
        var decision = await _approvals.RequestAsync(
            new ApprovalRequest(
                context.SessionId,
                $"discord.{action}",
                $"perform Discord mutation '{action}'",
                ApprovalTarget(call.Arguments),
                IsCron: context.IsCron,
                AllowPermanent: !string.Equals(action, "delete_message", StringComparison.Ordinal),
                ToolName: call.Name,
                ToolCallId: call.Id),
            cancellationToken).ConfigureAwait(false);
        return decision.Approved
            ? null
            : Error(
                decision.Message ?? $"Discord mutation '{action}' was not approved.",
                action,
                "approval_denied");
    }

    private async ValueTask<ToolResult> HandleAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        _ = context;
        var validation = ValidateCall(call);
        if (validation.Error is not null)
        {
            return Error(validation.Error, validation.Action, validation.ErrorType!);
        }

        var token = ResolveToken();
        if (token is null)
        {
            return Error(
                $"{TokenEnvironmentVariable} is not configured.",
                validation.Action,
                "missing_credential");
        }

        var action = validation.Action!;
        try
        {
            var payload = await ExecuteActionAsync(
                action,
                call.Arguments,
                token,
                cancellationToken).ConfigureAwait(false);
            return Success(payload, action, token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Error(
                $"Discord API request timed out after {(int)RequestTimeout.TotalSeconds} seconds.",
                action,
                "timeout",
                token);
        }
        catch (DiscordApiException exception)
        {
            var message = exception.StatusCode == (int)HttpStatusCode.Forbidden
                ? EnrichForbidden(action, exception.Body)
                : $"Discord API {exception.StatusCode}: {exception.Body}";
            return Error(message, action, "discord_api", token);
        }
        catch (HttpRequestException)
        {
            return Error(
                "Discord API request failed due to a network or protocol error.",
                action,
                "http_error",
                token);
        }
        catch (Exception exception) when (
            exception is FormatException or InvalidOperationException or ArgumentException)
        {
            return Error(
                $"Discord response could not be processed ({exception.GetType().Name}).",
                action,
                "invalid_response",
                token);
        }
    }

    private async Task<JsonObject> ExecuteActionAsync(
        string action,
        JsonObject arguments,
        string token,
        CancellationToken cancellationToken)
    {
        var guildId = String(arguments, "guild_id");
        var channelId = String(arguments, "channel_id");
        var userId = String(arguments, "user_id");
        var roleId = String(arguments, "role_id");
        var messageId = String(arguments, "message_id");

        return action switch
        {
            "list_guilds" => ProjectGuilds(await RequestAsync(
                HttpMethod.Get, "users/@me/guilds", token, cancellationToken).ConfigureAwait(false)),
            "server_info" => ProjectServer(await RequestAsync(
                HttpMethod.Get,
                $"guilds/{guildId}",
                token,
                cancellationToken,
                query: [("with_counts", "true")]).ConfigureAwait(false)),
            "list_channels" => ProjectChannels(await RequestAsync(
                HttpMethod.Get,
                $"guilds/{guildId}/channels",
                token,
                cancellationToken).ConfigureAwait(false)),
            "channel_info" => ProjectChannel(await RequestAsync(
                HttpMethod.Get,
                $"channels/{channelId}",
                token,
                cancellationToken).ConfigureAwait(false)),
            "list_roles" => ProjectRoles(await RequestAsync(
                HttpMethod.Get,
                $"guilds/{guildId}/roles",
                token,
                cancellationToken).ConfigureAwait(false)),
            "member_info" => ProjectMember(await RequestAsync(
                HttpMethod.Get,
                $"guilds/{guildId}/members/{userId}",
                token,
                cancellationToken).ConfigureAwait(false)),
            "search_members" => ProjectMembers(await RequestAsync(
                HttpMethod.Get,
                $"guilds/{guildId}/members/search",
                token,
                cancellationToken,
                query:
                [
                    ("query", String(arguments, "query")),
                    ("limit", Integer(arguments, "limit", 20, 1, 100).ToString(CultureInfo.InvariantCulture)),
                ]).ConfigureAwait(false)),
            "fetch_messages" => ProjectMessages(await RequestAsync(
                HttpMethod.Get,
                $"channels/{channelId}/messages",
                token,
                cancellationToken,
                query: MessageQuery(arguments)).ConfigureAwait(false)),
            "list_pins" => ProjectPins(await RequestAsync(
                HttpMethod.Get,
                $"channels/{channelId}/pins",
                token,
                cancellationToken).ConfigureAwait(false)),
            "pin_message" => await MutateWithoutResponseAsync(
                HttpMethod.Put,
                $"channels/{channelId}/pins/{messageId}",
                token,
                cancellationToken,
                $"Message {messageId} pinned.").ConfigureAwait(false),
            "unpin_message" => await MutateWithoutResponseAsync(
                HttpMethod.Delete,
                $"channels/{channelId}/pins/{messageId}",
                token,
                cancellationToken,
                $"Message {messageId} unpinned.").ConfigureAwait(false),
            "delete_message" => await MutateWithoutResponseAsync(
                HttpMethod.Delete,
                $"channels/{channelId}/messages/{messageId}",
                token,
                cancellationToken,
                $"Message {messageId} deleted.").ConfigureAwait(false),
            "create_thread" => ProjectThread(await RequestAsync(
                HttpMethod.Post,
                ThreadPath(channelId!, messageId),
                token,
                cancellationToken,
                body: ThreadBody(arguments, messageId)).ConfigureAwait(false)),
            "add_role" => await MutateWithoutResponseAsync(
                HttpMethod.Put,
                $"guilds/{guildId}/members/{userId}/roles/{roleId}",
                token,
                cancellationToken,
                $"Role {roleId} added to user {userId}.").ConfigureAwait(false),
            "remove_role" => await MutateWithoutResponseAsync(
                HttpMethod.Delete,
                $"guilds/{guildId}/members/{userId}/roles/{roleId}",
                token,
                cancellationToken,
                $"Role {roleId} removed from user {userId}.").ConfigureAwait(false),
            _ => throw new InvalidOperationException($"Unknown Discord action '{action}'."),
        };
    }

    private async Task<JsonObject> MutateWithoutResponseAsync(
        HttpMethod method,
        string path,
        string token,
        CancellationToken cancellationToken,
        string message)
    {
        await RequestAsync(method, path, token, cancellationToken).ConfigureAwait(false);
        return new JsonObject
        {
            ["success"] = true,
            ["message"] = message,
        };
    }

    private async Task<JsonNode?> RequestAsync(
        HttpMethod method,
        string path,
        string token,
        CancellationToken cancellationToken,
        IReadOnlyList<(string Key, string? Value)>? query = null,
        JsonObject? body = null)
    {
        var uri = BuildUri(path, query);
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bot", token);
        request.Headers.TryAddWithoutValidation(
            "User-Agent",
            "LLATIA-Agent/1.0");
        if (body is not null)
        {
            request.Content = new StringContent(
                body.ToJsonString(),
                Encoding.UTF8,
                "application/json");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            string errorBody;
            try
            {
                var errorBytes = await ReadLimitedAsync(
                    response.Content,
                    MaximumErrorBodyBytes,
                    timeout.Token).ConfigureAwait(false);
                errorBody = Encoding.UTF8.GetString(errorBytes);
            }
            catch (ResponseBodyTooLargeException)
            {
                errorBody = $"Discord API error body exceeded {MaximumErrorBodyBytes} bytes.";
            }

            throw new DiscordApiException((int)response.StatusCode, errorBody);
        }

        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        byte[] bytes;
        try
        {
            bytes = await ReadLimitedAsync(
                response.Content,
                MaximumResponseBodyBytes,
                timeout.Token).ConfigureAwait(false);
        }
        catch (ResponseBodyTooLargeException)
        {
            throw new DiscordApiException(
                (int)HttpStatusCode.BadGateway,
                $"Discord API response body exceeded {MaximumResponseBodyBytes} bytes.");
        }

        if (bytes.Length == 0)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(Encoding.UTF8.GetString(bytes));
        }
        catch (Exception exception) when (exception is FormatException or System.Text.Json.JsonException)
        {
            throw new DiscordApiException(
                (int)HttpStatusCode.BadGateway,
                "Discord API returned invalid JSON.");
        }
    }

    private static async Task<byte[]> ReadLimitedAsync(
        HttpContent content,
        int limit,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > 0 and var length && length > limit)
        {
            throw new ResponseBodyTooLargeException();
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream(Math.Min(limit + 1, 81_920));
        var chunk = new byte[81_920];
        while (buffer.Length <= limit)
        {
            var remaining = (int)Math.Min(chunk.Length, limit + 1L - buffer.Length);
            var read = await stream.ReadAsync(
                chunk.AsMemory(0, remaining),
                cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            buffer.Write(chunk, 0, read);
        }

        if (buffer.Length > limit)
        {
            throw new ResponseBodyTooLargeException();
        }

        return buffer.ToArray();
    }

    private ValidationResult ValidateCall(ToolCall call)
    {
        var action = String(call.Arguments, "action")?.Trim();
        if (string.IsNullOrWhiteSpace(action))
        {
            return ValidationResult.Fail(null, "The Discord action is required.", "invalid_arguments");
        }

        var baseSet = string.Equals(call.Name, "discord", StringComparison.Ordinal)
            ? CoreActionSet
            : string.Equals(call.Name, "discord_admin", StringComparison.Ordinal)
                ? AdminActionSet
                : null;
        if (baseSet is null || !baseSet.Contains(action))
        {
            return ValidationResult.Fail(
                action,
                $"Unknown action '{action}' for tool '{call.Name}'.",
                "unknown_action");
        }

        if (!IsConfigured(action))
        {
            var allowed = _configuredAllowlist is { Count: > 0 }
                ? string.Join(", ", AllActionNames.Where(_configuredAllowlist.Contains))
                : "<none>";
            return ValidationResult.Fail(
                action,
                $"Action '{action}' is disabled by config (discord.server_actions). Allowed: {allowed}",
                "action_disabled");
        }

        if (RequiredParameters.TryGetValue(action, out var required))
        {
            var missing = required
                .Where(name => string.IsNullOrWhiteSpace(String(call.Arguments, name)))
                .ToArray();
            if (missing.Length > 0)
            {
                return ValidationResult.Fail(
                    action,
                    $"Missing required parameters for '{action}': {string.Join(", ", missing)}",
                    "invalid_arguments");
            }
        }

        foreach (var name in new[] { "guild_id", "channel_id", "user_id", "role_id", "message_id", "before", "after" })
        {
            var value = String(call.Arguments, name);
            if (!string.IsNullOrWhiteSpace(value) && !IsSnowflake(value))
            {
                return ValidationResult.Fail(
                    action,
                    $"Parameter '{name}' must be a Discord snowflake ID.",
                    "invalid_arguments");
            }
        }

        if (string.Equals(action, "search_members", StringComparison.Ordinal)
            && String(call.Arguments, "query")!.Length > 100)
        {
            return ValidationResult.Fail(
                action,
                "Parameter 'query' must not exceed 100 characters.",
                "invalid_arguments");
        }

        if (string.Equals(action, "create_thread", StringComparison.Ordinal))
        {
            var name = String(call.Arguments, "name")!;
            if (name.Length is < 1 or > 100)
            {
                return ValidationResult.Fail(
                    action,
                    "Thread name must contain 1 to 100 characters.",
                    "invalid_arguments");
            }

            var duration = Integer(call.Arguments, "auto_archive_duration", 1440, int.MinValue, int.MaxValue);
            if (!ArchiveDurations.Contains(duration))
            {
                return ValidationResult.Fail(
                    action,
                    "auto_archive_duration must be one of 60, 1440, 4320, or 10080.",
                    "invalid_arguments");
            }
        }

        return ValidationResult.Ok(action);
    }

    private string? ResolveToken()
    {
        try
        {
            var token = _tokenResolver();
            return string.IsNullOrWhiteSpace(token) ? null : token.Trim();
        }
        catch
        {
            return null;
        }
    }

    private bool IsConfigured(string action) =>
        _configuredAllowlist is null || _configuredAllowlist.Contains(action);

    internal static HashSet<string>? ParseActionAllowlist(object? raw)
    {
        if (raw is null || raw is string { Length: 0 })
        {
            return null;
        }

        IEnumerable<string> names;
        if (raw is string text)
        {
            names = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        }
        else if (raw is IEnumerable sequence)
        {
            names = sequence.Cast<object?>()
                .Select(item => Convert.ToString(item, CultureInfo.InvariantCulture)?.Trim())
                .Where(item => !string.IsNullOrWhiteSpace(item))!;
        }
        else
        {
            return null;
        }

        var known = new HashSet<string>(AllActionNames, StringComparer.Ordinal);
        return new HashSet<string>(names.Where(known.Contains), StringComparer.Ordinal);
    }

    private static JsonObject BuildSchema(IReadOnlyList<string> actions, bool admin)
    {
        var manifest = string.Join(
            '\n',
            actions.Select(action =>
            {
                var entry = ActionManifest[action];
                return $"  {action}{entry.Signature} — {entry.Description}";
            }));
        var description = admin
            ? "Manage a Discord server via the REST API.\n\nAvailable actions:\n" + manifest +
              "\n\nCall list_guilds first to discover guild IDs. Per-guild permission failures include remediation guidance."
            : "Read and participate in a Discord server.\n\nAvailable actions:\n" + manifest +
              "\n\nUse channel IDs from the conversation context; search_members finds users by name prefix.";

        return new JsonObject
        {
            ["description"] = description,
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["action"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray(
                            actions.Select(action => (JsonNode?)JsonValue.Create(action)).ToArray()),
                    },
                    ["guild_id"] = StringProperty("Discord server (guild) ID."),
                    ["channel_id"] = StringProperty("Discord channel ID."),
                    ["user_id"] = StringProperty("Discord user ID."),
                    ["role_id"] = StringProperty("Discord role ID."),
                    ["message_id"] = StringProperty("Discord message ID."),
                    ["query"] = StringProperty("Member name prefix for search_members."),
                    ["name"] = StringProperty("New thread name for create_thread."),
                    ["limit"] = new JsonObject
                    {
                        ["type"] = "integer",
                        ["minimum"] = 1,
                        ["maximum"] = 100,
                        ["description"] = "Maximum result count for fetch_messages or search_members.",
                    },
                    ["before"] = StringProperty("Snowflake ID for reverse message pagination."),
                    ["after"] = StringProperty("Snowflake ID for forward message pagination."),
                    ["auto_archive_duration"] = new JsonObject
                    {
                        ["type"] = "integer",
                        ["enum"] = new JsonArray(60, 1440, 4320, 10080),
                        ["description"] = "Thread archive duration in minutes (default 1440).",
                    },
                },
                ["required"] = new JsonArray("action"),
            },
        };
    }

    private static JsonObject StringProperty(string description) => new()
    {
        ["type"] = "string",
        ["description"] = description,
    };

    private static IReadOnlyList<(string Key, string? Value)> MessageQuery(JsonObject arguments)
    {
        var result = new List<(string, string?)>
        {
            ("limit", Integer(arguments, "limit", 50, 1, 100).ToString(CultureInfo.InvariantCulture)),
        };
        if (!string.IsNullOrWhiteSpace(String(arguments, "before")))
        {
            result.Add(("before", String(arguments, "before")));
        }
        if (!string.IsNullOrWhiteSpace(String(arguments, "after")))
        {
            result.Add(("after", String(arguments, "after")));
        }
        return result;
    }

    private static string ThreadPath(string channelId, string? messageId) =>
        string.IsNullOrWhiteSpace(messageId)
            ? $"channels/{channelId}/threads"
            : $"channels/{channelId}/messages/{messageId}/threads";

    private static JsonObject ThreadBody(JsonObject arguments, string? messageId)
    {
        var body = new JsonObject
        {
            ["name"] = String(arguments, "name"),
            ["auto_archive_duration"] = Integer(
                arguments,
                "auto_archive_duration",
                1440,
                int.MinValue,
                int.MaxValue),
        };
        if (string.IsNullOrWhiteSpace(messageId))
        {
            body["type"] = 11;
        }
        return body;
    }

    private static Uri BuildUri(
        Uri baseUri,
        string path,
        IReadOnlyList<(string Key, string? Value)>? query)
    {
        var builder = new UriBuilder(new Uri(baseUri, path.TrimStart('/')));
        if (query is { Count: > 0 })
        {
            builder.Query = string.Join(
                "&",
                query.Where(item => item.Value is not null)
                    .Select(item =>
                        $"{Uri.EscapeDataString(item.Key)}={Uri.EscapeDataString(item.Value!)}"));
        }
        return builder.Uri;
    }

    private Uri BuildUri(
        string path,
        IReadOnlyList<(string Key, string? Value)>? query) =>
        BuildUri(_apiBaseUri, path, query);

    private static Uri NormalizeBaseUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentException("Discord API base URI must be absolute HTTP(S).", nameof(uri));
        }

        var text = uri.AbsoluteUri;
        return text.EndsWith("/", StringComparison.Ordinal) ? uri : new Uri(text + "/");
    }

    private static JsonObject ProjectGuilds(JsonNode? node)
    {
        var array = RequireArray(node, "guild list");
        var guilds = new JsonArray();
        foreach (var item in array.OfType<JsonObject>())
        {
            guilds.Add(new JsonObject
            {
                ["id"] = Copy(item, "id"),
                ["name"] = Copy(item, "name"),
                ["icon"] = Copy(item, "icon"),
                ["owner"] = CopyOr(item, "owner", false),
                ["permissions"] = Copy(item, "permissions"),
            });
        }
        return Counted("guilds", guilds);
    }

    private static JsonObject ProjectServer(JsonNode? node)
    {
        var item = RequireObject(node, "server");
        return new JsonObject
        {
            ["id"] = Copy(item, "id"),
            ["name"] = Copy(item, "name"),
            ["description"] = Copy(item, "description"),
            ["icon"] = Copy(item, "icon"),
            ["owner_id"] = Copy(item, "owner_id"),
            ["member_count"] = Copy(item, "approximate_member_count"),
            ["online_count"] = Copy(item, "approximate_presence_count"),
            ["features"] = CopyOr(item, "features", new JsonArray()),
            ["premium_tier"] = Copy(item, "premium_tier"),
            ["premium_subscription_count"] = Copy(item, "premium_subscription_count"),
            ["verification_level"] = Copy(item, "verification_level"),
        };
    }

    private static JsonObject ProjectChannels(JsonNode? node)
    {
        var array = RequireArray(node, "channel list");
        var categories = new Dictionary<string, ChannelCategory>(StringComparer.Ordinal);
        foreach (var channel in array.OfType<JsonObject>())
        {
            if (Integer(channel, "type", -1, int.MinValue, int.MaxValue) != 4)
            {
                continue;
            }

            var id = String(channel, "id");
            if (id is not null)
            {
                categories[id] = new ChannelCategory(
                    id,
                    String(channel, "name") ?? string.Empty,
                    Integer(channel, "position", 0, int.MinValue, int.MaxValue));
            }
        }

        var uncategorized = new List<(int Position, JsonObject Value)>();
        foreach (var channel in array.OfType<JsonObject>())
        {
            var type = Integer(channel, "type", -1, int.MinValue, int.MaxValue);
            if (type == 4)
            {
                continue;
            }

            var position = Integer(channel, "position", 0, int.MinValue, int.MaxValue);
            var value = new JsonObject
            {
                ["id"] = Copy(channel, "id"),
                ["name"] = CopyOr(channel, "name", string.Empty),
                ["type"] = ChannelType(type),
                ["position"] = position,
                ["topic"] = Copy(channel, "topic"),
                ["nsfw"] = CopyOr(channel, "nsfw", false),
            };
            var parent = String(channel, "parent_id");
            if (parent is not null && categories.TryGetValue(parent, out var category))
            {
                category.Channels.Add((position, value));
            }
            else
            {
                uncategorized.Add((position, value));
            }
        }

        var groups = new JsonArray();
        if (uncategorized.Count > 0)
        {
            groups.Add(new JsonObject
            {
                ["category"] = null,
                ["channels"] = ToSortedArray(uncategorized),
            });
        }
        foreach (var category in categories.Values.OrderBy(item => item.Position))
        {
            groups.Add(new JsonObject
            {
                ["category"] = new JsonObject
                {
                    ["id"] = category.Id,
                    ["name"] = category.Name,
                },
                ["channels"] = ToSortedArray(category.Channels),
            });
        }

        return new JsonObject
        {
            ["channel_groups"] = groups,
            ["total_channels"] = uncategorized.Count + categories.Values.Sum(item => item.Channels.Count),
        };
    }

    private static JsonArray ToSortedArray(IEnumerable<(int Position, JsonObject Value)> values)
    {
        var array = new JsonArray();
        foreach (var item in values.OrderBy(item => item.Position))
        {
            array.Add(item.Value);
        }
        return array;
    }

    private static JsonObject ProjectChannel(JsonNode? node)
    {
        var item = RequireObject(node, "channel");
        return new JsonObject
        {
            ["id"] = Copy(item, "id"),
            ["name"] = Copy(item, "name"),
            ["type"] = ChannelType(Integer(item, "type", -1, int.MinValue, int.MaxValue)),
            ["guild_id"] = Copy(item, "guild_id"),
            ["topic"] = Copy(item, "topic"),
            ["nsfw"] = CopyOr(item, "nsfw", false),
            ["position"] = Copy(item, "position"),
            ["parent_id"] = Copy(item, "parent_id"),
            ["rate_limit_per_user"] = CopyOr(item, "rate_limit_per_user", 0),
            ["last_message_id"] = Copy(item, "last_message_id"),
        };
    }

    private static JsonObject ProjectRoles(JsonNode? node)
    {
        var array = RequireArray(node, "role list");
        var roles = new JsonArray();
        foreach (var role in array.OfType<JsonObject>()
            .OrderByDescending(item => Integer(item, "position", 0, int.MinValue, int.MaxValue)))
        {
            var color = Integer(role, "color", 0, int.MinValue, int.MaxValue);
            roles.Add(new JsonObject
            {
                ["id"] = Copy(role, "id"),
                ["name"] = Copy(role, "name"),
                ["color"] = color == 0 ? null : $"#{color:x6}",
                ["position"] = CopyOr(role, "position", 0),
                ["mentionable"] = CopyOr(role, "mentionable", false),
                ["managed"] = CopyOr(role, "managed", false),
                ["member_count"] = Copy(role, "member_count"),
                ["hoist"] = CopyOr(role, "hoist", false),
            });
        }
        return Counted("roles", roles);
    }

    private static JsonObject ProjectMember(JsonNode? node)
    {
        var member = RequireObject(node, "member");
        var user = member["user"] as JsonObject ?? new JsonObject();
        return new JsonObject
        {
            ["user_id"] = Copy(user, "id"),
            ["username"] = Copy(user, "username"),
            ["display_name"] = Copy(user, "global_name"),
            ["nickname"] = Copy(member, "nick"),
            ["avatar"] = Copy(user, "avatar"),
            ["bot"] = CopyOr(user, "bot", false),
            ["roles"] = CopyOr(member, "roles", new JsonArray()),
            ["joined_at"] = Copy(member, "joined_at"),
            ["premium_since"] = Copy(member, "premium_since"),
        };
    }

    private static JsonObject ProjectMembers(JsonNode? node)
    {
        var array = RequireArray(node, "member search");
        var members = new JsonArray();
        foreach (var member in array.OfType<JsonObject>())
        {
            var user = member["user"] as JsonObject ?? new JsonObject();
            members.Add(new JsonObject
            {
                ["user_id"] = Copy(user, "id"),
                ["username"] = Copy(user, "username"),
                ["display_name"] = Copy(user, "global_name"),
                ["nickname"] = Copy(member, "nick"),
                ["bot"] = CopyOr(user, "bot", false),
                ["roles"] = CopyOr(member, "roles", new JsonArray()),
            });
        }
        return Counted("members", members);
    }

    private static JsonObject ProjectMessages(JsonNode? node)
    {
        var array = RequireArray(node, "message list");
        var messages = new JsonArray();
        foreach (var message in array.OfType<JsonObject>())
        {
            var author = message["author"] as JsonObject ?? new JsonObject();
            var attachments = new JsonArray();
            foreach (var attachment in (message["attachments"] as JsonArray ?? []).OfType<JsonObject>())
            {
                attachments.Add(new JsonObject
                {
                    ["filename"] = Copy(attachment, "filename"),
                    ["url"] = Copy(attachment, "url"),
                    ["size"] = Copy(attachment, "size"),
                });
            }

            var reactions = new JsonArray();
            foreach (var reaction in (message["reactions"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var emoji = reaction["emoji"] as JsonObject ?? new JsonObject();
                reactions.Add(new JsonObject
                {
                    ["emoji"] = Copy(emoji, "name"),
                    ["count"] = CopyOr(reaction, "count", 0),
                });
            }

            messages.Add(new JsonObject
            {
                ["id"] = Copy(message, "id"),
                ["content"] = CopyOr(message, "content", string.Empty),
                ["author"] = new JsonObject
                {
                    ["id"] = Copy(author, "id"),
                    ["username"] = Copy(author, "username"),
                    ["display_name"] = Copy(author, "global_name"),
                    ["bot"] = CopyOr(author, "bot", false),
                },
                ["timestamp"] = Copy(message, "timestamp"),
                ["edited_timestamp"] = Copy(message, "edited_timestamp"),
                ["attachments"] = attachments,
                ["reactions"] = reactions,
                ["pinned"] = CopyOr(message, "pinned", false),
            });
        }
        return Counted("messages", messages);
    }

    private static JsonObject ProjectPins(JsonNode? node)
    {
        var array = RequireArray(node, "pin list");
        var pins = new JsonArray();
        foreach (var message in array.OfType<JsonObject>())
        {
            var author = message["author"] as JsonObject ?? new JsonObject();
            var content = String(message, "content") ?? string.Empty;
            pins.Add(new JsonObject
            {
                ["id"] = Copy(message, "id"),
                ["content"] = content.Length <= 200 ? content : content[..200],
                ["author"] = Copy(author, "username"),
                ["timestamp"] = Copy(message, "timestamp"),
            });
        }
        return Counted("pinned_messages", pins);
    }

    private static JsonObject ProjectThread(JsonNode? node)
    {
        var thread = RequireObject(node, "thread");
        if (String(thread, "id") is null)
        {
            throw new DiscordApiException(
                (int)HttpStatusCode.BadGateway,
                "Discord API thread response did not include an id.");
        }
        return new JsonObject
        {
            ["success"] = true,
            ["thread_id"] = Copy(thread, "id"),
            ["name"] = Copy(thread, "name"),
        };
    }

    private static JsonObject Counted(string property, JsonArray values) => new()
    {
        [property] = values,
        ["count"] = values.Count,
    };

    private static JsonArray RequireArray(JsonNode? node, string label) =>
        node as JsonArray ?? throw new DiscordApiException(
            (int)HttpStatusCode.BadGateway,
            $"Discord API returned an invalid {label} response.");

    private static JsonObject RequireObject(JsonNode? node, string label) =>
        node as JsonObject ?? throw new DiscordApiException(
            (int)HttpStatusCode.BadGateway,
            $"Discord API returned an invalid {label} response.");

    private static JsonNode? Copy(JsonObject source, string property) =>
        source[property]?.DeepClone();

    private static JsonNode CopyOr(JsonObject source, string property, object fallback) =>
        source[property]?.DeepClone() ?? JsonValue.Create(fallback)!;

    private static JsonNode CopyOr(JsonObject source, string property, JsonNode fallback) =>
        source[property]?.DeepClone() ?? fallback.DeepClone();

    private static string? String(JsonObject source, string property)
    {
        if (source[property] is not JsonValue value)
        {
            return null;
        }
        return value.TryGetValue<string>(out var text) ? text : null;
    }

    private static int Integer(
        JsonObject source,
        string property,
        int fallback,
        int minimum,
        int maximum)
    {
        if (source[property] is not JsonValue value)
        {
            return fallback;
        }

        int parsed;
        if (value.TryGetValue<int>(out var integer))
        {
            parsed = integer;
        }
        else if (value.TryGetValue<long>(out var longInteger)
            && longInteger is >= int.MinValue and <= int.MaxValue)
        {
            parsed = (int)longInteger;
        }
        else if (value.TryGetValue<string>(out var text)
            && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out integer))
        {
            parsed = integer;
        }
        else
        {
            return fallback;
        }

        return Math.Clamp(parsed, minimum, maximum);
    }

    private static string ChannelType(int type) =>
        ChannelTypeNames.TryGetValue(type, out var name) ? name : $"unknown({type})";

    private static bool IsSnowflake(string value) =>
        value.Length is >= 1 and <= 20 && value.All(character => character is >= '0' and <= '9');

    private static string ApprovalTarget(JsonObject arguments)
    {
        var ids = new[] { "guild_id", "channel_id", "user_id", "role_id", "message_id" }
            .Select(name => (Name: name, Value: String(arguments, name)))
            .Where(item => !string.IsNullOrWhiteSpace(item.Value))
            .Select(item => $"{item.Name}={item.Value}")
            .ToArray();
        return ids.Length == 0 ? "Discord server" : string.Join("; ", ids);
    }

    private static string EnrichForbidden(string action, string body)
    {
        var prefix = $"Discord API 403 (forbidden) on '{action}'.";
        var hint = ForbiddenHints.GetValueOrDefault(action);
        var raw = string.IsNullOrWhiteSpace(body) ? string.Empty : $" (Raw: {body})";
        return hint is null ? prefix + raw : $"{prefix} {hint}{raw}";
    }

    private static ToolResult Success(JsonObject payload, string action, string token)
    {
        var content = RedactToken(payload.ToJsonString(), token);
        if (content.Length > MaximumResultCharacters)
        {
            return Error(
                $"Discord API projected result exceeded {MaximumResultCharacters} characters.",
                action,
                "response_too_large",
                token);
        }

        return new ToolResult(content, EventPayload: Event(action));
    }

    private static ToolResult Error(
        string message,
        string? action,
        string errorType,
        string? token = null)
    {
        var payload = new JsonObject
        {
            ["error"] = RedactToken(message, token),
            ["error_type"] = errorType,
            ["integration"] = "discord",
        };
        if (!string.IsNullOrWhiteSpace(action))
        {
            payload["action"] = action;
        }
        return new ToolResult(
            payload.ToJsonString(),
            IsError: true,
            EventPayload: Event(action));
    }

    private static JsonObject Event(string? action)
    {
        var payload = new JsonObject
        {
            ["integration"] = "discord",
            ["untrusted_source"] = true,
        };
        if (!string.IsNullOrWhiteSpace(action))
        {
            payload["action"] = action;
        }
        return payload;
    }

    private static string RedactToken(string value, string? token) =>
        SharedTrust.SecretRedactor.RedactKnownValue(value, token);

    private sealed record ChannelCategory(string Id, string Name, int Position)
    {
        public List<(int Position, JsonObject Value)> Channels { get; } = [];
    }

    private sealed record ValidationResult(
        string? Action,
        string? Error,
        string? ErrorType)
    {
        public static ValidationResult Ok(string action) => new(action, null, null);

        public static ValidationResult Fail(string? action, string error, string errorType) =>
            new(action, error, errorType);
    }

    private sealed class DiscordApiException(int statusCode, string body) : Exception
    {
        public int StatusCode { get; } = statusCode;

        public string Body { get; } = body;
    }

    private sealed class ResponseBodyTooLargeException : Exception;
}
