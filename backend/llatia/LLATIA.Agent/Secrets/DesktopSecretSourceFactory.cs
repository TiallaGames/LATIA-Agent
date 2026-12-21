using LLATIA.Agent.Config;
using LLATIA.Agent.Credentials;
using LLATIA.Agent.Sandbox;

namespace LLATIA.Agent.Secrets;

public static class DesktopSecretSourceFactory
{
    public static CompositeSecretSource Create(
        AgentConfigSnapshot configuration,
        AgentHome home,
        IExecutionBroker executionBroker,
        string workingDirectory,
        OpenAiCodexOAuthTokenRefresher? oauthTokenRefresher = null,
        HttpClient? anthropicOAuthHttpClient = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(home);
        ArgumentNullException.ThrowIfNull(executionBroker);
        var sources = new List<ISecretSource>
        {
            new ExternalCliSecretSource(executionBroker, workingDirectory),
            new WindowsCredentialManagerSecretSource(),
            new EnvironmentSecretSource(configuration),
        };
        if (anthropicOAuthHttpClient is not null)
        {
            sources.Add(new AnthropicOAuthSecretSource(
                home,
                new AuthJsonStore(home),
                anthropicOAuthHttpClient));
        }
        sources.Add(new LegacyAuthSecretSource(
            new AuthJsonStore(home),
            oauthTokenRefresher,
            anthropicOAuthOwnedExternally: anthropicOAuthHttpClient is not null));
        return new CompositeSecretSource(sources);
    }
}
