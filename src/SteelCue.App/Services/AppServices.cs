using SteelCue.App.Interop;
using SteelCue.Audio;
using SteelCue.Core.Audio;
using SteelCue.Core.Conversation;
using SteelCue.Core.Hints;
using SteelCue.Core.Llm;
using SteelCue.Core.Settings;
using SteelCue.Core.Speech;
using SteelCue.Providers;
using SteelCue.Providers.Realtime;

namespace SteelCue.App.Services;

/// <summary>Точка сборки приложения.</summary>
public sealed class AppServices : IAsyncDisposable
{
    private const int MaxPromptChars = 180;

    public AppServices()
    {
        SettingsStore = new SettingsStore();
        Settings = SettingsStore.Load();
        Secrets = new CredentialStore();
        Providers = ProviderCatalog.CreateDefault();
        Devices = new AudioDeviceCatalog();
        Conversation = new ConversationStore(Settings.Hints.ContextEntries, Settings.Hints.ContextChars);
        Transcribers = new TranscriberHost(() => Settings.Speech);
        Realtime = new RealtimeHub();
        RealtimeAnswers = new RealtimeAnswerProvider(Realtime);

        Session = new SessionController(
            new WasapiAudioCapture(),
            CreatePipelineAsync,
            Conversation,
            BuildSessionConfig);

        Hints = new HintOrchestrator(
            Conversation,
            BuildHintRuntime,
            () => Session.IsRemoteSpeaking,
            BuildHintOptions());
        Hints.AutoEnabled = Settings.Hints.AutoMode;

        Session.RemoteSpeechStarted += WarmUpProvider;
        Session.StateChanged += state =>
        {
            if (state == SessionState.Listening)
            {
                WarmUpProvider();
            }
        };
    }

    private long _lastWarmUp = long.MinValue / 2;

    public SettingsStore SettingsStore { get; }

    public AppSettings Settings { get; private set; }

    public ISecretStore Secrets { get; }

    public LlmProviderRegistry Providers { get; }

    public IAudioDeviceCatalog Devices { get; }

    public ConversationStore Conversation { get; }

    public TranscriberHost Transcribers { get; }

    public SessionController Session { get; }

    public HintOrchestrator Hints { get; }

    public RealtimeHub Realtime { get; }

    public RealtimeAnswerProvider RealtimeAnswers { get; }

    public bool IsRealtimeMode => Settings.Speech.Engine == SpeechEngine.OpenAiRealtime;

    /// <summary>Номера вкладок окна настроек.</summary>
    public const int ModelsTab = 0;
    public const int SpeechTab = 2;

