using System.Text.Json;

namespace Streaik.Agents;

internal static class AgentStructuredOutput
{
    internal static JsonElement? Read(JsonElement? value)
    {
        // Other portable format types remain opaque, as they were before schema support.
        if (value is not { ValueKind: JsonValueKind.Object } format || !format.TryGetProperty("type", out var type)
            || type.ValueKind != JsonValueKind.String || !type.ValueEquals("json_schema")) return null;
        if (format.TryGetProperty("json_schema", out var nested))
        {
            if (nested.ValueKind != JsonValueKind.Object) throw Invalid();
            var fields = format.EnumerateObject().Where(field => field.Name != "json_schema")
                .ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal);
            foreach (var field in nested.EnumerateObject()) if (field.Name != "type") fields[field.Name] = field.Value;
            format = JsonSerializer.SerializeToElement(fields);
        }
        if (!format.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
            || name.GetString() is not { Length: > 0 and <= 64 } label || !label.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            || !format.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Object
            || format.TryGetProperty("strict", out var strict) && strict.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || format.TryGetProperty("description", out var description) && description.ValueKind != JsonValueKind.String)
            throw Invalid();
        return format;
    }

    internal static JsonElement ChatFormat(JsonElement format) => JsonSerializer.SerializeToElement(new
    {
        type = "json_schema",
        json_schema = format.EnumerateObject().Where(field => field.Name != "type").ToDictionary(field => field.Name, field => field.Value)
    });

    internal static JsonElement MessagesFormat(JsonElement format)
    {
        if (format.TryGetProperty("strict", out var strict) && strict.ValueKind == JsonValueKind.False)
            throw new AgentRequestException("Messages only supports strict structured output.");
        return JsonSerializer.SerializeToElement(new { type = "json_schema", schema = format.GetProperty("schema") });
    }

    internal static JsonElement WithFormat(JsonElement configuration, JsonElement format)
    {
        Dictionary<string, JsonElement> fields = new(StringComparer.Ordinal);
        if (configuration.ValueKind == JsonValueKind.Object)
            foreach (var field in configuration.EnumerateObject())
                if (!field.Name.Equals("format", StringComparison.OrdinalIgnoreCase)) fields[field.Name] = field.Value;
        fields["format"] = format;
        return JsonSerializer.SerializeToElement(fields);
    }

    private static AgentRequestException Invalid() => new("Invalid agent response format.");
}
