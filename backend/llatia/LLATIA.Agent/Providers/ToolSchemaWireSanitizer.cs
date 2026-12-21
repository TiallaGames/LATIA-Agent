using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace LLATIA.Agent.Providers;

internal static class ToolSchemaWireSanitizer
{
    private const int MaximumPropertyNameLength = 64;
    private const int HashCharacters = 12;

    public static JsonObject SanitizeOpenAiTool(JsonObject source)
    {
        var tool = (JsonObject)source.DeepClone();
        if (tool["function"] is JsonObject function
            && function["parameters"] is JsonObject parameters)
        {
            function["parameters"] = SanitizeSchema(parameters);
        }

        return tool;
    }

    public static JsonObject SanitizeSchema(JsonObject source)
        => (JsonObject)SanitizeSchemaNode(source)!;

    public static JsonObject RestoreArguments(
        string toolName,
        JsonObject arguments,
        IReadOnlyList<JsonObject> originalTools)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(originalTools);

        var schema = originalTools
            .Select(tool => tool["function"] as JsonObject)
            .FirstOrDefault(function => string.Equals(
                ReadString(function?["name"]),
                toolName,
                StringComparison.Ordinal))?["parameters"] as JsonObject;
        if (schema is null)
        {
            return arguments;
        }

        RestoreNode(schema, arguments);
        return arguments;
    }

    private static JsonNode? SanitizeSchemaNode(JsonNode? source)
    {
        if (source is JsonArray array)
        {
            return new JsonArray(array.Select(SanitizeSchemaNode).ToArray());
        }

        if (source is not JsonObject schema)
        {
            return source?.DeepClone();
        }

        var result = new JsonObject();
        Dictionary<string, string>? propertyMap = null;
        if (schema["properties"] is JsonObject properties)
        {
            propertyMap = BuildPropertyMap(properties.Select(pair => pair.Key));
        }

        foreach (var pair in schema)
        {
            switch (pair.Key)
            {
                case "properties" when pair.Value is JsonObject sourceProperties:
                {
                    var wireProperties = new JsonObject();
                    foreach (var property in sourceProperties)
                    {
                        wireProperties[propertyMap![property.Key]] =
                            SanitizeSchemaNode(property.Value);
                    }

                    result[pair.Key] = wireProperties;
                    break;
                }
                case "required" when pair.Value is JsonArray required
                                      && propertyMap is not null:
                    result[pair.Key] = RemapNameArray(required, propertyMap);
                    break;
                case "dependentRequired" when pair.Value is JsonObject dependencies
                                              && propertyMap is not null:
                {
                    var wireDependencies = new JsonObject();
                    foreach (var dependency in dependencies)
                    {
                        var wireName = propertyMap.GetValueOrDefault(
                            dependency.Key,
                            dependency.Key);
                        wireDependencies[wireName] = dependency.Value is JsonArray names
                            ? RemapNameArray(names, propertyMap)
                            : SanitizeSchemaNode(dependency.Value);
                    }

                    result[pair.Key] = wireDependencies;
                    break;
                }
                default:
                    result[pair.Key] = SanitizeSchemaNode(pair.Value);
                    break;
            }
        }

        return result;
    }

    private static JsonArray RemapNameArray(
        JsonArray source,
        IReadOnlyDictionary<string, string> propertyMap)
    {
        var result = new JsonArray();
        foreach (var item in source)
        {
            var name = ReadString(item);
            result.Add(name is not null
                ? JsonValue.Create(propertyMap.GetValueOrDefault(name, name))
                : item?.DeepClone());
        }

        return result;
    }

    private static void RestoreNode(JsonObject schema, JsonNode? value)
    {
        if (value is JsonArray array && schema["items"] is JsonObject itemSchema)
        {
            foreach (var item in array)
            {
                RestoreValue(itemSchema, item);
            }
        }

        if (value is not JsonObject arguments)
        {
            return;
        }

        if (schema["properties"] is JsonObject properties)
        {
            var propertyMap = BuildPropertyMap(properties.Select(pair => pair.Key));
            foreach (var property in properties)
            {
                var originalName = property.Key;
                var wireName = propertyMap[originalName];
                if (!string.Equals(wireName, originalName, StringComparison.Ordinal)
                    && arguments.TryGetPropertyValue(wireName, out var wireValue))
                {
                    arguments.Remove(wireName);
                    if (!arguments.ContainsKey(originalName))
                    {
                        arguments[originalName] = wireValue;
                    }
                }

                if (arguments.TryGetPropertyValue(originalName, out var restoredValue)
                    && property.Value is JsonObject propertySchema)
                {
                    RestoreValue(propertySchema, restoredValue);
                }
            }
        }

        foreach (var compositionKey in new[] { "allOf", "anyOf", "oneOf" })
        {
            if (schema[compositionKey] is not JsonArray alternatives)
            {
                continue;
            }

            foreach (var alternative in alternatives.OfType<JsonObject>())
            {
                RestoreNode(alternative, arguments);
            }
        }
    }

    private static void RestoreValue(JsonObject schema, JsonNode? value)
    {
        if (value is JsonObject)
        {
            RestoreNode(schema, value);
            return;
        }

        if (value is JsonArray array)
        {
            if (schema["items"] is JsonObject itemSchema)
            {
                foreach (var item in array)
                {
                    RestoreValue(itemSchema, item);
                }
            }

            foreach (var compositionKey in new[] { "allOf", "anyOf", "oneOf" })
            {
                if (schema[compositionKey] is JsonArray alternatives)
                {
                    foreach (var alternative in alternatives.OfType<JsonObject>())
                    {
                        RestoreValue(alternative, array);
                    }
                }
            }
        }
    }

    private static Dictionary<string, string> BuildPropertyMap(IEnumerable<string> names)
    {
        var originals = names.ToArray();
        var used = new HashSet<string>(
            originals.Where(IsWireSafe),
            StringComparer.Ordinal);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var original in originals)
        {
            if (IsWireSafe(original))
            {
                result[original] = original;
                continue;
            }

            var attempt = 0;
            string candidate;
            do
            {
                candidate = BuildWireName(original, attempt++);
            }
            while (!used.Add(candidate));

            result[original] = candidate;
        }

        return result;
    }

    private static string BuildWireName(string original, int attempt)
    {
        var cleaned = new string(original
            .Select(character => IsWireCharacter(character) ? character : '_')
            .ToArray());
        if (string.IsNullOrEmpty(cleaned))
        {
            cleaned = "property";
        }

        var hash = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{original}\0{attempt}")))
            [..HashCharacters];
        var maximumPrefixLength = MaximumPropertyNameLength - hash.Length - 1;
        if (cleaned.Length > maximumPrefixLength)
        {
            cleaned = cleaned[..maximumPrefixLength];
        }

        return $"{cleaned}_{hash}";
    }

    private static bool IsWireSafe(string value)
        => value.Length is > 0 and <= MaximumPropertyNameLength
           && value.All(IsWireCharacter);

    private static bool IsWireCharacter(char character)
        => character is >= 'A' and <= 'Z'
            or >= 'a' and <= 'z'
            or >= '0' and <= '9'
            or '_'
            or '.'
            or '-';

    private static string? ReadString(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;
}
