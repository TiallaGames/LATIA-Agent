using System.Text.Json.Nodes;

namespace LLATIA.Agent.Providers;

internal static class KimiToolSchemaNormalizer
{
    private static readonly HashSet<string> TypeInferenceSkipKeys = new(
        ["$ref", "allOf", "anyOf", "else", "if", "not", "oneOf", "then"],
        StringComparer.Ordinal);

    private static readonly HashSet<string> ObjectStructureKeys = new(
        ["properties", "patternProperties", "additionalProperties", "required",
         "dependentRequired", "dependentSchemas", "dependencies", "minProperties",
         "maxProperties", "propertyNames", "unevaluatedProperties"],
        StringComparer.Ordinal);

    private static readonly HashSet<string> ArrayStructureKeys = new(
        ["items", "prefixItems", "contains", "additionalItems", "minItems",
         "maxItems", "minContains", "maxContains", "uniqueItems", "unevaluatedItems"],
        StringComparer.Ordinal);

    private static readonly HashSet<string> StringStructureKeys = new(
        ["format", "pattern", "minLength", "maxLength", "contentEncoding",
         "contentMediaType", "contentSchema"],
        StringComparer.Ordinal);

    private static readonly HashSet<string> NumericStructureKeys = new(
        ["minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf"],
        StringComparer.Ordinal);

    private static readonly string[] SingleSchemaSlots =
    [
        "additionalItems", "additionalProperties", "contains", "contentSchema",
        "else", "if", "not", "propertyNames", "then", "unevaluatedItems",
        "unevaluatedProperties",
    ];

    private static readonly string[] ArraySchemaSlots =
        ["allOf", "anyOf", "oneOf", "prefixItems"];

    private static readonly string[] MapSchemaSlots =
    [
        "$defs", "definitions", "dependencies", "dependentSchemas",
        "patternProperties", "properties",
    ];

    public static JsonObject Normalize(JsonObject schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        var root = (JsonObject)schema.DeepClone();
        var normalized = ResolveNode(root, root, new HashSet<string>(StringComparer.Ordinal))
                         as JsonObject
                         ?? root;
        EnsureTypes(normalized, includeCurrent: true);
        if (!ContainsDefinitionReference(normalized, "$defs"))
        {
            normalized.Remove("$defs");
        }

        if (!ContainsDefinitionReference(normalized, "definitions"))
        {
            normalized.Remove("definitions");
        }

        return normalized;
    }

    private static JsonNode? ResolveNode(
        JsonNode? node,
        JsonObject root,
        HashSet<string> visiting)
    {
        if (node is JsonArray array)
        {
            var resolvedArray = new JsonArray();
            foreach (var item in array)
            {
                resolvedArray.Add(ResolveNode(item, root, visiting));
            }

            return resolvedArray;
        }

        if (node is not JsonObject source)
        {
            return node?.DeepClone();
        }

        if (ReadString(source["$ref"]) is { } reference
            && IsLocalReference(reference)
            && !visiting.Contains(reference)
            && TryResolveReference(root, reference, out var target))
        {
            visiting.Add(reference);
            var resolvedTarget = ResolveNode(target, root, visiting);
            visiting.Remove(reference);
            if (resolvedTarget is JsonObject merged)
            {
                foreach (var pair in source)
                {
                    if (pair.Key != "$ref")
                    {
                        merged[pair.Key] = ResolveNode(pair.Value, root, visiting);
                    }
                }

                return merged;
            }

            return resolvedTarget;
        }

        var resolved = new JsonObject();
        foreach (var pair in source)
        {
            resolved[pair.Key] = ResolveNode(pair.Value, root, visiting);
        }

        return resolved;
    }

    private static bool TryResolveReference(
        JsonObject root,
        string reference,
        out JsonNode? target)
    {
        target = root;
        if (reference == "#")
        {
            return true;
        }

        foreach (var encodedPart in reference[2..].Split('/'))
        {
            var part = encodedPart.Replace("~1", "/", StringComparison.Ordinal)
                .Replace("~0", "~", StringComparison.Ordinal);
            if (target is JsonObject owner && owner.TryGetPropertyValue(part, out target))
            {
                continue;
            }

            if (target is JsonArray array
                && int.TryParse(part, out var index)
                && index >= 0
                && index < array.Count)
            {
                target = array[index];
                continue;
            }

            target = null;
            return false;
        }

        return target is not null;
    }

