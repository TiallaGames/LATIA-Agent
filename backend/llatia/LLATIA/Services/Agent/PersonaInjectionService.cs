using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;
using LLATIA.Agent.Memory;
using LLATIA.Agent.SystemPrompt;
using LLATIA.Core.Persona;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LLATIA.Services.Agent;

public sealed record PersonaAgentBinding(
    string PersonaId,
    string PersonalityName,
    string ProfileName)
{
    public const string PersonalityPrefix = "llatia_";
    public const string ProfilePrefix = "llatia-";

    public static PersonaAgentBinding Create(string personaId)
    {
        var normalized = MemoryScopeResolver.NormalizePersonaId(personaId);
        return new PersonaAgentBinding(
            normalized,
            PersonalityPrefix + normalized,
            ProfilePrefix + normalized);
    }

    public static PersonaAgentBinding? FromPersonality(string? personality)
    {
        if (string.IsNullOrWhiteSpace(personality)
            || !personality.StartsWith(PersonalityPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            return Create(personality[PersonalityPrefix.Length..]);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}

public interface IPersonaInjectionService
{
    PersonaAgentBinding? ActiveBinding { get; }

    Task<PersonaAgentBinding?> SynchronizeActivePersonaAsync(
        CancellationToken cancellationToken = default);
}

public sealed class PersonaInjectionService :
    IPersonaInjectionService,
    IHostedService,
    IAsyncDisposable
{
    private const string FullPromptSectionId = "persona.fullprompt";
    private const string SoulFileName = "SOUL.md";
    private static readonly string SoulText =
        "# LLATIA\n\n" + SystemPromptComposer.DefaultAgentIdentity + "\n";

    private readonly AgentHome _home;
    private readonly AgentConfigStore _config;
    private readonly IPersonaService _personas;
    private readonly IPromptPreviewService _preview;
    private readonly ILogger<PersonaInjectionService> _logger;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _pendingGate = new();
    private Task _pendingSync = Task.CompletedTask;
    private PersonaAgentBinding? _activeBinding;
    private int _started;
    private int _stopped;

    public PersonaInjectionService(
        AgentEngineHost host,
        IPersonaService personas,
        IPromptPreviewService preview,
        ILogger<PersonaInjectionService> logger)
        : this(
            host?.Home ?? throw new ArgumentNullException(nameof(host)),
            host.ConfigurationStore,
            personas,
            preview,
            logger)
    {
    }

    public PersonaInjectionService(
        AgentHome home,
        AgentConfigStore config,
        IPersonaService personas,
        IPromptPreviewService preview,
        ILogger<PersonaInjectionService> logger)
    {
        _home = home ?? throw new ArgumentNullException(nameof(home));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _personas = personas ?? throw new ArgumentNullException(nameof(personas));
        _preview = preview ?? throw new ArgumentNullException(nameof(preview));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public PersonaAgentBinding? ActiveBinding => Volatile.Read(ref _activeBinding);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        _personas.PersonaChanged += OnPersonaChanged;
        _preview.Changed += OnPreviewChanged;
        try
        {
            await SynchronizeAllAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                "Persona injection startup was skipped after {ErrorType}.",
                exception.GetType().Name);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        _personas.PersonaChanged -= OnPersonaChanged;
        _preview.Changed -= OnPreviewChanged;
        _lifetime.Cancel();

        Task pending;
        lock (_pendingGate)
        {
            pending = _pendingSync;
        }

        try
        {
            await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task<PersonaAgentBinding?> SynchronizeActivePersonaAsync(
        CancellationToken cancellationToken = default)
    {
        if (_personas.Active is not { } active)
        {
            Volatile.Write(ref _activeBinding, null);
            return null;
        }

        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteSoulOnceAsync(cancellationToken).ConfigureAwait(false);
            var binding = await SynchronizePersonaCoreAsync(active, cancellationToken)
                .ConfigureAwait(false);
            Volatile.Write(ref _activeBinding, binding);
            return binding;
        }
        finally
        {
            _syncGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _lifetime.Dispose();
        _syncGate.Dispose();
    }

    private async Task SynchronizeAllAsync(CancellationToken cancellationToken)
    {
        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteSoulOnceAsync(cancellationToken).ConfigureAwait(false);
            var activeId = _personas.Active?.Id;
            PersonaAgentBinding? activeBinding = null;
            foreach (var persona in _personas.All.OrderBy(item => item.Id, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var binding = await SynchronizePersonaCoreAsync(persona, cancellationToken)
                        .ConfigureAwait(false);
                    if (string.Equals(persona.Id, activeId, StringComparison.OrdinalIgnoreCase))
                    {
                        activeBinding = binding;
                    }
                }
                catch (ArgumentException)
                {
                    _logger.LogWarning(
                        "Persona {PersonaId} cannot be mapped to an Agent profile.",
                        persona.Id);
                }
            }

            Volatile.Write(ref _activeBinding, activeBinding);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task<PersonaAgentBinding> SynchronizePersonaCoreAsync(
        Persona persona,
        CancellationToken cancellationToken)
    {
        var binding = PersonaAgentBinding.Create(persona.Id);
        var generated = _preview.Preview(new PromptPreviewRequest
        {
            PersonaId = persona.Id,
            IncludeFullPrompt = true,
        });
        var prompt = generated.Sections.FirstOrDefault(
            section => section.IsFullPrompt
                       && string.Equals(section.Id, FullPromptSectionId, StringComparison.Ordinal))?.Content;
        if (string.IsNullOrWhiteSpace(prompt))
        {
            throw new InvalidOperationException(
                "PromptPreviewService did not provide the policy-gated full persona prompt.");
        }

        var key = $"agent.personalities.{binding.PersonalityName}";
        var snapshot = await AgentConfigSnapshot.LoadAsync(
            _home,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!string.Equals(snapshot.Resolve(key)?.ToString(), prompt, StringComparison.Ordinal))
        {
            await _config.SetAsync(key, prompt, cancellationToken).ConfigureAwait(false);
        }

        return binding;
    }

    private async Task WriteSoulOnceAsync(CancellationToken cancellationToken)
    {
        var path = Path.Combine(_home.Directory, SoulFileName);
        Directory.CreateDirectory(_home.Directory);
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read,
                4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
            await writer.WriteAsync(SoulText.AsMemory(), cancellationToken).ConfigureAwait(false);
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException) when (File.Exists(path))
        {
        }
    }

    private void OnPersonaChanged(Persona? persona)
    {
        if (persona is null)
        {
            Volatile.Write(ref _activeBinding, null);
        }

        QueueSynchronization();
    }

    private void OnPreviewChanged() => QueueSynchronization();

    private void QueueSynchronization()
    {
        if (_lifetime.IsCancellationRequested)
        {
            return;
        }

        lock (_pendingGate)
        {
            _pendingSync = RunQueuedSynchronizationAsync(_pendingSync, _lifetime.Token);
        }
    }

    private async Task RunQueuedSynchronizationAsync(
        Task previous,
        CancellationToken cancellationToken)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch
        {
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            await SynchronizeAllAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                "Persona injection refresh failed ({ErrorType}).",
                exception.GetType().Name);
        }
    }
}
