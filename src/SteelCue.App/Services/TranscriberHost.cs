using System.IO;
using SteelCue.Core.Settings;
using SteelCue.Core.Speech;
using SteelCue.Speech.Whisper;

namespace SteelCue.App.Services;

/// <summary>Держит загруженную модель между сессиями и перезагружает её при смене настроек.</summary>
public sealed class TranscriberHost : IAsyncDisposable
{
    private readonly Func<SpeechSettings> _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ITranscriber? _current;
    private string? _currentKey;

    public TranscriberHost(Func<SpeechSettings> settings)
    {
        _settings = settings;
    }

    public string? BackendName => _current?.BackendName;

    public async Task<ITranscriber> GetAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = _settings();
            var spec = WhisperModelManager.Find(settings.ModelName)
                       ?? throw new FileNotFoundException("Модель Whisper не выбрана.");

            var path = WhisperModelManager.GetPath(spec);
            var key = $"{path}|{settings.Language}|{settings.Compute}";
            if (_current is not null && _currentKey == key)
            {
                return _current;
            }

            if (_current is not null)
            {
                await _current.DisposeAsync().ConfigureAwait(false);
                _current = null;
                _currentKey = null;
            }

            _current = await WhisperTranscriber
                .LoadAsync(new WhisperEngineOptions(path, settings.Language, settings.Compute), cancellationToken)
                .ConfigureAwait(false);
            _currentKey = key;
            return _current;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_current is not null)
            {
                await _current.DisposeAsync().ConfigureAwait(false);
                _current = null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
