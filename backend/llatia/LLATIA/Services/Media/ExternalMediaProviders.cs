
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;
using LLATIA.Agent.Credentials;
using LLATIA.Agent.Providers;

namespace LLATIA.Services.Media
{
    public static class ExternalMediaProviderIds
    {
        public const string OpenAiImage = "openai-gpt-image";
        public const string Seedance = "seedance2";
    }

    public sealed record ExternalMediaProviderDefinition(
        string Id,
        string DisplayName,
        string CredentialScope,
        Uri DefaultBaseUri,
        IReadOnlyList<string> CredentialEnvironmentVariables,
        string BaseUrlEnvironmentVariable,
        string BaseUrlConfigKey,
        string ModelEnvironmentVariable,
        string ModelConfigKey,
        string DefaultModel);

    public sealed record ExternalMediaProviderStatus(
        string Id,
        string DisplayName,
        bool IsConfigured,
        string CredentialStatus,
        string Model,
        Uri BaseUri);

    public sealed class ResolvedExternalMediaProvider
    {
        public ResolvedExternalMediaProvider(
            ExternalMediaProviderDefinition definition,
            Uri baseUri,
            string model,
            string secret)
        {
            Definition = definition;
            BaseUri = baseUri;
            Model = model;
            Secret = secret;
        }

        public ExternalMediaProviderDefinition Definition { get; }
        public Uri BaseUri { get; }
        public string Model { get; }
        public string Secret { get; }

        public override string ToString()
            => $"ResolvedExternalMediaProvider(Id={Definition.Id}, Model={Model}, Secret=[redacted])";
    }

    public sealed class ExternalMediaProviderException : Exception
    {
        public ExternalMediaProviderException(string code, string message)
            : base(message)
        {
            Code = code;
        }

        public string Code { get; }
    }

    public interface IExternalMediaProviderRegistry
    {
        IReadOnlyList<ExternalMediaProviderDefinition> Definitions { get; }

        Task<ExternalMediaProviderStatus> GetStatusAsync(
            string providerId,
            CancellationToken cancellationToken = default);

        Task<ResolvedExternalMediaProvider> ResolveAsync(
            string providerId,
            string? modelOverride = null,
            CancellationToken cancellationToken = default);

        Task SaveCredentialAsync(
            string providerId,
            string secret,
            CancellationToken cancellationToken = default);
    }

    public sealed class ExternalMediaProviderRegistry : IExternalMediaProviderRegistry
    {
        private static readonly IReadOnlyDictionary<string, ExternalMediaProviderDefinition> Catalog =
            new Dictionary<string, ExternalMediaProviderDefinition>(StringComparer.OrdinalIgnoreCase)
            {
                [ExternalMediaProviderIds.OpenAiImage] = new(
                    ExternalMediaProviderIds.OpenAiImage,
                    "OpenAI GPT Image",
                    "openai-api",
                    new Uri("https://api.openai.com/v1/"),
                    ["OPENAI_API_KEY"],
                    "OPENAI_BASE_URL",
                    "media.openai.base_url",
                    "OPENAI_IMAGE_MODEL",
                    "media.openai.image_model",
                    "gpt-image-2"),
                [ExternalMediaProviderIds.Seedance] = new(
                    ExternalMediaProviderIds.Seedance,
                    "Volcengine Seedance 2.0",
                    ExternalMediaProviderIds.Seedance,
                    new Uri("https://ark.cn-beijing.volces.com/api/v3/"),
                    ["ARK_API_KEY", "VOLCENGINE_ARK_API_KEY", "BYTEPLUS_ARK_API_KEY"],
                    "SEEDANCE_BASE_URL",
                    "media.seedance.base_url",
                    "SEEDANCE_MODEL",
                    "media.seedance.model",
                    "doubao-seedance-2-0-260128"),
            };

        private readonly AgentHome _home;
        private readonly AgentConfigStore _store;

        public ExternalMediaProviderRegistry()
            : this(AgentHome.Resolve())
        {
        }

        public ExternalMediaProviderRegistry(AgentHome home)
        {
            _home = home ?? throw new ArgumentNullException(nameof(home));
            _store = new AgentConfigStore(home);
        }

        public IReadOnlyList<ExternalMediaProviderDefinition> Definitions { get; } =
            Catalog.Values.OrderBy(item => item.DisplayName, StringComparer.Ordinal).ToArray();

