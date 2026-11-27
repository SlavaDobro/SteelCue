using System.Text;
using SteelCue.Core.Conversation;
using SteelCue.Core.Diagnostics;
using SteelCue.Core.Settings;
using SteelCue.Core.Speech;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace SteelCue.Speech.Whisper;

public sealed record WhisperEngineOptions(
    string ModelPath,
    RecognitionLanguage Language,
    ComputePreference Compute);

/// <summary>Локальное распознавание через whisper.cpp. Звук не покидает компьютер.</summary>
public sealed class WhisperTranscriber : ITranscriber
{
    private const int MinSamplesForDetection = 16_000;
    private static readonly object RuntimeGate = new();
    private static bool _runtimeConfigured;

    private readonly WhisperFactory _factory;
    private readonly RecognitionLanguage _languageMode;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private WhisperProcessor? _processor;
    private string? _prompt;
    private string _lastLanguage;

    private WhisperTranscriber(WhisperFactory factory, RecognitionLanguage languageMode, string backendName)
    {
        _factory = factory;
        _languageMode = languageMode;
        BackendName = backendName;
        _lastLanguage = languageMode == RecognitionLanguage.English ? "en" : "ru";
    }

    public string BackendName { get; }

    public static Task<WhisperTranscriber> LoadAsync(WhisperEngineOptions options, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(options.ModelPath))
            {
                throw new FileNotFoundException("Файл модели Whisper не найден.");
            }

            ConfigureRuntime();

            var factoryOptions = new WhisperFactoryOptions { UseGpu = options.Compute != ComputePreference.Cpu };
            var factory = CreateFactory(options.ModelPath, factoryOptions);

            var library = RuntimeOptions.LoadedLibrary?.ToString() ?? "unknown";
            var backend = options.Compute == ComputePreference.Cpu || library.StartsWith("Cpu", StringComparison.OrdinalIgnoreCase)
                ? "CPU"
                : $"GPU ({library})";

            if (options.Compute == ComputePreference.Gpu && backend == "CPU")
            {
                Diag.Warn("Whisper", "GPU недоступен, используется CPU.");
            }

            Diag.Info("Whisper", $"Модель загружена, бэкенд: {backend}.");
            var transcriber = new WhisperTranscriber(factory, options.Language, backend);

            // Прогрев: на GPU первый проход компилирует шейдеры и может занять несколько секунд.
            // Пусть это случится на этапе загрузки, а не на первой реплике собеседника.
            transcriber.EnsureProcessor(null);
            transcriber._processor!.Process(new float[MinSamplesForDetection]);
            cancellationToken.ThrowIfCancellationRequested();
            return transcriber;
        }, cancellationToken);

    public async Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureProcessor(request.Prompt);

            // Язык определяется в том же проходе, что и распознавание: отдельное
            // определение стоило бы ещё одного прогона энкодера (~40 % времени).
            var detect = _languageMode == RecognitionLanguage.Auto
                         && !request.IsInterim
                         && request.Samples.Length >= MinSamplesForDetection;
            var language = _languageMode switch
            {
                RecognitionLanguage.Russian => "ru",
                RecognitionLanguage.English => "en",
                _ => detect ? "auto" : _lastLanguage,
            };

            var (text, detected) = await RunAsync(request.Samples, language, cancellationToken).ConfigureAwait(false);
            if (detect)
            {
                if (detected is "ru" or "en")
                {
                    _lastLanguage = detected;
                }
                else if (text.Length > 0)
                {
                    // Whisper выбрал третий язык: распознаём заново как русский или английский.
                    (text, _) = await RunAsync(request.Samples, _lastLanguage, cancellationToken).ConfigureAwait(false);
                }

                language = _lastLanguage;
            }

            // Whisper иногда повторяет подсказку на тишине.
            if (_prompt is not null
                && TranscriptFilter.Normalize(text) == TranscriptFilter.Normalize(_prompt))
            {
                text = string.Empty;
            }

            return new TranscriptionResult(text, language);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_processor is not null)
            {
                await _processor.DisposeAsync().ConfigureAwait(false);
                _processor = null;
            }

            _factory.Dispose();
        }
        finally
        {
            _lock.Release();
        }
    }

    private static void ConfigureRuntime()
    {
        lock (RuntimeGate)
        {
            if (_runtimeConfigured)
            {
                return;
            }

            // Vulkan работает на видеокартах NVIDIA, AMD и Intel; без него — откат на CPU.
            RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx];
            _runtimeConfigured = true;
        }
    }

    private static WhisperFactory CreateFactory(string modelPath, WhisperFactoryOptions options)
    {
        // whisper.cpp открывает файл через узкие строки: путь с кириллицей читаем в память сами.
        if (modelPath.All(char.IsAscii))
        {
            return WhisperFactory.FromPath(modelPath, options);
        }

        Diag.Info("Whisper", "Путь к модели не ASCII, загрузка через буфер.");
        return WhisperFactory.FromBuffer(File.ReadAllBytes(modelPath), options);
    }

    private void EnsureProcessor(string? prompt)
    {
        if (_processor is not null && _prompt == prompt)
        {
            return;
        }

        _processor?.Dispose();

        var builder = _factory.CreateBuilder()
            .WithLanguage(_lastLanguage)
            .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 2, 8))
            .WithNoSpeechThreshold(0.6f)
            .WithTemperature(0f);

        if (!string.IsNullOrWhiteSpace(prompt))
        {
            builder = builder.WithPrompt(prompt);
        }

        _processor = builder.Build();
        _prompt = prompt;
    }

    private async Task<(string Text, string? Language)> RunAsync(
        float[] samples,
        string language,
        CancellationToken cancellationToken)
    {
        _processor!.ChangeLanguage(language);
        var builder = new StringBuilder();
        string? detected = null;
        await foreach (var segment in _processor.ProcessAsync(samples, cancellationToken).ConfigureAwait(false))
        {
            builder.Append(segment.Text);
            detected ??= segment.Language;
        }

        return (builder.ToString().Trim(), detected);
    }
}
