using System.Text.Json;
using Microsoft.Extensions.Hosting;

namespace LLATIA.Core.Identity;

public enum TiallaAccountStatus { SignedOut, Checking, SignedIn, Offline, SignInRequired }

public sealed record TiallaAccountState(TiallaAccountStatus Status, TiallaAccountProfile? Profile, string Message);

public sealed class TiallaAccountService(TiallaAccountClient client, ISecureTokenVault vault) : BackgroundService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TiallaAccountSession? _session;
    private volatile TiallaAccountState _state = new(TiallaAccountStatus.SignedOut, null, "Sign in to your TIALLA account.");
    public TiallaAccountState State => _state;
    public event Action? Changed;

    public async Task<JsonElement> DeviceTicketAsync(string owner, CancellationToken ct)
    {
        var token = await GetAiAccessTokenAsync(ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (token is null || _session?.AccessToken != token || _session.User.Uuid != owner)
                throw new InvalidOperationException("请先登录已验证的 TIALLA 账号。");
            return await client.DeviceTicketAsync(token, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task<string?> GetAiAccessTokenAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_session is null || !_session.User.IsEmailVerified) return null;
            var now = DateTimeOffset.UtcNow;
            if (_session.RefreshExpiresAt <= now) { await ExpireAsync().ConfigureAwait(false); return null; }
            if (_session.AccessExpiresAt <= now.AddMinutes(2))
                await CommitAsync(await RefreshSameAccountAsync(_session, ct).ConfigureAwait(false)).ConfigureAwait(false);
            if (_session is null || !_session.User.IsEmailVerified) return null;
            LLATIA.Trust.SecretRedactor.RememberKnownSecret(_session.AccessToken);
            return _session.AccessToken;
        }
        catch (TiallaAccountException ex) when (!ex.IsTransient)
        {
            await ExpireAsync().ConfigureAwait(false);
            return null;
        }
        finally { _gate.Release(); }
    }

    public async Task<JsonElement> AiBillingAsync(string action, JsonElement payload, CancellationToken ct = default)
    {
        var token = await GetAiAccessTokenAsync(ct).ConfigureAwait(false);
        if (token is null) throw new InvalidOperationException("请先登录 TIALLA 账号。");
        return await client.AiBillingAsync(token, action, payload, ct).ConfigureAwait(false);
    }

    public async Task<JsonElement?> GetAiAccessAsync(CancellationToken ct = default)
    {
        var token = await GetAiAccessTokenAsync(ct).ConfigureAwait(false);
        return token is null ? null : await client.GetAiAccessAsync(token, ct).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await RestoreAsync(stoppingToken).ConfigureAwait(false); }
        catch (TiallaAccountException ex) { Publish(TiallaAccountStatus.Offline, ex.Message); }
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await _gate.WaitAsync(stoppingToken).ConfigureAwait(false);
            try
            {
                if (_session is not null)
                    await ValidateAsync(stoppingToken, force: State.Status == TiallaAccountStatus.Offline).ConfigureAwait(false);
            }
            catch (TiallaAccountException ex) { Publish(TiallaAccountStatus.Offline, ex.Message); }
            finally { _gate.Release(); }
        }
    }

    public async Task RestoreAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_session is not null) return;
            var saved = await vault.ReadTokenAsync().ConfigureAwait(false);
            if (string.IsNullOrEmpty(saved)) return;
            try { _session = JsonSerializer.Deserialize<TiallaAccountSession>(saved); }
            catch (JsonException) { }
            if (_session is null || _session.User is null || string.IsNullOrWhiteSpace(_session.AccessToken)
                || string.IsNullOrWhiteSpace(_session.RefreshToken))
            {
                await ClearAsync().ConfigureAwait(false);
                return;
            }
            LLATIA.Trust.SecretRedactor.RememberKnownSecret(_session.AccessToken);
            LLATIA.Trust.SecretRedactor.RememberKnownSecret(_session.RefreshToken);
            await ValidateAsync(ct, force: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Publish(TiallaAccountStatus.SignedOut, "The encrypted account store is unavailable.");
        }
        finally { _gate.Release(); }
    }

    public async Task LoginAsync(string identifier, string password, string? factor, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_session is not null)
                throw new TiallaAccountException("signed_in", "Sign out before switching accounts.");
            Publish(TiallaAccountStatus.Checking, "Signing in…");
            var session = await client.LoginAsync(identifier, password, factor, ct).ConfigureAwait(false);
            await CommitAsync(session).ConfigureAwait(false);
        }
        catch (TiallaAccountException ex)
        {
            Publish(_session is null ? TiallaAccountStatus.SignedOut : TiallaAccountStatus.SignedIn, ex.Message);
            throw;
        }
        catch (OperationCanceledException)
        {
            Publish(TiallaAccountStatus.SignedOut, "Sign-in cancelled.");
            throw;
        }
        finally { _gate.Release(); }
    }

    public Task RequestRegistrationCodeAsync(string email, CancellationToken ct = default)
        => client.RequestRegistrationCodeAsync(email, ct);

    public Task RegisterAsync(string userid, string email, string username, string password, string code, CancellationToken ct = default)
        => client.RegisterAsync(userid, email, username, password, code, ct);

    public async Task CheckAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { if (_session is not null) await ValidateAsync(ct, force: true).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private async Task ValidateAsync(CancellationToken ct, bool force)
    {
        var session = _session;
        if (session is null) return;
        try
        {
            if (session.RefreshExpiresAt <= DateTimeOffset.UtcNow)
            {
                await ExpireAsync().ConfigureAwait(false);
                return;
            }
            if (session.AccessExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(2))
            {
                await CommitAsync(await RefreshSameAccountAsync(session, ct).ConfigureAwait(false)).ConfigureAwait(false);
                return;
            }
            if (force)
            {
                try
                {
                    var profile = await client.GetProfileAsync(session.AccessToken, ct).ConfigureAwait(false);
                    if (!string.Equals(profile.Uuid, session.User.Uuid, StringComparison.OrdinalIgnoreCase))
                        throw new TiallaAccountException("unauthorized", "The account session changed.");
                    _session = session with { User = profile };
                    Publish(TiallaAccountStatus.SignedIn, "Signed in.");
                }
                catch (TiallaAccountException ex) when (ex.Code == "unauthorized")
                {
                    await CommitAsync(await RefreshSameAccountAsync(session, ct).ConfigureAwait(false)).ConfigureAwait(false);
                }
            }
        }
        catch (TiallaAccountException ex) when (ex.IsTransient)
        {
            Publish(TiallaAccountStatus.Offline, ex.Message);
        }
        catch (TiallaAccountException)
        {
            await ExpireAsync().ConfigureAwait(false);
        }
    }

    private async Task<TiallaAccountSession> RefreshSameAccountAsync(TiallaAccountSession previous, CancellationToken ct)
    {
        var refreshed = await client.RefreshAsync(previous.RefreshToken, ct).ConfigureAwait(false);
        if (!string.Equals(refreshed.User.Uuid, previous.User.Uuid, StringComparison.OrdinalIgnoreCase))
            throw new TiallaAccountException("unauthorized", "The account session changed.");
        return refreshed;
    }

    private async Task CommitAsync(TiallaAccountSession session)
    {
        _session = session;
        try
        {
            await vault.SaveTokenAsync(JsonSerializer.Serialize(session)).ConfigureAwait(false);
            Publish(TiallaAccountStatus.SignedIn, "Signed in.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Publish(TiallaAccountStatus.SignedIn, "Signed in for this process. The encrypted session could not be saved.");
        }
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = _session;
            var message = "Signed out.";
            try
            {
                if (session is not null)
                {
                    var token = session.AccessToken;
                    var refreshedForLogout = session.AccessExpiresAt <= DateTimeOffset.UtcNow
                        && session.RefreshExpiresAt > DateTimeOffset.UtcNow;
                    if (refreshedForLogout)
                        token = (await RefreshSameAccountAsync(session, ct).ConfigureAwait(false)).AccessToken;
                    try
                    {
                        await client.LogoutAsync(token, ct).ConfigureAwait(false);
                    }
                    catch (TiallaAccountException ex) when (ex.Code == "unauthorized" && !refreshedForLogout && session.RefreshExpiresAt > DateTimeOffset.UtcNow)
                    {
                        var refreshed = await RefreshSameAccountAsync(session, ct).ConfigureAwait(false);
                        await client.LogoutAsync(refreshed.AccessToken, ct).ConfigureAwait(false);
                    }
                }
            }
            catch (TiallaAccountException ex)
            {
                if (ex.Code != "unauthorized")
                    message = "Signed out locally. TIALLA could not confirm remote session revocation.";
            }
            finally
            {
                await ClearAsync().ConfigureAwait(false);
                Publish(TiallaAccountStatus.SignedOut, message);
            }
        }
        finally { _gate.Release(); }
    }

    private async Task ExpireAsync()
    {
        await ClearAsync().ConfigureAwait(false);
        Publish(TiallaAccountStatus.SignInRequired, "Your TIALLA session expired. Sign in again.");
    }

    private async Task ClearAsync()
    {
        _session = null;
        try
        {
            await vault.SaveTokenAsync("").ConfigureAwait(false);
            await vault.ClearTokenAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Publish(TiallaAccountStatus.SignedOut, "Signed out for this process. The encrypted session could not be cleared.");
            throw new TiallaAccountException("storage", "The encrypted session could not be cleared.");
        }
    }

    private void Publish(TiallaAccountStatus status, string message)
    {
        _state = new TiallaAccountState(status, _session?.User, message);
        try { Changed?.Invoke(); } catch { }
    }
}
