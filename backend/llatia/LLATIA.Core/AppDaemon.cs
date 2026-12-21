using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Ai;
using LLATIA.Core.Memory;
using LLATIA.Core.Persona;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PersonaDef = LLATIA.Core.Persona.Persona;

namespace LLATIA.Core;

public sealed class AppDaemon : IHostedService, IDisposable
{
    private readonly ILogger<AppDaemon> _log;
    private readonly TiallaHostOptions _opts;
    private readonly AiEngineFactory _engines;
    private readonly IAiEngine _background;
    private readonly IPersonaService _persona;
    private readonly LoraWrapper _lora;
    private readonly MemoryIngestionService _ingestion;
    private readonly SharedModelHost _models;
    private volatile HostState _state = HostState.Initializing;

    public HostState State => _state;
    public event Action<HostState>? StateChanged;

    public AppDaemon(
        ILogger<AppDaemon> log,
        IOptions<TiallaHostOptions> options,
        AiEngineFactory engines,
        IAiEngine background,
        IPersonaService persona,
        LoraWrapper lora,
        MemoryIngestionService ingestion,
        SharedModelHost models)
    {
        _log = log;
        _opts = options.Value;
        _engines = engines;
        _background = background;
        _persona = persona;
        _lora = lora;
        _ingestion = ingestion;
        _models = models;
        _models.WeightsChanged += UpdateState;
        _engines.EngineChanged += OnEngineChanged;
        _engines.EngineUnloaded += UpdateState;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        SetState(HostState.Initializing);
        EnsureActivePersona();
        try
        {
            await _background.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning("Background AI setup failed ({ErrorType}).", ex.GetType().Name);
        }

        var started = await StartChatEngineAsync(cancellationToken).ConfigureAwait(false);
        SetState(started || _models.IsLoaded ? HostState.Online : _opts.HasLocal || _opts.HasCloud ? HostState.Faulted : HostState.Offline);
    }

    private void OnEngineChanged(IAiEngine _) => UpdateState();

    private void UpdateState()
    {
        if (State is HostState.Initializing or HostState.ShuttingDown or HostState.Stopped)
            return;

        SetState(_models.IsLoaded || _engines.Current?.IsReady == true ? HostState.Online : HostState.Offline);
    }

    private void EnsureActivePersona()
    {
        if (_persona.Active is not null) return;

        if (!_persona.All.Any(p => string.Equals(p.Id, "default", StringComparison.OrdinalIgnoreCase)))
        {
            _persona.Register(new PersonaDef
            {
                Id = "default",
                DisplayName = "LLATIA",
                Instruction = "You are LLATIA, a helpful AI assistant. Follow the user's instructions and acknowledge uncertainty.",
                TalkingStyle = "clear, concise",
                Constraints = new[] { "Keep replies brief unless asked for detail." }
            });
        }

        if (_opts.ActivePersonaId is { } id && _persona.SetActive(id))
            return;

        if (_persona.SetActive("default"))
            return;

        var first = _persona.All.FirstOrDefault();
        if (first is not null)
            _persona.SetActive(first.Id);
    }

    private async Task<bool> StartChatEngineAsync(CancellationToken ct)
    {
        if (_opts.PreferLocal && _opts.HasLocal && await TryStartLocalAsync(ct).ConfigureAwait(false)) return true;
        if (_opts.HasCloud && await TryStartCloudAsync(ct).ConfigureAwait(false)) return true;
        if (!_opts.PreferLocal && _opts.HasLocal && await TryStartLocalAsync(ct).ConfigureAwait(false)) return true;

        _log.LogInformation("No default AI engine is configured.");
        return false;
    }

    private async Task<bool> TryStartLocalAsync(CancellationToken ct)
    {
        try
        {
            await _engines.UseLocalAsync(_lora.BuildOptionsFor(_persona.Active?.Id), ct).ConfigureAwait(false);
            _log.LogInformation("Chat engine: local LlamaSharp ({Model}).", _engines.Current?.ModelId);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _log.LogWarning("Local engine setup failed ({ErrorType}). Falling back.", ex.GetType().Name);
            return false;
        }
    }

    private async Task<bool> TryStartCloudAsync(CancellationToken ct)
    {
        try
        {
            await _engines.UseCloudAsync(ct: ct).ConfigureAwait(false);
            _log.LogInformation("Chat engine: cloud ({Model}).", _engines.Current?.ModelId);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _log.LogWarning("Cloud engine setup failed ({ErrorType}).", ex.GetType().Name);
            return false;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        SetState(HostState.ShuttingDown);
        try
        {
            using var flushCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            flushCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _opts.ShutdownTimeoutSeconds)));
            await _ingestion.FlushPendingAsync(flushCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Final memory flush ended ({ErrorType}).", ex.GetType().Name);
        }
        SetState(HostState.Stopped);
    }

    private void SetState(HostState state)
    {
        if (_state == state) return;
        _state = state;
        try { StateChanged?.Invoke(state); }
        catch { }
    }

    public void Dispose()
    {
        _models.WeightsChanged -= UpdateState;
        _engines.EngineChanged -= OnEngineChanged;
        _engines.EngineUnloaded -= UpdateState;
    }
}
