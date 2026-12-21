using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Mcp;
using LLATIA.Agent.Providers;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace LLATIA.Services.Agent;

public sealed partial class AgentEngineHost
{
    public IReadOnlyList<McpServerStatus> McpConnectionStatus => _mcp?.Status ?? [];
    public IReadOnlyList<string> GetMcpToolNames(string server) => _tools?.GetToolNamesForToolset(McpNames.Toolset(server)) ?? [];
    private sealed class DesktopMcpClientInteractionHandler(AgentEngineHost host)
        : IMcpClientInteractionHandler
    {
        public Task<string?> AuthorizeAsync(
            string serverName,
            Uri authorizationUri,
            Uri redirectUri,
            CancellationToken cancellationToken)
            => DefaultMcpClientInteractionHandler.Instance.AuthorizeAsync(
                serverName,
                authorizationUri,
                redirectUri,
                cancellationToken);

        public async ValueTask<CreateMessageResult> SampleAsync(
            McpSamplingInvocation invocation,
            CreateMessageRequestParams request,
            CancellationToken cancellationToken)
        {
            var engine = await host.GetOrCreateEngineAsync(
                invocation.ExecutionContext.SessionId,
                cancellationToken).ConfigureAwait(false);
            var messages = ConvertSamplingMessages(request);
            var tools = ConvertSamplingTools(request.Tools);
            var sampled = await engine.SampleModelAsync(
                messages,
                tools,
                invocation.Configuration.Model,
                request.MaxTokens,
                request.Temperature,
                cancellationToken).ConfigureAwait(false);
            var content = new List<ContentBlock>();
            if (!string.IsNullOrEmpty(sampled.Text) || sampled.ToolCalls.Count == 0)
            {
                content.Add(new TextContentBlock { Text = sampled.Text });
            }

            foreach (var call in sampled.ToolCalls)
            {
                content.Add(new ToolUseContentBlock
                {
                    Id = call.Id,
                    Name = call.Name,
                    Input = JsonSerializer.SerializeToElement(call.Arguments),
                });
            }

            return new CreateMessageResult
            {
                Content = content,
                Model = sampled.Model,
                Role = Role.Assistant,
                StopReason = sampled.ToolCalls.Count > 0
                    ? "toolUse"
                    : MapStopReason(sampled.FinishReason),
            };
        }

        public async ValueTask<ElicitResult> ElicitAsync(
            McpElicitationInvocation invocation,
            ElicitRequestParams request,
            CancellationToken cancellationToken)
        {
            if (!string.IsNullOrWhiteSpace(request.Mode)
                && !request.Mode.Equals("form", StringComparison.OrdinalIgnoreCase))
            {
                return new ElicitResult { Action = "decline" };
            }

            var clarify = host._clarify
                ?? throw new McpException("The clarify interaction service is unavailable.");
            var schema = JsonSerializer.SerializeToNode(request.RequestedSchema) as JsonObject
                ?? new JsonObject();
            var properties = schema["properties"] as JsonObject ?? new JsonObject();
            var choices = EnumChoices(properties);
            var question = BuildElicitationQuestion(
                invocation.ServerName,
                request.Message,
                properties);
            var response = await clarify.RequestAsync(
                invocation.ExecutionContext.SessionId,
                question,
                choices,
                cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(response))
            {
                return new ElicitResult { Action = "cancel" };
            }

            var content = ParseElicitationContent(response, properties);
            return content is null
                ? new ElicitResult { Action = "cancel" }
                : new ElicitResult { Action = "accept", Content = content };
        }

        private static IReadOnlyList<ModelMessage> ConvertSamplingMessages(
            CreateMessageRequestParams request)
        {
            var result = new List<ModelMessage>();
            if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
            {
                result.Add(ModelMessage.Text("system", request.SystemPrompt));
            }

            foreach (var message in request.Messages ?? Array.Empty<SamplingMessage>())
            {
                var role = message.Role == Role.Assistant ? "assistant" : "user";
                var content = new JsonArray();
                var calls = new List<ModelToolCall>();
                var toolResults = new List<ModelMessage>();
                foreach (var block in message.Content ?? Array.Empty<ContentBlock>())
                {
                    switch (block)
                    {
                        case TextContentBlock text:
                            content.Add(new JsonObject
                            {
                                ["type"] = "text",
                                ["text"] = text.Text,
                            });
                            break;
                        case ImageContentBlock image when role == "user":
                            content.Add(new JsonObject
                            {
                                ["type"] = "image_url",
                                ["image_url"] = new JsonObject
                                {
                                    ["url"] = $"data:{image.MimeType};base64,{Convert.ToBase64String(image.Data.Span)}",
                                },
                            });
                            break;
                        case ToolUseContentBlock toolUse when role == "assistant":
                            calls.Add(new ModelToolCall(
                                toolUse.Id,
                                toolUse.Name,
                                JsonNode.Parse(toolUse.Input.GetRawText())));
                            break;
                        case ToolResultContentBlock toolResult:
                            toolResults.Add(new ModelMessage(
                                "tool",
                                JsonValue.Create(string.Join(
                                    "\n",
                                    (toolResult.Content ?? Array.Empty<ContentBlock>())
                                        .OfType<TextContentBlock>()
                                        .Select(item => item.Text))))
                            {
                                ToolCallId = toolResult.ToolUseId,
                            });
                            break;
                    }
                }

                if (content.Count > 0 || calls.Count > 0)
                {
                    result.Add(new ModelMessage(
                        role,
                        content.Count switch
                        {
                            0 => null,
                            1 when content[0] is JsonObject item
                                && item["type"]?.GetValue<string>() == "text" => item["text"]?.DeepClone(),
                            _ => content,
                        })
                    {
                        ToolCalls = calls,
                    });
                }

                result.AddRange(toolResults);
            }

            if (result.Count == 0)
            {
                throw new McpException("MCP sampling request contains no supported content.");
            }

            return result;
        }

        private static IReadOnlyList<JsonObject> ConvertSamplingTools(IList<Tool>? tools)
        {
            if (tools is null || tools.Count == 0)
            {
                return Array.Empty<JsonObject>();
            }

            return tools.Select(tool => new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description ?? string.Empty,
                    ["parameters"] = JsonNode.Parse(tool.InputSchema.GetRawText())
                        ?? new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject(),
                        },
                },
            }).ToArray();
        }

        private static string MapStopReason(string reason)
        {
            var normalized = reason.Trim().ToLowerInvariant();
            if (normalized.Contains("length", StringComparison.Ordinal)
                || normalized.Contains("max_token", StringComparison.Ordinal))
            {
                return "maxTokens";
            }

            return normalized.Contains("stop_sequence", StringComparison.Ordinal)
                ? "stopSequence"
                : "endTurn";
        }

        private static IReadOnlyList<string>? EnumChoices(JsonObject properties)
        {
            if (properties.Count != 1 || properties.First().Value is not JsonObject property
                || property["enum"] is not JsonArray values)
            {
                return null;
            }

            var choices = values
                .Select(value => value is JsonValue scalar && scalar.TryGetValue<string>(out var text)
                    ? text
                    : null)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Take(LLATIA.Agent.Tools.ClarifyToolService.MaxChoices)
                .Cast<string>()
                .ToArray();
            return choices.Length == 0 ? null : choices;
        }

        private static string BuildElicitationQuestion(
            string serverName,
            string? message,
            JsonObject properties)
        {
            var builder = new StringBuilder();
            builder.Append("MCP server '").Append(serverName).Append("' requests input.");
            if (!string.IsNullOrWhiteSpace(message))
            {
                builder.AppendLine().Append(message.Trim());
            }

            if (properties.Count > 0)
            {
                builder.AppendLine().Append("Fields: ");
                builder.Append(string.Join(
                    "; ",
                    properties.Select(pair =>
                    {
                        var item = pair.Value as JsonObject;
                        var description = item?["description"]?.GetValue<string>()
                            ?? item?["title"]?.GetValue<string>();
                        return string.IsNullOrWhiteSpace(description)
                            ? pair.Key
                            : $"{pair.Key} ({description})";
                    })));
                if (properties.Count > 1)
                {
                    builder.AppendLine().Append("Reply as a JSON object.");
                }
            }

            return builder.ToString()[..Math.Min(builder.Length, 4_000)];
        }

        private static IDictionary<string, JsonElement>? ParseElicitationContent(
            string response,
            JsonObject properties)
        {
            try
            {
                if (JsonNode.Parse(response) is JsonObject parsed)
                {
                    return parsed.ToDictionary(
                        pair => pair.Key,
                        pair => JsonSerializer.SerializeToElement(pair.Value),
                        StringComparer.Ordinal);
                }
            }
            catch (JsonException)
            {
            }

            if (properties.Count != 1)
            {
                return null;
            }

            var property = properties.First();
            var type = (property.Value as JsonObject)?["type"]?.GetValue<string>();
            object value = type?.ToLowerInvariant() switch
            {
                "boolean" when bool.TryParse(response, out var boolean) => boolean,
                "integer" when long.TryParse(response, out var integer) => integer,
                "number" when double.TryParse(
                    response,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var number) => number,
                _ => response,
            };
            return new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                [property.Key] = JsonSerializer.SerializeToElement(value),
            };
        }
    }
}
