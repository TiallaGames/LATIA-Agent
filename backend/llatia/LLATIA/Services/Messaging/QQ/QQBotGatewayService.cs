using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using LLATIA.Agent.Recovery;
using LLATIA.Services.Agent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LLATIA.Services.Messaging.QQ;

public sealed partial class QQBotGatewayService : BackgroundService
{
    private const int InboundQueueCapacity = 32 * 4;
    private const int MaximumGatewayPayloadBytes = 1024 * 1024;
    private static readonly TimeSpan SeenMessageWindow = TimeSpan.FromMinutes(10);
    private static readonly int[] FatalCloseCodes =
        [4001, 4002, 4010, 4011, 4012, 4013, 4014, 4914, 4915];

    private readonly AgentEngineHost _host;
    private readonly IExternalMessageDeliveryLedger _deliveryLedger;
    private readonly ILogger<QQBotGatewayService> _logger;
    private readonly SemaphoreSlim _webSocketSendGate = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _seenMessages = new(StringComparer.Ordinal);
    private long? _lastSequence;
    private string? _sessionId;

    public QQBotGatewayService(
        AgentEngineHost host,
        IExternalMessageDeliveryLedger deliveryLedger,
        ILogger<QQBotGatewayService> logger)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _deliveryLedger = deliveryLedger ?? throw new ArgumentNullException(nameof(deliveryLedger));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        QQBotOptions options;
        try
        {
            options = await QQBotOptions.LoadAsync(_host.Home, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            _logger.LogError(
                "QQ Bot configuration could not be loaded ({ErrorType}).",
                exception.GetType().Name);
            return;
        }

        if (!options.Enabled)
        {
            _logger.LogDebug("QQ Bot gateway is disabled.");
            return;
        }

        if (!_host.IsReady)
        {
            _logger.LogWarning("QQ Bot gateway was not started because the Agent host is disabled.");
            return;
        }

        if (string.IsNullOrWhiteSpace(options.AppId) || string.IsNullOrWhiteSpace(options.ClientSecret))
        {
            _logger.LogError("QQ Bot gateway requires QQ_APP_ID and QQ_CLIENT_SECRET.");
            return;
        }

        if (options.AllowedUsers.Count == 0
            && (options.AllowedGroups.Count == 0 || options.GroupAllowedUsers.Count == 0))
        {
            _logger.LogWarning("QQ Bot gateway has no effective allowlist; all inbound messages will be ignored.");
        }

        var queue = Channel.CreateBounded<QQInboundMessage>(
            new BoundedChannelOptions(InboundQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
            });
        await using var api = new QQBotApiClient(options);
        _logger.LogInformation("QQ Bot gateway starting for app {AppFingerprint}.", Fingerprint(options.AppId));
        var gatewayReady = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            await Task.WhenAll(
                RunGatewayLoopAsync(api, options, queue.Writer, gatewayReady, stoppingToken),
                RunMessageWorkerAsync(api, options, queue.Reader, stoppingToken),
                RecoverPendingRepliesWhenReadyAsync(
                    api,
                    options,
                    gatewayReady.Task,
                    stoppingToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            queue.Writer.TryComplete();
            _logger.LogInformation("QQ Bot gateway stopped.");
        }
    }

    public override void Dispose()
    {
        _webSocketSendGate.Dispose();
        base.Dispose();
    }

    private async Task RunGatewayLoopAsync(
        QQBotApiClient api,
        QQBotOptions options,
        ChannelWriter<QQInboundMessage> writer,
        TaskCompletionSource<bool> gatewayReady,
        CancellationToken cancellationToken)
    {
        var failedAttempts = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var connectedFor = Stopwatch.StartNew();
                var rateLimited = false;
                try
                {
                    await RunConnectionAsync(
                            api,
                            options,
                            writer,
                            gatewayReady,
                            cancellationToken)
                        .ConfigureAwait(false);
                    throw new QQGatewayClosedException(null, "Gateway connection ended.");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (QQGatewayClosedException exception) when (
                    exception.CloseCode is { } code && FatalCloseCodes.Contains(code))
                {
                    _logger.LogError("QQ Bot gateway stopped after fatal close code {CloseCode}.", exception.CloseCode);
                    return;
                }
                catch (QQGatewayClosedException exception)
                {
                    ApplyCloseRecovery(api, exception.CloseCode);
                    rateLimited = exception.CloseCode == 4008;
                    _logger.LogWarning(
                        "QQ Bot gateway disconnected (code {CloseCode}); reconnecting.",
                        exception.CloseCode);
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(
                        "QQ Bot gateway transport failed ({ErrorType}); reconnecting.",
                        exception.GetType().Name);
                }

                failedAttempts = connectedFor.Elapsed >= TimeSpan.FromSeconds(30) ? 0 : failedAttempts + 1;
                var exponent = Math.Min(failedAttempts - 1, 5);
                var seconds = rateLimited
                    ? 60
                    : Math.Min(60, 2 * (1 << Math.Max(0, exponent)));
                await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            gatewayReady.TrySetResult(false);
            writer.TryComplete();
        }
    }

    private async Task RunConnectionAsync(
        QQBotApiClient api,
        QQBotOptions options,
        ChannelWriter<QQInboundMessage> writer,
        TaskCompletionSource<bool> gatewayReady,
        CancellationToken cancellationToken)
    {
        var gatewayUri = await api.GetGatewayUriAsync(cancellationToken).ConfigureAwait(false);
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("User-Agent", "LLATIA-QQBot/1.0");
        using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(20));
            await socket.ConnectAsync(gatewayUri, connectTimeout.Token).ConfigureAwait(false);
        }

