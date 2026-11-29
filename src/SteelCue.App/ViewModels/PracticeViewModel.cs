using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SteelCue.App.Services;
using SteelCue.Core.Diagnostics;
using SteelCue.Core.Llm;
using SteelCue.Core.Practice;

namespace SteelCue.App.ViewModels;

/// <summary>Окно тренировки: задача от модели, решение пользователя, проверка и подсказки.</summary>
public sealed partial class PracticeViewModel : ObservableObject
{
    private readonly PracticeSession _session;
    private readonly Dispatcher _dispatcher;
    private CancellationTokenSource? _run;
    private PracticeTopic? _taskTopic;
    private PracticeLevel? _taskLevel;
    private bool _checkedOnce;

    public PracticeViewModel(AppServices services, Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _session = new PracticeSession(services.BuildTextRuntime);
        _selectedTopic = Topics[0];
        _selectedLevel = Levels[0];
    }

    /// <summary>Спросить пользователя, точно ли показать решение. Возвращает true, если да.</summary>
    public Func<bool>? ConfirmSolution { get; set; }

    public IReadOnlyList<PracticeTopic> Topics => PracticeCatalog.Topics;

    public IReadOnlyList<PracticeLevel> Levels => PracticeCatalog.Levels;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EditorTitle), nameof(EditorPlaceholder), nameof(IsCodeTopic))]
    private PracticeTopic _selectedTopic;

    [ObservableProperty]
    private PracticeLevel _selectedLevel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTask), nameof(ShowTaskPlaceholder))]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(HintCommand), nameof(ShowSolutionCommand))]
    private string _taskText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFeedbackPlaceholder))]
    private string _feedbackText = string.Empty;

    [ObservableProperty]
    private string _feedbackTitle = "РАЗБОР";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WordCount))]
    private string _solution = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(NewTaskCommand), nameof(CheckCommand), nameof(HintCommand), nameof(ShowSolutionCommand), nameof(CancelCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusText = "Выберите тему и нажмите «Новая задача».";

    [ObservableProperty]
    private string _errorText = string.Empty;

    [ObservableProperty]
    private string _scoreText = "Решено: 0";

    public bool IsIdle => !IsBusy;

    public bool HasTask => TaskText.Length > 0;

    public bool ShowTaskPlaceholder => TaskText.Length == 0;

    public bool ShowFeedbackPlaceholder => FeedbackText.Length == 0;

    public bool IsCodeTopic => SelectedTopic.Kind == PracticeKind.Code;

    public string EditorTitle => SelectedTopic.Kind switch
    {
        PracticeKind.Code => "ВАШЕ РЕШЕНИЕ",
        PracticeKind.Text => "ВАШ ТЕКСТ",
        _ => "ВАШ ОТВЕТ",
    };

    public string EditorPlaceholder => SelectedTopic.Kind switch
    {
        PracticeKind.Code => "Напишите код здесь. Tab — отступ в 4 пробела.",
        PracticeKind.Text => "Напишите текст здесь, как в Word.",
        _ => "Ответьте своими словами, как сказали бы вслух.",
    };

    public string WordCount
    {
        get
        {
            var words = Solution.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            return IsCodeTopic ? $"Строк: {(Solution.Length == 0 ? 0 : Solution.Split('\n').Length)}" : $"Слов: {words}";
        }
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task NewTaskAsync()
    {
        var topic = SelectedTopic;
        var level = SelectedLevel;
        TaskText = string.Empty;
        FeedbackText = string.Empty;
        FeedbackTitle = "РАЗБОР";
        _checkedOnce = false;

        var result = await RunAsync(PracticeAction.NewTask, topic, level, null, "Модель составляет задачу…", text => TaskText = text);
        if (result is not null)
        {
            _taskTopic = topic;
            _taskLevel = level;
            Solution = string.Empty;
            StatusText = topic.Kind == PracticeKind.Code
                ? "Решите задачу сами и нажмите «Проверить»."
                : "Напишите ответ сами и нажмите «Проверить».";
        }
        else if (_session.CurrentTask is { } previous)
        {
            TaskText = previous;
        }
    }

    private bool CanAct() => IsIdle && HasTask;

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task CheckAsync()
    {
        if (string.IsNullOrWhiteSpace(Solution))
        {
            ErrorText = SelectedTopic.Kind == PracticeKind.Code ? "Сначала напишите решение." : "Сначала напишите ответ.";
            return;
        }

        var result = await RunFeedbackAsync(PracticeAction.Check, "ПРОВЕРКА", "Модель проверяет решение…");
        if (result is not null)
        {
            _checkedOnce = true;
            ScoreText = $"Решено: {_session.SolvedCount}";
            StatusText = PracticeSession.IsCorrectVerdict(result)
                ? "Отлично! Ответьте на вопрос интервьюера или возьмите новую задачу."
                : "Исправьте решение и проверьте ещё раз. Можно попросить подсказку.";
        }
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task HintAsync()
    {
        var result = await RunFeedbackAsync(PracticeAction.Hint, "ПОДСКАЗКА", "Модель готовит подсказку…");
        if (result is not null)
        {
            StatusText = "Попробуйте сделать следующий шаг сами.";
        }
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task ShowSolutionAsync()
    {
        if (!_checkedOnce && ConfirmSolution is { } confirm && !confirm())
        {
            return;
        }

        var result = await RunFeedbackAsync(PracticeAction.Solution, "ЭТАЛОННОЕ РЕШЕНИЕ", "Модель пишет разбор решения…");
        if (result is not null)
        {
            StatusText = "Разберите решение и попробуйте новую задачу без подсказок.";
        }
    }

    private bool CanCancel() => IsBusy;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel() => _run?.Cancel();

    [RelayCommand]
    private void DismissError() => ErrorText = string.Empty;

    public void Shutdown() => _run?.Cancel();

    private Task<string?> RunFeedbackAsync(PracticeAction action, string title, string status)
    {
        FeedbackTitle = title;
        FeedbackText = string.Empty;
        return RunAsync(action, _taskTopic ?? SelectedTopic, _taskLevel ?? SelectedLevel, Solution, status, text => FeedbackText = text);
    }

    private async Task<string?> RunAsync(
        PracticeAction action,
        PracticeTopic topic,
        PracticeLevel level,
        string? solution,
        string status,
        Action<string> show)
    {
        ErrorText = string.Empty;
        StatusText = status;
        IsBusy = true;
        using var run = new CancellationTokenSource();
        _run = run;
        var buffer = new System.Text.StringBuilder();

        try
        {
            var result = await _session.RunAsync(
                action,
                topic,
                level,
                solution,
                delta => _dispatcher.InvokeAsync(() =>
                {
                    if (!run.IsCancellationRequested)
                    {
                        buffer.Append(delta);
                        show(buffer.ToString());
                    }
                }),
                run.Token);

            show(result);
            return result;
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            StatusText = "Отменено.";
        }
        catch (LlmException ex)
        {
            ErrorText = ex.Message;
            StatusText = "Не получилось. Проверьте настройки ИИ или попробуйте ещё раз.";
        }
        catch (InvalidOperationException ex)
        {
            ErrorText = ex.Message;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            ErrorText = "Не удалось прочитать API-ключ из диспетчера учётных данных.";
        }
        catch (Exception ex)
        {
            Diag.Error("Practice", "Непредвиденная ошибка тренировки.", ex);
            ErrorText = "Непредвиденная ошибка. Подробности в журнале.";
        }
        finally
        {
            _run = null;
            IsBusy = false;
        }

        return null;
    }
}
