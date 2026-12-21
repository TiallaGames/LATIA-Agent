using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Services.Agent;

internal static class TiallaRelayCatalog
{
    public const string ModelsUrl = "https://tiallagames.com/inference/v1/models";

    public static int? ReadContextWindow(JsonElement model)
    {
        foreach (var value in new[]
                 {
                     ReadInt(model, "context_length"),
                     ReadInt(model, "n_ctx"),
                     ReadInt(model, "context_window"),
                     ReadInt(model, "tialla_context_window"),
                     model.TryGetProperty("meta", out var meta) ? ReadInt(meta, "n_ctx") : null,
                 })
        {
            if (value is >= 1024 and <= 1_048_576) return value;
        }
        return null;
    }

    public static async Task<int?> ReadContextWindowAsync(
        HttpClient http,
        string token,
        string model,
        CancellationToken cancellationToken)
    {
        if (http is null || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(model)) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, ModelsUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("id", out var id)
                && string.Equals(id.GetString(), model, StringComparison.OrdinalIgnoreCase))
            {
                return ReadContextWindow(item);
            }
        }
        return null;
    }

    private static int? ReadInt(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        return null;
    }
}
