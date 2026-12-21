using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Voice;
using NAudio.Wave;

namespace LLATIA.Services.Voice;

public sealed class AgentMicrophoneCaptureService : IDisposable
{
    private readonly IVoiceInputService _voiceInput;
    private readonly ITtsService _tts;
    private readonly object _gate = new();
    private WaveInEvent? _waveIn;
    private WaveFileWriter? _writer;
    private TaskCompletionSource? _recordingStopped;
    private CancellationTokenSource? _limitCts;
    private Task<VoiceInputSession>? _stopTask;
    private string? _path;
    private bool _disposed;

    public AgentMicrophoneCaptureService(IVoiceInputService voiceInput, ITtsService tts)
    {
        _voiceInput = voiceInput ?? throw new ArgumentNullException(nameof(voiceInput));
        _tts = tts ?? throw new ArgumentNullException(nameof(tts));
    }

    public bool IsRecording
    {
        get { lock (_gate) return _waveIn is not null; }
    }

    public bool IsMicrophoneAvailable
    {
        get
        {
            try { return OperatingSystem.IsWindows() && WaveInEvent.DeviceCount > 0; }
            catch { return false; }
        }
    }

    public event Action? Changed;
    public event Action<VoiceInputSession>? CaptureCompleted;

    public Task StartAsync(int maxSeconds, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsMicrophoneAvailable)
            throw new InvalidOperationException("No Windows recording device is available.");

        lock (_gate)
        {
            if (_waveIn is not null) return Task.CompletedTask;
            _path = Path.Combine(Path.GetTempPath(), $"llatia-recording-{Guid.NewGuid():N}.wav");
            _recordingStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waveIn = new WaveInEvent
            {
                WaveFormat = new WaveFormat(16000, 16, 1),
                BufferMilliseconds = 100,
            };
            _writer = new WaveFileWriter(_path, _waveIn.WaveFormat);
            _waveIn.DataAvailable += OnDataAvailable;
            _waveIn.RecordingStopped += OnRecordingStopped;
            _waveIn.StartRecording();
            _limitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _ = StopAtLimitAsync(Math.Clamp(maxSeconds, 1, 3600), _limitCts.Token);
        }

        SafeChanged();
        return Task.CompletedTask;
    }

    public Task<VoiceInputSession> StopAndTranscribeAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_stopTask is not null) return _stopTask;
            if (_waveIn is null || _recordingStopped is null || string.IsNullOrWhiteSpace(_path))
            {
                return Task.FromResult(new VoiceInputSession
                {
                    Source = VoiceInputSource.Microphone,
                    State = VoiceInputState.Unavailable,
                    Error = "No microphone recording is active.",
                });
            }

            _limitCts?.Cancel();
            _stopTask = StopCoreAsync(_waveIn, _recordingStopped, _path, cancellationToken);
            return _stopTask;
        }
    }

    public void Cancel()
    {
        _voiceInput.Cancel();
        WaveInEvent? wave;
        lock (_gate)
        {
            _limitCts?.Cancel();
            wave = _waveIn;
        }
        try { wave?.StopRecording(); } catch { }
    }

    private async Task<VoiceInputSession> StopCoreAsync(
        WaveInEvent wave,
        TaskCompletionSource stopped,
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            wave.StopRecording();
            await stopped.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            var session = await _voiceInput.StartAsync(new VoiceInputRequest
            {
                Source = VoiceInputSource.AudioFile,
                FilePath = path,
                CorrelationId = Guid.NewGuid().ToString("N"),
            }, cancellationToken).ConfigureAwait(false);
            SafeCompleted(session with { Source = VoiceInputSource.Microphone });
            return session with { Source = VoiceInputSource.Microphone };
        }
        catch (OperationCanceledException)
        {
            var cancelled = new VoiceInputSession
            {
                Source = VoiceInputSource.Microphone,
                State = VoiceInputState.Cancelled,
                Error = "Cancelled.",
            };
            SafeCompleted(cancelled);
            return cancelled;
        }
        catch (Exception exception)
        {
            var failed = new VoiceInputSession
            {
                Source = VoiceInputSource.Microphone,
                State = VoiceInputState.Failed,
                Error = exception.Message,
            };
            SafeCompleted(failed);
            return failed;
        }
        finally
        {
            lock (_gate) _stopTask = null;
            if (!_tts.Policy.RetainAudio) TryDelete(path);
            SafeChanged();
        }
    }

    private async Task StopAtLimitAsync(int seconds, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken).ConfigureAwait(false);
            await StopAndTranscribeAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        lock (_gate)
        {
            _writer?.Write(e.Buffer, 0, e.BytesRecorded);
            _writer?.Flush();
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        TaskCompletionSource? completion;
        lock (_gate)
        {
            completion = _recordingStopped;
            _recordingStopped = null;
            if (_waveIn is not null)
            {
                _waveIn.DataAvailable -= OnDataAvailable;
                _waveIn.RecordingStopped -= OnRecordingStopped;
                _waveIn.Dispose();
            }
            _writer?.Dispose();
            _waveIn = null;
            _writer = null;
            _path = null;
            _limitCts?.Dispose();
            _limitCts = null;
        }

        if (e.Exception is not null) completion?.TrySetException(e.Exception);
        else completion?.TrySetResult();
        SafeChanged();
    }

    private void SafeChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }

    private void SafeCompleted(VoiceInputSession session)
    {
        try { CaptureCompleted?.Invoke(session); } catch { }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Cancel();
        lock (_gate)
        {
            _writer?.Dispose();
            _waveIn?.Dispose();
            _limitCts?.Dispose();
            _writer = null;
            _waveIn = null;
            _limitCts = null;
        }
    }
}
