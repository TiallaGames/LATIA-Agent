
namespace LLATIA.Agent.Providers;

public static class LocalLlamaRoute
{
    public const string PresetName = "custom:local-llama";
    public const string DisplayName = "Local GGUF (LLATIA)";
    public const string DefaultModel = "local";
    public const int DefaultContextLength = 32_768;
    public const int DefaultInputBudgetTokens = DefaultContextLength / 2;
    public const int DefaultOutputBudgetTokens = DefaultContextLength / 2;

    public static int OutputReservation(int contextLength)
        => Math.Min(DefaultOutputBudgetTokens, Math.Max(1, contextLength / 2));
    public const string EnvironmentApiKey = "LLATIA_LOCAL_API_KEY";
    public const string EnvironmentPort = "LLATIA_LOCAL_API_PORT";
    public const int DefaultPort = 1234;

    public static bool IsPreset(string? provider)
    {
        return provider?.Trim().ToLowerInvariant() is
            PresetName or "local-llama" or "local_llama" or "localllama";
    }

    public static string BuildBaseUrl(int port = DefaultPort)
    {
        if (port is <= 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port));
        }

        return $"http://127.0.0.1:{port}/v1";
    }

    public static ProviderResolutionRequest CreateResolutionRequest(
        string? model = null,
        string? bearerToken = null,
        int port = DefaultPort)
    {
        return new ProviderResolutionRequest
        {
            Provider = PresetName,
            BaseUrl = BuildBaseUrl(port),
            ApiKey = bearerToken,
            Model = model,
        };
    }
}