    private static void EnsureTypes(JsonObject schema, bool includeCurrent)
    {
        if (includeCurrent
            && schema["type"] is null
            && !schema.Any(pair => TypeInferenceSkipKeys.Contains(pair.Key)))
        {
            schema["type"] = InferType(schema);
        }

        foreach (var slot in SingleSchemaSlots)
        {
            if (schema[slot] is JsonObject child)
            {
                EnsureTypes(child, includeCurrent: true);
            }
        }

        foreach (var slot in ArraySchemaSlots)
        {
            if (schema[slot] is not JsonArray children)
            {
                continue;
            }

            foreach (var child in children.OfType<JsonObject>())
            {
                EnsureTypes(child, includeCurrent: true);
            }
        }

        foreach (var slot in MapSchemaSlots)
        {
            if (schema[slot] is not JsonObject children)
            {
                continue;
            }

            foreach (var child in children.Select(pair => pair.Value).OfType<JsonObject>())
            {
                EnsureTypes(child, includeCurrent: true);
            }
        }

        if (schema["items"] is JsonObject itemSchema)
        {
            EnsureTypes(itemSchema, includeCurrent: true);
        }
        else if (schema["items"] is JsonArray tupleItems)
        {
            foreach (var child in tupleItems.OfType<JsonObject>())
            {
                EnsureTypes(child, includeCurrent: true);
            }
        }
    }

    private static string InferType(JsonObject schema)
    {
        if (TryInferLiteralType(schema["enum"], out var enumType)
            || TryInferLiteralType(schema["const"], out enumType))
        {
            return enumType;
        }

        if (schema.Any(pair => ObjectStructureKeys.Contains(pair.Key)))
        {
            return "object";
        }

        if (schema.Any(pair => ArrayStructureKeys.Contains(pair.Key)))
        {
            return "array";
        }

        if (schema.Any(pair => StringStructureKeys.Contains(pair.Key)))
        {
            return "string";
        }

        return schema.Any(pair => NumericStructureKeys.Contains(pair.Key))
            ? "number"
            : "string";
    }

    private static bool TryInferLiteralType(JsonNode? node, out string type)
    {
        var values = node is JsonArray array ? array.ToArray() : node is null ? [] : [node];
        var inferred = values.Select(InferValueType)
            .Where(value => value is not null)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (inferred.Contains("number", StringComparer.Ordinal))
        {
            inferred = inferred.Where(value => value != "integer").ToArray();
        }

        type = inferred.Length == 1 ? inferred[0]! : string.Empty;
        return type.Length > 0;
    }

    private static string? InferValueType(JsonNode? node)
    {
        if (node is null)
        {
            return "null";
        }

        if (node is JsonObject)
        {
            return "object";
        }

        if (node is JsonArray)
        {
            return "array";
        }

        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<bool>(out _)) return "boolean";
        if (value.TryGetValue<sbyte>(out _)
            || value.TryGetValue<byte>(out _)
            || value.TryGetValue<short>(out _)
            || value.TryGetValue<ushort>(out _)
            || value.TryGetValue<int>(out _)
            || value.TryGetValue<uint>(out _)
            || value.TryGetValue<long>(out _)
            || value.TryGetValue<ulong>(out _))
        {
            return "integer";
        }

        if (value.TryGetValue<float>(out _)
            || value.TryGetValue<double>(out _)
            || value.TryGetValue<decimal>(out _))
        {
            return "number";
        }

        if (value.TryGetValue<string>(out _)) return "string";
        return null;
    }

    private static bool ContainsDefinitionReference(JsonNode? node, string bucket)
    {
        if (node is JsonArray array)
        {
            return array.Any(item => ContainsDefinitionReference(item, bucket));
        }

        if (node is not JsonObject owner)
        {
            return false;
        }

        if (ReadString(owner["$ref"]) is { } reference
            && reference.StartsWith($"#/{bucket}/", StringComparison.Ordinal))
        {
            return true;
        }

        return owner.Any(pair => pair.Key != bucket
                                 && ContainsDefinitionReference(pair.Value, bucket));
    }

    private static bool IsLocalReference(string reference)
        => reference == "#" || reference.StartsWith("#/", StringComparison.Ordinal);

    private static string? ReadString(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
