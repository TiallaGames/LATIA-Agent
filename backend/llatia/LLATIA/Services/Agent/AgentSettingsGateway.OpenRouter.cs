using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Credentials;
using LLATIA.Core.Identity;

namespace LLATIA.Services.Agent;

public sealed partial class AgentSettingsGateway
{
    private Task<AgentProviderLoginStart> StartOpenRouterLoginAsync(AccountDefinition definition, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!PlatformProtectedData.IsSupported)
            throw new PlatformNotSupportedException("OpenRouter login requires Windows DPAPI or macOS Keychain for secure key storage.");
        var login = new OpenRouterPkceLogin();
        var session = CreateOAuthSession(definition.Id, definition.Flow);
        session.Cancellation.CancelAfter(OAuthLifetime);
        session.Message = "Authorize your own OpenRouter account. Inference uses your OpenRouter credits, separately from TIALLA AI.";
        _ = RunOpenRouterLoginAsync(session, login, session.Cancellation.Token);
        return Task.FromResult(new AgentProviderLoginStart(definition.Id, definition.Name, definition.Flow,
            session.Id, login.AuthorizationUri.AbsoluteUri, string.Empty, string.Empty, 2, session.Message));
    }

    private async Task RunOpenRouterLoginAsync(OAuthSession session, OpenRouterPkceLogin login, CancellationToken token)
    {
        using (login)
        {
            try
            {
                var key = await login.CompleteAsync(AccountHttpClient, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                await SaveOAuthTokensAsync("openrouter", key, null, new JsonObject
                {
                    ["base_url"] = "https://openrouter.ai/api/v1",
                    ["auth_mode"] = "api_key",
                    ["source"] = "oauth-pkce",
                }, token).ConfigureAwait(false);
                session.Status = "approved";
                session.Message = "OpenRouter connected. Requests are billed to your own OpenRouter credits.";
            }
            catch (OperationCanceledException)
            {
                session.Status = DateTimeOffset.UtcNow >= session.ExpiresAt ? "expired" : "cancelled";
                session.Message = "OpenRouter login was cancelled or expired. No inference request was sent.";
            }
            catch (Exception exception)
            {
                session.Status = "error";
                session.Message = $"OpenRouter connection failed ({exception.GetType().Name}). Start a new authorization to retry.";
            }
        }
    }
}
