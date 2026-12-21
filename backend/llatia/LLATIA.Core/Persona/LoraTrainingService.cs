
using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Ai;

namespace LLATIA.Core.Persona;

public enum LoraTrainingState { Idle, Running, Succeeded, Failed, Cancelled }

public sealed record LoraTrainingRequest
{
    public required string PersonaId { get; init; }

    public required string PythonExecutable { get; init; }

    public required string ScriptPath { get; init; }

    public string Arguments { get; init; } = string.Empty;

    public string? WorkingDirectory { get; init; }

    public required string OutputAdapterPath { get; init; }

    public float LoraScale { get; init; } = 1.0f;

    public bool ActivateOnSuccess { get; init; } = true;
}

public sealed record LoraTrainingResult(bool Success, bool EngineReloaded, string Message);

public sealed class LoraTrainingService
{
    private readonly AiEngineFactory _factory;
    private readonly LoraWrapper _lora;
    private readonly IPersonaService _persona;

    public LoraTrainingService(AiEngineFactory factory, LoraWrapper lora, IPersonaService persona)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _lora = lora ?? throw new ArgumentNullException(nameof(lora));
        _persona = persona ?? throw new ArgumentNullException(nameof(persona));
    }

    public LoraTrainingState State { get; private set; } = LoraTrainingState.Idle;
    public bool IsRunning => State == LoraTrainingState.Running;

    public event Action<LoraTrainingState>? StateChanged;

    public event Action<string>? OutputReceived;

    public event Action<double>? ProgressChanged;

    public event Action<LoraTrainingResult>? Completed;

    public void Cancel() { }

    public async Task<LoraTrainingResult> StartAsync(LoraTrainingRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await Task.Yield();
        return Finish(LoraTrainingState.Failed, new LoraTrainingResult(false, false,
            "Legacy direct LoRA training is disabled. Use ILoraTrainingSandbox so external scripts pass validation, approval, redacted logging, and adapter verification."));
    }

    private async Task<bool> ApplyTrainedAdapterAsync(LoraTrainingRequest request, CancellationToken ct)
    {
        _lora.Map(request.PersonaId, request.OutputAdapterPath, request.LoraScale);
        if (request.ActivateOnSuccess) _persona.SetActive(request.PersonaId);

        return await _lora.ApplyAsync(_factory, request.PersonaId, ct).ConfigureAwait(false);
    }

    private void OnLine(string? line)
    {
        if (line is null) return;
        OutputReceived?.Invoke(line);
        if (TryParseProgress(line, out var fraction)) ProgressChanged?.Invoke(fraction);
    }

    private static bool TryParseProgress(string line, out double fraction)
    {
        fraction = 0;

        var pct = Regex.Match(line, @"(\d{1,3}(?:\.\d+)?)\s*%");
        if (pct.Success && double.TryParse(pct.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var p))
        {
            fraction = Math.Clamp(p / 100.0, 0, 1);
            return true;
        }

        var ratio = Regex.Match(line, @"\b(\d+)\s*/\s*(\d+)\b");
        if (ratio.Success
            && double.TryParse(ratio.Groups[1].Value, out var num)
            && double.TryParse(ratio.Groups[2].Value, out var den)
            && den > 0)
        {
            fraction = Math.Clamp(num / den, 0, 1);
            return true;
        }

        return false;
    }

    private LoraTrainingResult Finish(LoraTrainingState state, LoraTrainingResult result)
    {
        SetState(state);
        Completed?.Invoke(result);
        return result;
    }

    private void SetState(LoraTrainingState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(state);
    }
}