    /// <summary>Что ещё нужно настроить перед работой. Ключи не читаются наружу, только факт их наличия.</summary>
    public SetupStatus GetSetupStatus()
    {
        bool HasKey(string providerId)
        {
            try
            {
                return !string.IsNullOrEmpty(Secrets.Get(SecretName(providerId)));
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }

        if (IsRealtimeMode)
        {
            var ready = HasKey("openai") || !string.IsNullOrWhiteSpace(Settings.Speech.RealtimeEndpoint);
            var text = ready ? "Режим Realtime: ключ OpenAI добавлен" : "Добавьте ключ OpenAI для режима Realtime";
            return new SetupStatus(ready, text, ready, ready ? $"Отвечает {Settings.Speech.RealtimeModel}" : "Ответы даёт та же Realtime-модель");
        }

        var spec = SteelCue.Speech.Whisper.WhisperModelManager.Find(Settings.Speech.ModelName);
        var speechReady = spec is not null && SteelCue.Speech.Whisper.WhisperModelManager.IsInstalled(spec);
        var speechText = speechReady
            ? $"Распознавание: модель {spec!.Name} установлена"
            : "Скачайте модель распознавания речи";

        var provider = Providers.Find(Settings.Llm.ProviderId);
        var model = provider is null ? null : Settings.Llm.Models.GetValueOrDefault(provider.Id) ?? provider.SuggestedModel;
        string aiText;
        bool aiReady;
        if (provider is null)
        {
            (aiReady, aiText) = (false, "Выберите ИИ-провайдера");
        }
        else if (provider.Traits.RequiresEndpoint && string.IsNullOrWhiteSpace(Settings.Llm.CustomEndpoint))
        {
            (aiReady, aiText) = (false, "Укажите адрес сервера ИИ");
        }
        else if (provider.Traits.RequiresApiKey && !HasKey(provider.Id))
        {
            (aiReady, aiText) = (false, $"Добавьте API-ключ ({provider.DisplayName})");
        }
        else if (string.IsNullOrWhiteSpace(model))
        {
            (aiReady, aiText) = (false, "Выберите модель ИИ");
        }
        else
        {
            (aiReady, aiText) = (true, $"ИИ: {model}");
        }

        return new SetupStatus(speechReady, speechText, aiReady, aiText);
    }

    public MeetingContext BuildMeetingContext() => new(
        Settings.Hints.MeetingTopic,
        Settings.Hints.ReferenceText,
        HintProfiles.Find(Settings.Hints.ProfileId).Instruction,
        Settings.Hints.CustomInstruction,
        AnswerStyles.Get(Settings.Hints.AnswerStyle).Instruction);

    /// <summary>Параметры сессии Realtime. Ключ берётся от провайдера OpenAI.</summary>
    public RealtimeOptions BuildRealtimeOptions()
    {
        var speech = Settings.Speech;
        var endpoint = OpenAiRealtimeClient.OfficialEndpoint;
        if (!string.IsNullOrWhiteSpace(speech.RealtimeEndpoint)
            && !Uri.TryCreate(speech.RealtimeEndpoint.Trim(), UriKind.Absolute, out endpoint))
        {
            throw new LlmException(LlmErrorKind.NotConfigured, "Укажите корректный адрес Realtime (wss://…).");
        }

        var language = speech.Language switch
        {
            RecognitionLanguage.Russian => "ru",
            RecognitionLanguage.English => "en",
            _ => null,
        };

        return new RealtimeOptions(
            endpoint!,
            Secrets.Get(SecretName("openai")),
            string.IsNullOrWhiteSpace(speech.RealtimeModel) ? "gpt-realtime-2.1" : speech.RealtimeModel.Trim(),
            PromptBuilder.BuildSystemPrompt(BuildMeetingContext()),
            string.IsNullOrWhiteSpace(speech.RealtimeTranscriptionModel) ? "gpt-4o-mini-transcribe" : speech.RealtimeTranscriptionModel.Trim(),
            language,
            Math.Clamp(speech.EndSilenceMs, 200, 3000));
    }

    public static string SecretName(string providerId) => $"api-key/{providerId}";

    public void ReplaceSettings(AppSettings settings)
    {
        Settings = settings;
        SettingsStore.Save(settings);
        Conversation.Configure(settings.Hints.ContextEntries, settings.Hints.ContextChars);
        Hints.Configure(BuildHintOptions());
        Hints.AutoEnabled = settings.Hints.AutoMode;
        Hints.ResetProviderBlocks();
    }

    public void SaveSettings() => SettingsStore.Save(Settings);

    public LlmConnection BuildConnection(ILlmProvider provider, string? endpointOverride = null, string? keyOverride = null)
    {
        var key = keyOverride ?? Secrets.Get(SecretName(provider.Id));
        Uri? endpoint = null;

        if (provider.Traits.RequiresEndpoint)
        {
            var text = endpointOverride ?? Settings.Llm.CustomEndpoint;
            if (string.IsNullOrWhiteSpace(text)
                || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out endpoint))
            {
                throw new LlmException(LlmErrorKind.NotConfigured, "Укажите корректный адрес OpenAI-совместимого сервера.");
            }
        }

        return new LlmConnection(key, endpoint);
    }

