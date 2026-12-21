using System.Text.Json.Nodes;
using SharedTrust = LLATIA.Trust;

namespace LLATIA.Agent.Engine;

internal static class EventDisplayRedactor
{
    private const int MaximumDepth = 32;

    public static string Text(string? value) => SharedTrust.SecretRedactor.Redact(value);

    public static JsonNode? Node(JsonNode? value) => Node(value, 0);

    private static JsonNode? Node(JsonNode? value, int depth)
    {
        if (value is null)
        {
            return null;
        }
        if (depth >= MaximumDepth)
        {
            return JsonValue.Create("[redacted: event payload depth exceeded]");
        }
        if (value is JsonValue scalar)
        {
            return scalar.TryGetValue<string>(out var text)
                ? JsonValue.Create(Text(text))
                : scalar.DeepClone();
        }
        if (value is JsonArray array)
        {
            var redacted = new JsonArray();
            foreach (var item in array)
            {
                redacted.Add(Node(item, depth + 1));
            }
            return redacted;
        }
        if (value is JsonObject source)
        {
            var redacted = new JsonObject();
            foreach (var pair in source)
            {
                redacted[pair.Key] = Node(pair.Value, depth + 1);
            }
            return redacted;
        }
        return value.DeepClone();
    }
}