        public async Task<ExternalMediaProviderStatus> GetStatusAsync(
            string providerId,
            CancellationToken cancellationToken = default)
        {
            var definition = Definition(providerId);
            var snapshot = await AgentConfigSnapshot.LoadAsync(
                _home,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var (baseUri, model) = ResolveConfiguration(definition, snapshot, modelOverride: null);
            var credential = await ResolveCredentialAsync(
                definition,
                baseUri,
                snapshot,
                cancellationToken).ConfigureAwait(false);
            return new ExternalMediaProviderStatus(
                definition.Id,
                definition.DisplayName,
                credential is not null,
                credential is null ? "API key required" : "Credential available",
                model,
                baseUri);
        }

        public async Task<ResolvedExternalMediaProvider> ResolveAsync(
            string providerId,
            string? modelOverride = null,
            CancellationToken cancellationToken = default)
        {
            var definition = Definition(providerId);
            var snapshot = await AgentConfigSnapshot.LoadAsync(
                _home,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var (baseUri, model) = ResolveConfiguration(definition, snapshot, modelOverride);
            var credential = await ResolveCredentialAsync(
                definition,
                baseUri,
                snapshot,
                cancellationToken).ConfigureAwait(false);
            if (credential is null)
            {
                throw new ExternalMediaProviderException(
                    "missing_credential",
                    $"{definition.DisplayName} requires {definition.CredentialEnvironmentVariables[0]}.");
            }

            return new ResolvedExternalMediaProvider(
                definition,
                baseUri,
                model,
                credential.Secret);
        }

        public async Task SaveCredentialAsync(
            string providerId,
            string secret,
            CancellationToken cancellationToken = default)
        {
            var definition = Definition(providerId);
            if (!ProviderCredential.IsUsableSecret(secret))
            {
                throw new ArgumentException(
                    "The API key is empty or a known placeholder.",
                    nameof(secret));
            }

            await _store.SetAsync(
                definition.CredentialEnvironmentVariables[0],
                secret.Trim(),
                cancellationToken).ConfigureAwait(false);
        }

        private static ExternalMediaProviderDefinition Definition(string providerId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
            if (!Catalog.TryGetValue(providerId.Trim(), out var definition))
            {
                throw new KeyNotFoundException($"External media provider '{providerId}' is not registered.");
            }

            return definition;
        }

        private static (Uri BaseUri, string Model) ResolveConfiguration(
            ExternalMediaProviderDefinition definition,
            AgentConfigSnapshot snapshot,
            string? modelOverride)
        {
            var rawBaseUrl = Text(snapshot.Resolve(definition.BaseUrlConfigKey))
                ?? snapshot.Environment.GetValueOrDefault(definition.BaseUrlEnvironmentVariable)
                ?? definition.DefaultBaseUri.AbsoluteUri;
            if (!Uri.TryCreate(rawBaseUrl.Trim(), UriKind.Absolute, out var baseUri)
                || !IsAllowedApiOrigin(baseUri))
            {
                throw new ExternalMediaProviderException(
                    "invalid_provider_base_url",
                    $"{definition.DisplayName} base URL must use HTTPS or exact loopback HTTP.");
            }

            var normalizedBase = new Uri(baseUri.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
            var model = modelOverride?.Trim();
            if (string.IsNullOrWhiteSpace(model))
            {
                model = Text(snapshot.Resolve(definition.ModelConfigKey))
                    ?? snapshot.Environment.GetValueOrDefault(definition.ModelEnvironmentVariable)
                    ?? definition.DefaultModel;
            }

            model = model.Trim();
            if (model.Length is < 1 or > 256
                || model.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)))
            {
                throw new ExternalMediaProviderException(
                    "invalid_provider_model",
                    $"{definition.DisplayName} model ID is invalid.");
            }

            return (normalizedBase, model);
        }

        private async Task<ProviderCredential?> ResolveCredentialAsync(
            ExternalMediaProviderDefinition definition,
            Uri baseUri,
            AgentConfigSnapshot snapshot,
            CancellationToken cancellationToken)
        {
            var resolver = new CredentialResolver(snapshot, new AuthJsonStore(_home));
            return await resolver.ResolveAsync(
                new ProviderCredentialRequest
                {
                    ProviderId = definition.CredentialScope,
                    CredentialScope = definition.CredentialScope,
                    BaseUrl = baseUri.AbsoluteUri,
                    EnvironmentVariables = definition.CredentialEnvironmentVariables,
                    AllowStoredCredential = true,
                },
                cancellationToken).ConfigureAwait(false);
        }

        private static bool IsAllowedApiOrigin(Uri uri)
            => uri.IsAbsoluteUri
               && string.IsNullOrEmpty(uri.UserInfo)
               && string.IsNullOrEmpty(uri.Query)
               && string.IsNullOrEmpty(uri.Fragment)
               && (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                   || (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                       && string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal)));

        private static string? Text(object? value)
        {
            var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
    }

    public sealed record OpenAiImageGenerationRequest
    {
        public required string Prompt { get; init; }
        public string? Model { get; init; }
        public string Size { get; init; } = "1024x1024";
        public string Quality { get; init; } = "auto";
        public string Background { get; init; } = "auto";
        public string OutputFormat { get; init; } = "png";
    }

    public sealed record OpenAiImageGenerationResult(
        string FilePath,
        string Model,
        string Size,
        string Quality,
        string OutputFormat,
        long ByteLength);

    public interface IOpenAiImageGenerationClient
    {
        string OutputDirectory { get; }

        Task<OpenAiImageGenerationResult> GenerateImageAsync(
            OpenAiImageGenerationRequest request,
            CancellationToken cancellationToken = default);
    }

    public sealed record SeedanceVideoGenerationRequest
    {
        public required string Prompt { get; init; }
        public string? Model { get; init; }
        public string Ratio { get; init; } = "16:9";
        public int DurationSeconds { get; init; } = 5;
        public string Resolution { get; init; } = "720p";
        public bool GenerateAudio { get; init; } = true;
        public bool Watermark { get; init; }
        public long Seed { get; init; } = -1;
    }

    public sealed record SeedanceGenerationProgress(
        string Status,
        double Percent,
        string Message,
        string? TaskId = null);

    public sealed record SeedanceVideoGenerationResult(
        string TaskId,
        string FilePath,
        string Model,
        string Ratio,
        int DurationSeconds,
        string Resolution,
        bool GenerateAudio,
        long ByteLength);

    public interface ISeedanceVideoGenerationClient
    {
        string OutputDirectory { get; }

        Task<SeedanceVideoGenerationResult> GenerateVideoAsync(
            SeedanceVideoGenerationRequest request,
            IProgress<SeedanceGenerationProgress>? progress = null,
            CancellationToken cancellationToken = default);
    }
}