    public async ValueTask DisposeAsync()
    {
        await Hints.DisposeAsync().ConfigureAwait(false);
        await Session.DisposeAsync().ConfigureAwait(false);
        await Transcribers.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<ISpeechPipeline> CreatePipelineAsync(SessionConfig config, CancellationToken cancellationToken)
    {
        if (IsRealtimeMode)
        {
            var options = BuildRealtimeOptions();
            return await RealtimeSpeechPipeline.StartAsync(
                Realtime,
                ct => OpenAiRealtimeClient.ConnectAsync(options, ct),
                Conversation,
                cancellationToken).ConfigureAwait(false);
        }

        var transcriber = await Transcribers.GetAsync(cancellationToken).ConfigureAwait(false);
        return new SpeechPipeline(transcriber, Conversation, config.Segmenter, BuildWhisperPrompt);
    }

    private HintRuntime BuildHintRuntime()
    {
        var llm = Settings.Llm;
        if (IsRealtimeMode)
        {
            // Отвечает та же модель, что слушает разговор.
            return new HintRuntime(
                RealtimeAnswers,
                new LlmConnection(null),
                Settings.Speech.RealtimeModel,
                llm.MaxOutputTokens,
                TimeSpan.FromSeconds(Math.Clamp(llm.TimeoutSeconds, 5, 300)),
                BuildMeetingContext());
        }

        return BuildTextRuntime();
    }

    /// <summary>Текстовая модель из «Модели ИИ», независимо от режима распознавания. Её использует тренировка.</summary>
    public HintRuntime BuildTextRuntime()
    {
        var llm = Settings.Llm;
        var provider = Providers.Find(llm.ProviderId)
                       ?? throw new LlmException(LlmErrorKind.NotConfigured, "Выберите провайдера в настройках.");

        var model = llm.Models.GetValueOrDefault(provider.Id);
        if (string.IsNullOrWhiteSpace(model))
        {
            model = provider.SuggestedModel;
        }

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new LlmException(LlmErrorKind.NotConfigured, "Выберите модель в настройках.");
        }

        return new HintRuntime(
            provider,
            BuildConnection(provider),
            model,
            llm.MaxOutputTokens,
            TimeSpan.FromSeconds(Math.Clamp(llm.TimeoutSeconds, 5, 300)),
            BuildMeetingContext(),
            llm.ClaudeFastMode,
            llm.Reasoning);
    }

    /// <summary>Открывает соединение с провайдером заранее, не чаще раза в 30 секунд.</summary>
    private void WarmUpProvider()
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastWarmUp);
        if (now - last < 30_000 || Interlocked.CompareExchange(ref _lastWarmUp, now, last) != last)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var provider = Providers.Find(Settings.Llm.ProviderId);
                if (provider is null || IsRealtimeMode)
                {
                    return;
                }

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await provider.WarmUpAsync(BuildConnection(provider), cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is LlmException or System.ComponentModel.Win32Exception)
            {
                // Провайдер не настроен: ошибку покажет сам запрос подсказки.
            }
        });
    }

    private HintOptions BuildHintOptions() => new()
    {
        TurnMergeGap = TimeSpan.FromSeconds(Math.Clamp(Settings.Hints.TurnMergeSeconds, 0.5, 30)),
        AutoSettleDelay = TimeSpan.FromSeconds(Math.Clamp(Settings.Hints.AutoSettleSeconds, 0.2, 10)),
    };

    private SessionConfig BuildSessionConfig()
    {
        var audio = Settings.Audio;
        return new SessionConfig(
            new CaptureOptions(audio.OutputDeviceId, audio.MicrophoneEnabled, audio.MicrophoneDeviceId),
            new SegmenterOptions { EndSilenceMs = Math.Clamp(Settings.Speech.EndSilenceMs, 200, 3000) });
    }

    private string? BuildWhisperPrompt()
    {
        var topic = Settings.Hints.MeetingTopic?.Trim();
        if (string.IsNullOrEmpty(topic))
        {
            return null;
        }

        return topic.Length <= MaxPromptChars ? topic : topic[..MaxPromptChars];
    }
}

public sealed record SetupStatus(bool SpeechReady, string SpeechText, bool AiReady, string AiText)
{
    public bool IsComplete => SpeechReady && AiReady;
}
