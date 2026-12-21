using System;
using LLATIA.Agent.Network;

namespace LLATIA.Services.Messaging.Platforms;

internal static class MessagePlatformAdapterFactory
{
    public static IMessagePlatformAdapter Create(
        MessageGatewayPlatformOptions options,
        IBrokeredHttpClientFactory networkClients)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(networkClients);
        var client = networkClients.CreateClient(new NetworkClientDescriptor
        {
            Purpose = NetworkPurpose.ToolConnector,
            ToolName = "messaging_" + options.PlatformId,
            ExecutionProfileId = "external-messaging-gateway",
            DataClassification = NetworkDataClassification.Credential,
            MaximumRedirectHops = 0,
            MaximumUploadBytes = 1L * 1024 * 1024,
            MaximumDownloadBytes = 4L * 1024 * 1024,
            AcceptedMimeTypes = ["application/json", "text/json", "text/plain"],
        });
        return options.PlatformId switch
        {
            "slack" => new SlackMessageAdapter(options, client),
            "telegram" => new TelegramMessageAdapter(options, client),
            "discord" => new DiscordMessageAdapter(options, client),
            _ => throw new NotSupportedException(
                $"Desktop messaging adapter '{options.PlatformId}' is not available."),
        };
    }
}
