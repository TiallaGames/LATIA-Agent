
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Tools;

namespace LLATIA.Agent.HomeAssistant;

public sealed partial class HomeAssistantToolService
{
    public const string TokenEnvironmentVariable = "HASS_TOKEN";
    public const string UrlEnvironmentVariable = "HASS_URL";
    public const int MaximumResponseBytes = 4 * 1024 * 1024;
    public const int MaximumResultCharacters = 2 * 1024 * 1024;

    private static readonly Uri DefaultBaseUri = new("http://homeassistant.local:8123/");
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly HashSet<string> BlockedDomains = new(
    [
        "shell_command", "command_line", "python_script", "pyscript", "hassio",
        "rest_command",
    ],
    StringComparer.Ordinal);

    private readonly HttpClient _httpClient;
    private readonly Func<string?> _tokenResolver;
    private readonly Func<string?> _urlResolver;
    private readonly IApprovalPipeline _approvals;

    public HomeAssistantToolService(
        HttpClient httpClient,
        Func<string?> tokenResolver,
        Func<string?> urlResolver,
        IApprovalPipeline approvals)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _tokenResolver = tokenResolver ?? throw new ArgumentNullException(nameof(tokenResolver));
        _urlResolver = urlResolver ?? throw new ArgumentNullException(nameof(urlResolver));
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
    }

    public void Register(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        Register(registry, "ha_list_entities", ListEntitiesSchema(), ParallelRead);
        Register(registry, "ha_get_state", GetStateSchema(), ParallelRead);
        Register(registry, "ha_list_services", ListServicesSchema(), ParallelRead);
        registry.Register(new ToolEntry(
            "ha_call_service",
            "homeassistant",
            CallServiceSchema(),
            ExecuteAsync,
            Check: _ => ResolveToken() is not null && ResolveBaseUri() is not null,
            IsAsync: true,
            RequiresEnvironment: [TokenEnvironmentVariable],
            Description: "Control an explicitly configured Home Assistant instance.",
            Emoji: "🏠",
            MaxResultSizeCharacters: MaximumResultCharacters,
            Preflight: PreflightAsync,
            Parallelism: ToolParallelismKind.Sequential));
    }

    private void Register(
        ToolRegistry registry,
        string name,
        JsonObject schema,
        ToolParallelismKind parallelism)
    {
        registry.Register(new ToolEntry(
            name,
            "homeassistant",
            schema,
            ExecuteAsync,
            Check: _ => ResolveToken() is not null && ResolveBaseUri() is not null,
            IsAsync: true,
            RequiresEnvironment: [TokenEnvironmentVariable],
            Description: schema["description"]?.GetValue<string>(),
            Emoji: "🏠",
            MaxResultSizeCharacters: MaximumResultCharacters,
            Parallelism: parallelism));
    }

    private static ToolParallelismKind ParallelRead => ToolParallelismKind.ParallelSafe;

    private async ValueTask<ToolResult?> PreflightAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var validation = ValidateServiceCall(call.Arguments);
        if (validation.Error is not null)
        {
            return validation.Error;
        }

        var target = string.IsNullOrWhiteSpace(validation.EntityId)
            ? $"{validation.Domain}.{validation.Service}"
            : $"{validation.Domain}.{validation.Service} → {validation.EntityId}";
        var decision = await _approvals.RequestAsync(
            new ApprovalRequest(
                context.SessionId,
                $"homeassistant:{validation.Domain}:{validation.Service}:{validation.EntityId ?? "*"}",
                "Call a Home Assistant service",
                target,
                IsCron: context.IsCron,
                AllowPermanent: true,
                ToolName: call.Name,
                ToolCallId: call.Id),
            cancellationToken).ConfigureAwait(false);
        return decision.Approved
            ? null
            : Error("approval_denied", decision.Message ?? "Home Assistant service call was not approved.");
    }

    private async ValueTask<ToolResult> ExecuteAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        _ = context;
        var token = ResolveToken();
        var baseUri = ResolveBaseUri();
        if (token is null || baseUri is null)
        {
            return Error(
                "homeassistant_unavailable",
                "Configure HASS_TOKEN and a valid HTTP(S) HASS_URL before using Home Assistant tools.");
        }

        try
        {
            var allowedArguments = call.Name switch
            {
                "ha_list_entities" => new HashSet<string>(["domain", "area"], StringComparer.Ordinal),
                "ha_get_state" => new HashSet<string>(["entity_id"], StringComparer.Ordinal),
                "ha_list_services" => new HashSet<string>(["domain"], StringComparer.Ordinal),
                "ha_call_service" => new HashSet<string>(
                    ["domain", "service", "entity_id", "data"],
                    StringComparer.Ordinal),
                _ => null,
            };
            if (allowedArguments is not null
                && call.Arguments.Any(pair => !allowedArguments.Contains(pair.Key)))
            {
                return Error(
                    "invalid_arguments",
                    $"{call.Name} contains an unsupported argument.");
            }

            return call.Name switch
            {
                "ha_list_entities" => await ListEntitiesAsync(
                    baseUri,
                    token,
                    OptionalString(call.Arguments, "domain"),
                    OptionalString(call.Arguments, "area"),
                    cancellationToken).ConfigureAwait(false),
                "ha_get_state" => await GetStateAsync(
                    baseUri,
                    token,
                    RequiredEntityId(call.Arguments),
                    cancellationToken).ConfigureAwait(false),
                "ha_list_services" => await ListServicesAsync(
                    baseUri,
                    token,
                    OptionalString(call.Arguments, "domain"),
                    cancellationToken).ConfigureAwait(false),
                "ha_call_service" => await CallServiceAsync(
                    baseUri,
                    token,
                    ValidateServiceCall(call.Arguments),
                    cancellationToken).ConfigureAwait(false),
                _ => Error("unknown_action", "Unknown Home Assistant action."),
            };
        }
        catch (ToolInputException exception)
        {
            return Error("invalid_arguments", exception.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Error("homeassistant_timeout", "Home Assistant did not respond before the timeout.");
        }
        catch (HttpRequestException exception)
        {
            return Error(
                "homeassistant_http_error",
                exception.StatusCode is { } status
                    ? $"Home Assistant returned HTTP {(int)status}."
                    : "Home Assistant could not be reached.");
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            return Error(
                "homeassistant_response_error",
                "Home Assistant returned an invalid or oversized response.");
        }
    }

    private async Task<ToolResult> ListEntitiesAsync(
        Uri baseUri,
        string token,
        string? domain,
        string? area,
        CancellationToken cancellationToken)
    {
        if (domain is not null && !ServiceNameRegex().IsMatch(domain))
        {
            throw new ToolInputException("domain must contain lowercase letters, digits, and underscores.");
        }

        var payload = await SendAsync(
            HttpMethod.Get,
            new Uri(baseUri, "api/states"),
            token,
            body: null,
            cancellationToken).ConfigureAwait(false);
        if (payload is not JsonArray states)
        {
            throw new JsonException("Expected a states array.");
        }

        var entities = new JsonArray();
        foreach (var state in states.OfType<JsonObject>())
        {
            var entityId = Text(state, "entity_id") ?? string.Empty;
            if (domain is not null
                && !entityId.StartsWith(domain + ".", StringComparison.Ordinal))
            {
                continue;
            }

            var attributes = state["attributes"] as JsonObject;
            var friendlyName = Text(attributes, "friendly_name") ?? string.Empty;
            var entityArea = Text(attributes, "area") ?? string.Empty;
            if (area is not null
                && !friendlyName.Contains(area, StringComparison.OrdinalIgnoreCase)
                && !entityArea.Contains(area, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            entities.Add(new JsonObject
            {
                ["entity_id"] = entityId,
                ["state"] = Text(state, "state") ?? string.Empty,
                ["friendly_name"] = friendlyName,
            });
        }

        return Json(new JsonObject
        {
            ["success"] = true,
            ["count"] = entities.Count,
            ["entities"] = entities,
        });
    }

    private async Task<ToolResult> GetStateAsync(
        Uri baseUri,
        string token,
        string entityId,
        CancellationToken cancellationToken)
    {
        var payload = await SendAsync(
            HttpMethod.Get,
            new Uri(baseUri, "api/states/" + Uri.EscapeDataString(entityId)),
            token,
            body: null,
            cancellationToken).ConfigureAwait(false);
        if (payload is not JsonObject state)
        {
            throw new JsonException("Expected an entity object.");
        }

        return Json(new JsonObject
        {
            ["success"] = true,
            ["entity_id"] = Text(state, "entity_id") ?? entityId,
            ["state"] = Text(state, "state") ?? string.Empty,
            ["attributes"] = state["attributes"]?.DeepClone(),
            ["last_changed"] = Text(state, "last_changed"),
            ["last_updated"] = Text(state, "last_updated"),
        });
    }

    private async Task<ToolResult> ListServicesAsync(
        Uri baseUri,
        string token,
        string? domain,
        CancellationToken cancellationToken)
    {
        if (domain is not null && !ServiceNameRegex().IsMatch(domain))
        {
            throw new ToolInputException("domain must contain lowercase letters, digits, and underscores.");
        }

        var payload = await SendAsync(
            HttpMethod.Get,
            new Uri(baseUri, "api/services"),
            token,
            body: null,
            cancellationToken).ConfigureAwait(false);
        if (payload is not JsonArray domains)
        {
            throw new JsonException("Expected a services array.");
        }

        var compact = new JsonArray();
        foreach (var item in domains.OfType<JsonObject>())
        {
            var itemDomain = Text(item, "domain") ?? string.Empty;
            if (domain is not null && !string.Equals(domain, itemDomain, StringComparison.Ordinal))
            {
                continue;
            }

            var services = new JsonObject();
            if (item["services"] is JsonObject sourceServices)
            {
                foreach (var pair in sourceServices)
                {
                    if (pair.Value is not JsonObject info)
                    {
                        continue;
                    }

                    var fields = new JsonObject();
                    if (info["fields"] is JsonObject sourceFields)
                    {
                        foreach (var field in sourceFields)
                        {
                            if (field.Value is JsonObject fieldInfo)
                            {
                                fields[field.Key] = Text(fieldInfo, "description") ?? string.Empty;
                            }
                        }
                    }

                    services[pair.Key] = new JsonObject
                    {
                        ["description"] = Text(info, "description") ?? string.Empty,
                        ["fields"] = fields.Count == 0 ? null : fields,
                    };
                }
            }

            compact.Add(new JsonObject
            {
                ["domain"] = itemDomain,
                ["services"] = services,
            });
        }

        return Json(new JsonObject
        {
            ["success"] = true,
            ["count"] = compact.Count,
            ["domains"] = compact,
        });
    }

    private async Task<ToolResult> CallServiceAsync(
        Uri baseUri,
        string token,
        ServiceCallValidation validation,
        CancellationToken cancellationToken)
    {
        if (validation.Error is not null)
        {
            return validation.Error;
        }

        var body = validation.Data is null
            ? new JsonObject()
            : (JsonObject)validation.Data.DeepClone();
        if (validation.EntityId is not null)
        {
            body["entity_id"] = validation.EntityId;
        }

        var payload = await SendAsync(
            HttpMethod.Post,
            new Uri(
                baseUri,
                $"api/services/{validation.Domain}/{validation.Service}"),
            token,
            body,
            cancellationToken).ConfigureAwait(false);
        var affected = new JsonArray();
        if (payload is JsonArray states)
        {
            foreach (var state in states.OfType<JsonObject>())
            {
                affected.Add(new JsonObject
                {
                    ["entity_id"] = Text(state, "entity_id") ?? string.Empty,
                    ["state"] = Text(state, "state") ?? string.Empty,
                });
            }
        }

        return Json(new JsonObject
        {
            ["success"] = true,
            ["service"] = $"{validation.Domain}.{validation.Service}",
            ["affected_entities"] = affected,
        });
    }

    private async Task<JsonNode?> SendAsync(
        HttpMethod method,
        Uri uri,
        string token,
        JsonObject? body,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                "Home Assistant request failed.",
                inner: null,
                response.StatusCode);
        }

        if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
        {
            throw new IOException("Home Assistant response exceeded the limit.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token)
            .ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (output.Length + read > MaximumResponseBytes)
            {
                throw new IOException("Home Assistant response exceeded the limit.");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
        }

        if (output.Length == 0)
        {
            return null;
        }

        return JsonNode.Parse(output.ToArray());
    }

    private ServiceCallValidation ValidateServiceCall(JsonObject arguments)
    {
        if (arguments.Any(pair => pair.Key is not ("domain" or "service" or "entity_id" or "data")))
        {
            return ServiceCallValidation.Fail(Error(
                "invalid_arguments",
                "ha_call_service contains an unsupported argument."));
        }

        var domain = OptionalString(arguments, "domain");
        var service = OptionalString(arguments, "service");
        if (domain is null || service is null)
        {
            return ServiceCallValidation.Fail(Error(
                "invalid_arguments",
                "ha_call_service requires domain and service."));
        }

        if (!ServiceNameRegex().IsMatch(domain) || !ServiceNameRegex().IsMatch(service))
        {
            return ServiceCallValidation.Fail(Error(
                "invalid_arguments",
                "domain and service must contain lowercase letters, digits, and underscores."));
        }

        if (BlockedDomains.Contains(domain))
        {
            return ServiceCallValidation.Fail(Error(
                "blocked_service_domain",
                $"The Home Assistant service domain '{domain}' is blocked for security."));
        }

        var entityId = OptionalString(arguments, "entity_id");
        if (entityId is not null && !EntityIdRegex().IsMatch(entityId))
        {
            return ServiceCallValidation.Fail(Error(
                "invalid_arguments",
                "entity_id must use the form domain.entity_name."));
        }

        JsonObject? data = null;
        if (arguments["data"] is JsonObject objectData)
        {
            data = objectData;
        }
        else if (arguments["data"] is JsonValue value
                 && value.TryGetValue<string>(out var serialized)
                 && !string.IsNullOrWhiteSpace(serialized))
        {
            try
            {
                data = JsonNode.Parse(serialized) as JsonObject;
            }
            catch (JsonException)
            {
                return ServiceCallValidation.Fail(Error(
                    "invalid_arguments",
                    "data must be a JSON object or an object encoded as JSON."));
            }

            if (data is null)
            {
                return ServiceCallValidation.Fail(Error(
                    "invalid_arguments",
                    "data must decode to a JSON object."));
            }
        }
        else if (arguments["data"] is not null)
        {
            return ServiceCallValidation.Fail(Error(
                "invalid_arguments",
                "data must be a JSON object or an object encoded as JSON."));
        }

        return new ServiceCallValidation(domain, service, entityId, data, null);
    }

    private string? ResolveToken()
    {
        var value = _tokenResolver()?.Trim();
        return string.IsNullOrWhiteSpace(value)
               || value.StartsWith("op://", StringComparison.OrdinalIgnoreCase)
            ? null
            : value;
    }

    private Uri? ResolveBaseUri()
    {
        var configured = _urlResolver()?.Trim();
        var value = string.IsNullOrWhiteSpace(configured)
            ? DefaultBaseUri.AbsoluteUri
            : configured;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        var builder = new UriBuilder(uri)
        {
            Path = uri.AbsolutePath.TrimEnd('/') + "/",
            Query = string.Empty,
            Fragment = string.Empty,
        };
        return builder.Uri;
    }

    private static string RequiredEntityId(JsonObject arguments)
    {
        var entityId = OptionalString(arguments, "entity_id");
        if (entityId is null || !EntityIdRegex().IsMatch(entityId))
        {
            throw new ToolInputException("entity_id must use the form domain.entity_name.");
        }

        return entityId;
    }

    private static string? OptionalString(JsonObject arguments, string name)
    {
        if (arguments[name] is not JsonValue value || !value.TryGetValue<string>(out var text))
        {
            return null;
        }

        var normalized = text?.Trim();
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static string? Text(JsonObject? value, string name) =>
        value?[name] is JsonValue property && property.TryGetValue<string>(out var text)
            ? text
            : null;

    private static ToolResult Json(JsonObject payload) => new(payload.ToJsonString());

    private static ToolResult Error(string code, string message) => new(
        new JsonObject
        {
            ["success"] = false,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        }.ToJsonString(),
        IsError: true);

    private static JsonObject ListEntitiesSchema() => Schema(
        "ha_list_entities",
        "List Home Assistant entities, optionally filtered by domain or area/room name.",
        new JsonObject
        {
            ["domain"] = new JsonObject { ["type"] = "string" },
            ["area"] = new JsonObject { ["type"] = "string" },
        });

    private static JsonObject GetStateSchema() => Schema(
        "ha_get_state",
        "Get the detailed state and attributes of one Home Assistant entity.",
        new JsonObject
        {
            ["entity_id"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Entity ID such as light.living_room.",
            },
        },
        "entity_id");

    private static JsonObject ListServicesSchema() => Schema(
        "ha_list_services",
        "List available Home Assistant services and their accepted fields.",
        new JsonObject
        {
            ["domain"] = new JsonObject { ["type"] = "string" },
        });

    private static JsonObject CallServiceSchema() => Schema(
        "ha_call_service",
        "Call an approved Home Assistant service to control a device or scene.",
        new JsonObject
        {
            ["domain"] = new JsonObject { ["type"] = "string" },
            ["service"] = new JsonObject { ["type"] = "string" },
            ["entity_id"] = new JsonObject { ["type"] = "string" },
            ["data"] = new JsonObject
            {
                ["description"] = "Additional service data as an object or JSON object string.",
                ["oneOf"] = new JsonArray
                {
                    new JsonObject { ["type"] = "object" },
                    new JsonObject { ["type"] = "string" },
                },
            },
        },
        "domain",
        "service");

    private static JsonObject Schema(
        string name,
        string description,
        JsonObject properties,
        params string[] required) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray(required.Select(value => (JsonNode)value).ToArray()),
            ["additionalProperties"] = false,
        },
    };

    [GeneratedRegex("^[a-z_][a-z0-9_]*\\.[a-z0-9_]+$", RegexOptions.CultureInvariant)]
    private static partial Regex EntityIdRegex();

    [GeneratedRegex("^[a-z][a-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex ServiceNameRegex();

    private sealed record ServiceCallValidation(
        string? Domain,
        string? Service,
        string? EntityId,
        JsonObject? Data,
        ToolResult? Error)
    {
        public static ServiceCallValidation Fail(ToolResult error) =>
            new(null, null, null, null, error);
    }

    private sealed class ToolInputException(string message) : Exception(message);
}