        _logger.LogInformation("QQ Bot WebSocket connected.");
        CancellationTokenSource? heartbeatCancellation = null;
        Task? heartbeat = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var payload = await ReceiveTextAsync(socket, cancellationToken).ConfigureAwait(false);
                using var document = JsonDocument.Parse(payload);
                var root = document.RootElement;
                var op = root.TryGetProperty("op", out var opElement) && opElement.TryGetInt32(out var parsedOp)
                    ? parsedOp
                    : -1;
                if (root.TryGetProperty("s", out var sequenceElement)
                    && sequenceElement.TryGetInt64(out var sequence)
                    && (_lastSequence is null || sequence > _lastSequence))
                {
                    _lastSequence = sequence;
                }

                switch (op)
                {
                    case 10:
                        var serverMilliseconds = ReadHeartbeatMilliseconds(root);
                        await AuthenticateWebSocketAsync(api, socket, cancellationToken).ConfigureAwait(false);
                        heartbeatCancellation?.Cancel();
                        if (heartbeat is not null)
                        {
                            await IgnoreCancellationAsync(heartbeat).ConfigureAwait(false);
                        }

                        heartbeatCancellation?.Dispose();
                        heartbeatCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        var heartbeatInterval = TimeSpan.FromMilliseconds(serverMilliseconds * 0.8);
                        heartbeat = RunHeartbeatAsync(
                            socket,
                            heartbeatInterval,
                            heartbeatCancellation.Token);
                        break;

                    case 0:
                        HandleDispatch(root, options, writer, gatewayReady);
                        break;

                    case 7:
                        throw new QQGatewayClosedException(null, "Server requested reconnect.");

                    case 9:
                        var resumable = root.TryGetProperty("d", out var resumableElement)
                            && resumableElement.ValueKind == JsonValueKind.True;
                        if (!resumable)
                        {
                            _sessionId = null;
                            _lastSequence = null;
                        }

                        throw new QQGatewayClosedException(null, "Gateway rejected the session.");
                }
            }
        }
        finally
        {
            heartbeatCancellation?.Cancel();
            if (heartbeat is not null)
            {
                await IgnoreCancellationAsync(heartbeat).ConfigureAwait(false);
            }

            heartbeatCancellation?.Dispose();
        }
    }

    private void HandleDispatch(
        JsonElement root,
        QQBotOptions options,
        ChannelWriter<QQInboundMessage> writer,
        TaskCompletionSource<bool> gatewayReady)
    {
        var eventType = root.TryGetProperty("t", out var typeElement)
            ? typeElement.GetString()
            : null;
        if (!root.TryGetProperty("d", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (string.Equals(eventType, "READY", StringComparison.Ordinal))
        {
            _sessionId = ReadString(data, "session_id");
            gatewayReady.TrySetResult(true);
            _logger.LogInformation("QQ Bot gateway ready.");
            return;
        }

        if (string.Equals(eventType, "RESUMED", StringComparison.Ordinal))
        {
            gatewayReady.TrySetResult(true);
            _logger.LogInformation("QQ Bot gateway session resumed.");
            return;
        }

        var message = eventType switch
        {
            "C2C_MESSAGE_CREATE" => ParseDirectMessage(data, options),
            "GROUP_AT_MESSAGE_CREATE" => ParseGroupMessage(data, options),
            _ => null,
        };
        if (message is null || IsDuplicate(message.MessageId))
        {
            return;
        }

        if (!writer.TryWrite(message))
        {
            _logger.LogWarning(
                "QQ inbound queue is full; message {MessageFingerprint} was dropped.",
                Fingerprint(message.MessageId));
        }
    }

    private async Task RunMessageWorkerAsync(
        QQBotApiClient api,
        QQBotOptions options,
        ChannelReader<QQInboundMessage> reader,
        CancellationToken cancellationToken)
    {
        await foreach (var message in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            ExternalMessageReply reply;
            try
            {
                reply = await ((IExternalMessageAgent)_host).ReplyAsync(
                    new ExternalMessageRequest
                    {
                        Platform = "qq",
                        AccountId = options.AppId,
                        ConversationId = message.ConversationId,
                        ConversationType = message.ConversationType == QQConversationType.Direct
                            ? "direct"
                            : "group",
                        SenderId = message.SenderId,
                        PlatformMessageId = message.MessageId,
                        Text = message.Content,
                        Title = $"QQ {message.ConversationType.ToString().ToLowerInvariant()} {Fingerprint(message.ConversationId)}",
                        Personality = options.Personality,
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogError(
                    "QQ message {MessageFingerprint} failed ({ErrorType}).",
                    Fingerprint(message.MessageId),
                    exception.GetType().Name);
                try
                {
                    await SendReplyChunksAsync(
                        api,
                        options,
                        message,
                        "qq-failure-" + Fingerprint(message.MessageId),
                        "LLATIA 暂时无法完成回复，请稍后再试。",
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception sendException)
                {
                    _logger.LogWarning(
                        "QQ failure notice could not be sent ({ErrorType}).",
                        sendException.GetType().Name);
                }

                continue;
            }

            try
            {
                await SendReplyChunksAsync(
                        api,
                        options,
                        message,
                        reply.SessionId,
                        reply.Content,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    "QQ reply for message {MessageFingerprint} could not be delivered ({ErrorType}).",
                    Fingerprint(message.MessageId),
                    exception.GetType().Name);
            }
        }
    }

    private async Task SendReplyChunksAsync(
        QQBotApiClient api,
        QQBotOptions options,
        QQInboundMessage message,
        string sessionKey,
        string content,
        CancellationToken cancellationToken)
    {
        var chunks = SplitReply(
            content,
            options.MaximumReplyChunks,
            QQBotOptions.MaximumMessageCharacters - ExternalMessageDeliveryLedger.RecoveredReplyMarker.Length);
        if (chunks.Count == 0)
        {
            return;
        }

        IReadOnlyList<ExternalDeliveryRegistration> registrations;
        try
        {
            registrations = await _deliveryLedger.RegisterAsync(
                chunks.Select((chunk, index) => new ExternalDeliveryCreate
                {
                    SessionKey = sessionKey,
                    Platform = "qq",
                    AccountId = options.AppId,
                    DestinationId = message.ConversationId,
                    ConversationType = message.ConversationType == QQConversationType.Direct
                        ? "direct"
                        : "group",
                    PlatformMessageId = message.MessageId,
                    Content = chunk,
                    PartNumber = index + 1,
                    PartCount = chunks.Count,
                }).ToArray(),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                "QQ delivery ledger was unavailable ({ErrorType}); delivery was blocked for safety.",
                exception.GetType().Name);
            return;
        }

        for (var index = 0; index < chunks.Count; index++)
        {
            var registration = registrations[index];
            if (registration.Disposition != ExternalDeliveryDisposition.SendNow)
            {
                continue;
            }

            await SendRegisteredReplyAsync(
                    api,
                    message,
                    chunks[index],
                    index + 1,
                    registration.ObligationId,
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task RecoverPendingRepliesAsync(
        QQBotApiClient api,
        QQBotOptions options,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ExternalDeliveryRecovery> recoveries;
        try
        {
            recoveries = await _deliveryLedger.ClaimRecoverableAsync(
                "qq",
                options.AppId,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                "QQ delivery recovery could not inspect the ledger ({ErrorType}).",
                exception.GetType().Name);
            return;
        }

        foreach (var recovery in recoveries)
        {
            var conversationType = recovery.ConversationType switch
            {
                "direct" => QQConversationType.Direct,
                "group" => QQConversationType.Group,
                _ => (QQConversationType?)null,
            };
            if (conversationType is null)
            {
                try
                {
                    await _deliveryLedger.MarkAttemptingAsync(
                        recovery.ObligationId,
                        cancellationToken).ConfigureAwait(false);
                    await TryMarkFailedAsync(
                        recovery.ObligationId,
                        "invalid_conversation_type",
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        "Invalid QQ recovery metadata could not be checkpointed ({ErrorType}).",
                        exception.GetType().Name);
                }

                continue;
            }

            var content = recovery.NeedsRecoveryMarker
                ? PrefixRecoveryMarker(recovery.Content, QQBotOptions.MaximumMessageCharacters)
                : recovery.Content;
            var message = new QQInboundMessage(
                recovery.PlatformMessageId,
                recovery.DestinationId,
                SenderId: string.Empty,
                conversationType.Value,
                Content: string.Empty);
            try
            {
                await SendRegisteredReplyAsync(
                        api,
                        message,
                        content,
                        recovery.PartNumber,
                        recovery.ObligationId,
                        cancellationToken)
                    .ConfigureAwait(false);
                _logger.LogInformation(
                    "Recovered QQ reply part {PartNumber}/{PartCount} after restart.",
                    recovery.PartNumber,
                    recovery.PartCount);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    "Recovered QQ reply part {PartNumber}/{PartCount} failed ({ErrorType}).",
                    recovery.PartNumber,
                    recovery.PartCount,
                    exception.GetType().Name);
            }
        }
    }

    private async Task RecoverPendingRepliesWhenReadyAsync(
        QQBotApiClient api,
        QQBotOptions options,
        Task<bool> gatewayReady,
        CancellationToken cancellationToken)
    {
        bool connected;
        try
        {
            connected = await gatewayReady.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (!connected)
        {
            return;
        }

        await RecoverPendingRepliesAsync(api, options, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendRegisteredReplyAsync(
        QQBotApiClient api,
        QQInboundMessage message,
        string content,
        int messageSequence,
        string obligationId,
        CancellationToken cancellationToken)
    {
        await _deliveryLedger.MarkAttemptingAsync(obligationId, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            RecoveryFaultInjector.Hit(RecoveryFaultInjector.GatewayBeforeSend);
            await api.SendReplyAsync(message, content, messageSequence, cancellationToken)
                .ConfigureAwait(false);
            RecoveryFaultInjector.Hit(RecoveryFaultInjector.GatewayAfterSend);
            await TryMarkDeliveredAsync(obligationId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await TryMarkFailedAsync(
                    obligationId,
                    exception.GetType().Name,
                    CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
    }

    private async Task TryMarkDeliveredAsync(
        string obligationId,
        CancellationToken cancellationToken)
    {
        try
        {
            await _deliveryLedger.MarkDeliveredAsync(obligationId, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                "QQ delivery confirmation checkpoint failed ({ErrorType}).",
                exception.GetType().Name);
        }
    }

    private async Task TryMarkFailedAsync(
        string obligationId,
        string errorCode,
        CancellationToken cancellationToken)
    {
        try
        {
            await _deliveryLedger.MarkFailedAsync(obligationId, errorCode, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                "QQ delivery failure checkpoint failed ({ErrorType}).",
                exception.GetType().Name);
        }
    }

    private async Task AuthenticateWebSocketAsync(
        QQBotApiClient api,
        ClientWebSocket socket,
        CancellationToken cancellationToken)
    {
        var token = await api.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        object payload = !string.IsNullOrWhiteSpace(_sessionId) && _lastSequence is not null
            ? new
            {
                op = 6,
                d = new
                {
                    token = $"QQBot {token}",
                    session_id = _sessionId,
                    seq = _lastSequence,
                },
            }
            : new
            {
                op = 2,
                d = new
                {
                    token = $"QQBot {token}",
                    intents = 1 << 25,
                    shard = new[] { 0, 1 },
                    properties = new Dictionary<string, string>
                    {
                        ["$os"] = OperatingSystem.IsWindows() ? "windows" : "desktop",
                        ["$browser"] = "llatia",
                        ["$device"] = "llatia",
                    },
                },
            };
        await SendWebSocketJsonAsync(socket, payload, cancellationToken).ConfigureAwait(false);
    }

    private async Task RunHeartbeatAsync(
        ClientWebSocket socket,
        TimeSpan interval,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
            await SendWebSocketJsonAsync(
                socket,
                new { op = 1, d = _lastSequence },
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SendWebSocketJsonAsync(
        ClientWebSocket socket,
        object payload,
        CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        await _webSocketSendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await socket.SendAsync(
                bytes,
                WebSocketMessageType.Text,
                endOfMessage: true,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _webSocketSendGate.Release();
        }
    }

    private static async Task<string> ReceiveTextAsync(
        ClientWebSocket socket,
        CancellationToken cancellationToken)
    {
        var writer = new ArrayBufferWriter<byte>(8 * 1024);
        while (true)
        {
            var result = await socket.ReceiveAsync(writer.GetMemory(8 * 1024), cancellationToken)
                .ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                throw new QQGatewayClosedException(
                    socket.CloseStatus is null ? null : (int)socket.CloseStatus.Value,
                    socket.CloseStatusDescription ?? "Gateway closed the connection.");
            }

            if (result.MessageType != WebSocketMessageType.Text)
            {
                throw new QQBotProtocolException("QQ gateway sent a non-text data frame.");
            }

            writer.Advance(result.Count);
            if (writer.WrittenCount > MaximumGatewayPayloadBytes)
            {
                throw new QQBotProtocolException("QQ gateway payload exceeded the safety limit.");
            }

            if (result.EndOfMessage)
            {
                return Encoding.UTF8.GetString(writer.WrittenSpan);
            }
        }
    }

    private static QQInboundMessage? ParseDirectMessage(JsonElement data, QQBotOptions options)
    {
        var messageId = ReadString(data, "id");
        var author = data.TryGetProperty("author", out var authorElement)
            ? authorElement
            : default;
        var userOpenId = ReadString(author, "user_openid");
        if (messageId.Length == 0 || userOpenId.Length == 0 || !options.AllowsDirect(userOpenId))
        {
            return null;
        }

        var content = BuildContent(data, stripBotMention: false, options.MaximumInputCharacters);
        return content.Length == 0
            ? null
            : new QQInboundMessage(
                messageId,
                userOpenId,
                userOpenId,
                QQConversationType.Direct,
                content);
    }

    private static QQInboundMessage? ParseGroupMessage(JsonElement data, QQBotOptions options)
    {
        var messageId = ReadString(data, "id");
        var groupOpenId = ReadString(data, "group_openid");
        var author = data.TryGetProperty("author", out var authorElement)
            ? authorElement
            : default;
        var memberOpenId = ReadString(author, "member_openid");
        if (messageId.Length == 0
            || groupOpenId.Length == 0
            || memberOpenId.Length == 0
            || !options.AllowsGroup(groupOpenId, memberOpenId))
        {
            return null;
        }

        var content = BuildContent(data, stripBotMention: true, options.MaximumInputCharacters);
        return content.Length == 0
            ? null
            : new QQInboundMessage(
                messageId,
                groupOpenId,
                memberOpenId,
                QQConversationType.Group,
                content);
    }

    private static string BuildContent(
        JsonElement data,
        bool stripBotMention,
        int maximumCharacters)
    {
        var content = ReadString(data, "content").Trim();
        if (stripBotMention)
        {
            content = StripBotMention(content, data);
        }

        if (data.TryGetProperty("attachments", out var attachments)
            && attachments.ValueKind == JsonValueKind.Array)
        {
            var lines = attachments.EnumerateArray()
                .Take(5)
                .Select(attachment =>
                {
                    var name = ReadString(attachment, "filename");
                    var type = ReadString(attachment, "content_type");
                    var url = ReadString(attachment, "url");
                    var label = name.Length > 0 ? name : type.Length > 0 ? type : "attachment";
                    return url.Length > 0 ? $"[QQ attachment: {label}] {url}" : $"[QQ attachment: {label}]";
                });
            content = string.Join('\n', new[] { content }.Concat(lines).Where(line => line.Length > 0));
        }

        return content.Length <= maximumCharacters ? content : content[..maximumCharacters];
    }

    private static string StripBotMention(string content, JsonElement data)
    {
        if (data.TryGetProperty("mentions", out var mentions)
            && mentions.ValueKind == JsonValueKind.Array)
        {
            foreach (var mention in mentions.EnumerateArray())
            {
                var isBot = mention.TryGetProperty("is_you", out var isYou)
                    && isYou.ValueKind == JsonValueKind.True;
                if (!isBot)
                {
                    continue;
                }

                var id = ReadString(mention, "member_openid");
                if (id.Length == 0)
                {
                    id = ReadString(mention, "id");
                }

                if (id.Length > 0)
                {
                    content = content.Replace($"<@{id}>", string.Empty, StringComparison.Ordinal)
                        .Replace($"<@!{id}>", string.Empty, StringComparison.Ordinal);
                }
            }
        }

        return LeadingMentionPattern().Replace(content, string.Empty).Trim();
    }

    private bool IsDuplicate(string messageId)
    {
        var now = DateTimeOffset.UtcNow;
        if (_seenMessages.Count >= 2_048)
        {
            var cutoff = now - SeenMessageWindow;
            foreach (var stale in _seenMessages.Where(pair => pair.Value < cutoff).Select(pair => pair.Key).ToArray())
            {
                _seenMessages.Remove(stale);
            }
        }

        if (_seenMessages.ContainsKey(messageId))
        {
            return true;
        }

        _seenMessages[messageId] = now;
        return false;
    }

    private void ApplyCloseRecovery(QQBotApiClient api, int? closeCode)
    {
        if (closeCode == 4004)
        {
            api.InvalidateAccessToken();
        }

        if (closeCode is 4006 or 4007
            || closeCode is >= 4900 and <= 4913)
        {
            _sessionId = null;
            _lastSequence = null;
        }
    }

    private static int ReadHeartbeatMilliseconds(JsonElement root)
    {
        if (root.TryGetProperty("d", out var data)
            && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("heartbeat_interval", out var interval)
            && interval.TryGetInt32(out var milliseconds))
        {
            return Math.Clamp(milliseconds, 10_000, 120_000);
        }

        return 30_000;
    }

    private static IReadOnlyList<string> SplitReply(
        string content,
        int maximumChunks,
        int maximumCharactersPerChunk = QQBotOptions.MaximumMessageCharacters)
    {
        var normalized = content?.Trim() ?? string.Empty;
        if (normalized.Length == 0)
        {
            return Array.Empty<string>();
        }

        var chunks = new List<string>(maximumChunks);
        var offset = 0;
        while (offset < normalized.Length && chunks.Count < maximumChunks)
        {
            var length = Math.Min(maximumCharactersPerChunk, normalized.Length - offset);
            if (length > 0
                && offset + length < normalized.Length
                && char.IsHighSurrogate(normalized[offset + length - 1]))
            {
                length--;
            }

            chunks.Add(normalized.Substring(offset, length));
            offset += length;
        }

        if (offset < normalized.Length)
        {
            const string suffix = "\n\n[回复因 QQ 长度限制已截断]";
            var last = chunks[^1];
            chunks[^1] = last[..Math.Min(last.Length, maximumCharactersPerChunk - suffix.Length)]
                + suffix;
        }

        return chunks;
    }

    private static string PrefixRecoveryMarker(string content, int maximumCharacters)
    {
        var marker = ExternalMessageDeliveryLedger.RecoveredReplyMarker;
        var available = Math.Max(0, maximumCharacters - marker.Length);
        var take = Math.Min(content.Length, available);
        if (take > 0 && take < content.Length && char.IsHighSurrogate(content[take - 1]))
        {
            take--;
        }

        return marker + content[..take];
    }

    private static string ReadString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()?.Trim() ?? string.Empty
                : string.Empty;

    private static string Fingerprint(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..8].ToLowerInvariant();

    private static async Task IgnoreCancellationAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [GeneratedRegex("^(?:<@!?[^>]+>|@\\S+)\\s*", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingMentionPattern();
}

internal enum QQConversationType
{
    Direct,
    Group,
}

internal sealed record QQInboundMessage(
    string MessageId,
    string ConversationId,
    string SenderId,
    QQConversationType ConversationType,
    string Content);

internal sealed class QQGatewayClosedException(int? closeCode, string message) : Exception(message)
{
    public int? CloseCode { get; } = closeCode;
}
