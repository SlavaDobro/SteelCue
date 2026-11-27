using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using SteelCue.Core.Audio;
using SteelCue.Core.Diagnostics;

namespace SteelCue.Audio;

/// <summary>
/// Захват системного звука (WASAPI loopback) и, по желанию, микрофона.
/// Каждым источником управляет свой супервизор: при пропаже устройства он
/// сообщает об этом и переподключается. Аудио на диск не записывается.
/// </summary>
public sealed class WasapiAudioCapture : IAudioCapture
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1.5);

    private readonly object _gate = new();
    private MMDeviceEnumerator? _enumerator;
    private MMDeviceNotificationClient? _notifications;
    private List<SourceRunner> _runners = [];
    private CaptureOptions? _options;

    public event Action<AudioSourceKind, ReadOnlyMemory<float>>? SamplesAvailable;

    public event Action<AudioSourceKind, float>? LevelChanged;

    public event Action<AudioSourceKind, CaptureHealth, string?>? HealthChanged;

    public async Task StartAsync(CaptureOptions options, CancellationToken cancellationToken)
    {
        await StopAsync().ConfigureAwait(false);

        var runners = new List<SourceRunner>
        {
            new(this, AudioSourceKind.System, options.OutputDeviceId),
        };

        if (options.MicrophoneEnabled)
        {
            runners.Add(new SourceRunner(this, AudioSourceKind.Microphone, options.MicrophoneDeviceId));
        }

        await Task.Run(() =>
        {
            var enumerator = new MMDeviceEnumerator();
            // Обработчики вызываются на служебном потоке Windows и только будят супервизор.
            var notifications = enumerator.CreateNotificationClient(useSynchronizationContext: false);
            notifications.DeviceStateChanged += (_, args) => OnDeviceStateChanged(args.DeviceId, args.NewState);
            notifications.DeviceAdded += (_, _) => SignalWaitingRunners();
            notifications.DeviceRemoved += (_, args) => SignalDevice(args.DeviceId);
            notifications.DefaultDeviceChanged += (_, args) => OnDefaultDeviceChanged(args.Flow, args.Role);
            lock (_gate)
            {
                _enumerator = enumerator;
                _notifications = notifications;
                _options = options;
                _runners = runners;
            }
        }, cancellationToken).ConfigureAwait(false);

        foreach (var runner in runners)
        {
            runner.Start();
        }

        // Системный звук обязателен: если он не запустился, сообщаем сразу.
        await runners[0].WaitForFirstAttemptAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync()
    {
        List<SourceRunner> runners;
        MMDeviceEnumerator? enumerator;
        MMDeviceNotificationClient? notifications;
        lock (_gate)
        {
            runners = _runners;
            enumerator = _enumerator;
            notifications = _notifications;
            _runners = [];
            _enumerator = null;
            _notifications = null;
            _options = null;
        }

        await Task.WhenAll(runners.Select(r => r.StopAsync())).ConfigureAwait(false);

        if (enumerator is not null)
        {
            await Task.Run(() =>
            {
                try
                {
                    notifications?.Dispose();
                }
                catch (Exception ex)
                {
                    Diag.Warn("Audio", $"Не удалось снять подписку на устройства: {ex.GetType().Name}.");
                }

                enumerator.Dispose();
            }).ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    private void OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        if (newState != DeviceState.Active)
        {
            SignalDevice(deviceId);
        }
        else
        {
            SignalWaitingRunners();
        }
    }

    private void OnDefaultDeviceChanged(DataFlow flow, Role role)
    {
        var kind = flow == DataFlow.Render ? AudioSourceKind.System : AudioSourceKind.Microphone;
        var expectedRole = kind == AudioSourceKind.System ? Role.Multimedia : Role.Communications;
        if (role != expectedRole)
        {
            return;
        }

        foreach (var runner in SnapshotRunners())
        {
            if (runner.Kind == kind && runner.FollowsDefault)
            {
                Diag.Info("Audio", $"Изменилось устройство по умолчанию: {kind}.");
                runner.RequestRestart();
            }
        }
    }

    private void SignalDevice(string deviceId)
    {
        foreach (var runner in SnapshotRunners())
        {
            if (runner.CurrentDeviceId == deviceId)
            {
                runner.RequestRestart();
            }
        }
    }

    private void SignalWaitingRunners()
    {
        foreach (var runner in SnapshotRunners())
        {
            runner.WakeIfWaiting();
        }
    }

    private List<SourceRunner> SnapshotRunners()
    {
        lock (_gate)
        {
            return [.. _runners];
        }
    }

    private void RaiseSamples(AudioSourceKind kind, ReadOnlyMemory<float> samples) => SamplesAvailable?.Invoke(kind, samples);

    private void RaiseLevel(AudioSourceKind kind, float level) => LevelChanged?.Invoke(kind, level);

    private void RaiseHealth(AudioSourceKind kind, CaptureHealth health, string? message) =>
        HealthChanged?.Invoke(kind, health, message);

    private sealed class SourceRunner
    {
        private const int LevelIntervalMs = 66;
        private const int SilenceTickMs = 100;
        private const int SilenceGapMs = 150;

        private readonly WasapiAudioCapture _owner;
        private readonly string? _deviceId;
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _firstAttempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _audioGate = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private SemaphoreSlim _restart = new(0);
        private Task? _supervisor;
        private volatile string? _currentDeviceId;
        private volatile bool _waiting;
        private PcmDecoder? _decoder;
        private StreamingResampler? _resampler;
        private long _lastDataMs;
        private long _lastLevelMs;
        private float _levelPeak;

        public SourceRunner(WasapiAudioCapture owner, AudioSourceKind kind, string? deviceId)
        {
            _owner = owner;
            Kind = kind;
            _deviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId;
        }

        public AudioSourceKind Kind { get; }

        public bool FollowsDefault => _deviceId is null;

        public string? CurrentDeviceId => _currentDeviceId;

        public void Start() => _supervisor = Task.Run(SuperviseAsync);

        public Task WaitForFirstAttemptAsync(CancellationToken cancellationToken) =>
            _firstAttempt.Task.WaitAsync(cancellationToken);

        public void RequestRestart() => ReleaseRestart();

        public void WakeIfWaiting()
        {
            if (_waiting)
            {
                ReleaseRestart();
            }
        }

        public async Task StopAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            ReleaseRestart();

            if (_supervisor is not null)
            {
                try
                {
                    await _supervisor.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    Diag.Warn("Audio", $"{Kind}: остановка захвата заняла больше ожидаемого.");
                }
            }

            _owner.RaiseHealth(Kind, CaptureHealth.Stopped, null);
            _owner.RaiseLevel(Kind, 0);
        }

        private void ReleaseRestart()
        {
            try
            {
                if (_restart.CurrentCount == 0)
                {
                    _restart.Release();
                }
            }
            catch (SemaphoreFullException)
            {
            }
        }

        private async Task SuperviseAsync()
        {
            var token = _stop.Token;
            var hadFailure = false;

            while (!token.IsCancellationRequested)
            {
                WasapiRecorder? capture = null;
                MMDevice? device = null;
                MMDeviceEnumerator? enumerator = null;
                Timer? silenceTimer = null;
                var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                try
                {
                    _restart = new SemaphoreSlim(0);
                    enumerator = new MMDeviceEnumerator();
                    device = ResolveDevice(enumerator);
                    _currentDeviceId = device.ID;

                    var builder = new WasapiRecorderBuilder().WithDevice(device).WithSharedMode();
                    if (Kind == AudioSourceKind.System)
                    {
                        builder = builder.WithLoopbackCapture();
                    }

                    capture = builder.Build();
                    var format = capture.WaveFormat;
                    lock (_audioGate)
                    {
                        _decoder = new PcmDecoder(format);
                        _resampler = new StreamingResampler(format.SampleRate);
                        _lastDataMs = _clock.ElapsedMilliseconds;
                    }

                    capture.DataAvailable += OnDataAvailable;
                    capture.RecordingStopped += (_, args) =>
                    {
                        if (args.Exception is not null)
                        {
                            Diag.Error("Audio", $"{Kind}: захват прерван.", args.Exception);
                        }

                        stopped.TrySetResult();
                        ReleaseRestart();
                    };

                    capture.StartRecording();

                    if (Kind == AudioSourceKind.System)
                    {
                        // В тишине loopback не присылает данных: дополняем поток нулями,
                        // иначе конец реплики не определится.
                        silenceTimer = new Timer(_ => InjectSilence(), null, SilenceTickMs, SilenceTickMs);
                    }

                    Diag.Info("Audio", $"{Kind}: захват запущен, {format.SampleRate} Гц, {format.Channels} кан.");
                    _owner.RaiseHealth(Kind, CaptureHealth.Running, device.FriendlyName);
                    hadFailure = false;
                    _waiting = false;
                    _firstAttempt.TrySetResult();

                    await _restart.WaitAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    if (!hadFailure)
                    {
                        Diag.Error("Audio", $"{Kind}: не удалось запустить захват.", ex);
                    }

                    hadFailure = true;
                    _owner.RaiseHealth(Kind, CaptureHealth.Reconnecting, DescribeFailure(ex));
                    _firstAttempt.TrySetResult();
                }
                finally
                {
                    if (silenceTimer is not null)
                    {
                        await silenceTimer.DisposeAsync().ConfigureAwait(false);
                    }

                    await ShutdownCaptureAsync(capture, stopped).ConfigureAwait(false);
                    device?.Dispose();
                    enumerator?.Dispose();
                    _currentDeviceId = null;
                }

                if (token.IsCancellationRequested)
                {
                    break;
                }

                if (!hadFailure)
                {
                    _owner.RaiseHealth(Kind, CaptureHealth.Reconnecting, "Устройство отключено. Переподключаюсь…");
                }

                _owner.RaiseLevel(Kind, 0);
                _waiting = true;
                try
                {
                    await _restart.WaitAsync(RetryDelay, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            _firstAttempt.TrySetResult();
        }

        private async Task ShutdownCaptureAsync(WasapiRecorder? capture, TaskCompletionSource stopped)
        {
            if (capture is null)
            {
                return;
            }

            capture.DataAvailable -= OnDataAvailable;
            try
            {
                if (capture.CaptureState != CaptureState.Stopped)
                {
                    capture.StopRecording();
                    await stopped.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                Diag.Warn("Audio", $"{Kind}: устройство не ответило при остановке ({ex.GetType().Name}).");
            }

            try
            {
                capture.Dispose();
            }
            catch (Exception ex)
            {
                Diag.Warn("Audio", $"{Kind}: ошибка освобождения устройства ({ex.GetType().Name}).");
            }
        }

        private MMDevice ResolveDevice(MMDeviceEnumerator enumerator)
        {
            var flow = Kind == AudioSourceKind.System ? DataFlow.Render : DataFlow.Capture;
            var role = Kind == AudioSourceKind.System ? Role.Multimedia : Role.Communications;

            if (_deviceId is not null)
            {
                var device = enumerator.GetDevice(_deviceId);
                if (device.State != DeviceState.Active)
                {
                    device.Dispose();
                    throw new InvalidOperationException("Выбранное устройство недоступно.");
                }

                return device;
            }

            if (!enumerator.HasDefaultAudioEndpoint(flow, role))
            {
                throw new InvalidOperationException("В системе нет активного аудиоустройства.");
            }

            return enumerator.GetDefaultAudioEndpoint(flow, role);
        }

        private void OnDataAvailable(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
        {
            if (buffer.IsEmpty)
            {
                return;
            }

            try
            {
                lock (_audioGate)
                {
                    if (_decoder is null || _resampler is null)
                    {
                        return;
                    }

                    var mono = _decoder.DecodeToMono(buffer);
                    if ((flags & AudioClientBufferFlags.Silent) != 0)
                    {
                        // При флаге Silent содержимое буфера не определено.
                        Array.Clear(mono);
                    }

                    var resampled = _resampler.Process(mono);
                    _lastDataMs = _clock.ElapsedMilliseconds;
                    UpdateLevel(mono);

                    if (resampled.Length > 0)
                    {
                        _owner.RaiseSamples(Kind, resampled);
                    }
                }
            }
            catch (Exception ex)
            {
                Diag.Error("Audio", $"{Kind}: ошибка обработки буфера.", ex);
            }
        }

        private void InjectSilence()
        {
            try
            {
                lock (_audioGate)
                {
                    var now = _clock.ElapsedMilliseconds;
                    var gap = now - _lastDataMs;
                    if (gap < SilenceGapMs)
                    {
                        return;
                    }

                    _lastDataMs = now;
                    var samples = new float[Math.Min(gap, 2_000) * SpeechAudio.SampleRate / 1000];
                    _owner.RaiseSamples(Kind, samples);
                    _owner.RaiseLevel(Kind, 0);
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void UpdateLevel(ReadOnlySpan<float> samples)
        {
            foreach (var sample in samples)
            {
                var magnitude = Math.Abs(sample);
                if (magnitude > _levelPeak)
                {
                    _levelPeak = magnitude;
                }
            }

            var now = _clock.ElapsedMilliseconds;
            if (now - _lastLevelMs >= LevelIntervalMs)
            {
                _lastLevelMs = now;
                _owner.RaiseLevel(Kind, Math.Min(1f, _levelPeak));
                _levelPeak = 0;
            }
        }

        private string DescribeFailure(Exception exception)
        {
            var source = Kind == AudioSourceKind.System ? "Устройство вывода" : "Микрофон";
            return exception switch
            {
                UnauthorizedAccessException => "Нет доступа к микрофону. Разрешите его в параметрах конфиденциальности Windows.",
                NotSupportedException => $"{source}: неподдерживаемый формат звука.",
                _ => $"{source} недоступен. Жду подключения…",
            };
        }
    }
}
