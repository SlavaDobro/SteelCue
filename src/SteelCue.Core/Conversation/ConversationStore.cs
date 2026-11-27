namespace SteelCue.Core.Conversation;

public enum Speaker
{
    Remote,
    Me,
}

public sealed record TranscriptEntry(
    long Id,
    Speaker Speaker,
    string Text,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    string? Language);

/// <summary>Вопрос может состоять из нескольких подряд идущих реплик одного говорящего.</summary>
public sealed record ConversationTurn(IReadOnlyList<TranscriptEntry> Entries)
{
    public Speaker Speaker => Entries[^1].Speaker;

    public long LastEntryId => Entries[^1].Id;

    public string Key => string.Join(',', Entries.Select(e => e.Id));

    public string Text => string.Join(' ', Entries.Select(e => e.Text));
}

public enum AddResult
{
    Added,
    DuplicateIgnored,
    EchoIgnored,
}

/// <summary>Ограниченный по числу реплик и символов контекст разговора. Хранится только в памяти.</summary>
public sealed class ConversationStore
{
    private const double DuplicateSimilarity = 0.9;
    private const double EchoSimilarity = 0.75;
    private const int MinWordsForDuplicateCheck = 4;
    private const int BackchannelMaxWords = 2;
    private static readonly TimeSpan DuplicateWindow = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan EchoWindow = TimeSpan.FromSeconds(10);

    private readonly object _gate = new();
    private readonly LinkedList<TranscriptEntry> _entries = new();
    private long _nextId = 1;
    private int _totalChars;
    private int _maxEntries;
    private int _maxChars;

    public ConversationStore(int maxEntries = 40, int maxChars = 12_000)
    {
        _maxEntries = Math.Max(1, maxEntries);
        _maxChars = Math.Max(200, maxChars);
    }

    public event Action? Cleared;

    public void Configure(int maxEntries, int maxChars)
    {
        lock (_gate)
        {
            _maxEntries = Math.Max(1, maxEntries);
            _maxChars = Math.Max(200, maxChars);
            Trim();
        }
    }

    public AddResult TryAdd(
        Speaker speaker,
        string text,
        DateTimeOffset startedAt,
        DateTimeOffset endedAt,
        string? language,
        out TranscriptEntry? entry)
    {
        entry = null;
        lock (_gate)
        {
            var duplicate = FindConflict(speaker, text, startedAt);
            if (duplicate is not AddResult.Added)
            {
                return duplicate;
            }

            entry = new TranscriptEntry(_nextId++, speaker, text, startedAt, endedAt, language);
            _entries.AddLast(entry);
            _totalChars += text.Length;
            Trim();
            return AddResult.Added;
        }
    }

    public IReadOnlyList<TranscriptEntry> Snapshot()
    {
        lock (_gate)
        {
            return [.. _entries];
        }
    }

    /// <summary>
    /// Собирает последний ход собеседника: подряд идущие реплики с паузой не больше
    /// <paramref name="mergeGap"/>. Короткие «угу» пользователя ход не прерывают.
    /// </summary>
    public ConversationTurn? GetLastTurn(TimeSpan mergeGap, Speaker preferred = Speaker.Remote)
    {
        lock (_gate)
        {
            if (_entries.Count == 0)
            {
                return null;
            }

            var node = _entries.Last;
            while (node is not null && node.Value.Speaker != preferred)
            {
                node = node.Previous;
            }

            node ??= _entries.Last!;
            var speaker = node.Value.Speaker;
            var collected = new List<TranscriptEntry> { node.Value };
            var earliest = node.Value;

            for (var previous = node.Previous; previous is not null; previous = previous.Previous)
            {
                var candidate = previous.Value;
                if (candidate.Speaker != speaker)
                {
                    if (TranscriptFilter.WordCount(candidate.Text) <= BackchannelMaxWords)
                    {
                        continue;
                    }

                    break;
                }

                if (earliest.StartedAt - candidate.EndedAt > mergeGap)
                {
                    break;
                }

                collected.Add(candidate);
                earliest = candidate;
            }

            collected.Reverse();
            return new ConversationTurn(collected);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _totalChars = 0;
        }

        Cleared?.Invoke();
    }

    private AddResult FindConflict(Speaker speaker, string text, DateTimeOffset startedAt)
    {
        var words = TranscriptFilter.WordCount(text);

        for (var node = _entries.Last; node is not null; node = node.Previous)
        {
            var existing = node.Value;
            var age = startedAt - existing.EndedAt;
            if (age > EchoWindow)
            {
                break;
            }

            if (existing.Speaker == speaker)
            {
                if (words >= MinWordsForDuplicateCheck
                    && age <= DuplicateWindow
                    && TranscriptFilter.Similarity(existing.Text, text) >= DuplicateSimilarity)
                {
                    return AddResult.DuplicateIgnored;
                }
            }
            else if (speaker == Speaker.Me
                     && words >= MinWordsForDuplicateCheck
                     && TranscriptFilter.Similarity(existing.Text, text) >= EchoSimilarity)
            {
                // Микрофон услышал собеседника из колонок.
                return AddResult.EchoIgnored;
            }
        }

        return AddResult.Added;
    }

    private void Trim()
    {
        while (_entries.Count > 1 && (_entries.Count > _maxEntries || _totalChars > _maxChars))
        {
            _totalChars -= _entries.First!.Value.Text.Length;
            _entries.RemoveFirst();
        }
    }
}
