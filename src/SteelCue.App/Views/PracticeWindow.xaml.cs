using System.Windows;
using System.Windows.Input;
using SteelCue.App.ViewModels;

namespace SteelCue.App.Views;

/// <summary>
/// Окно тренировки. Обычное окно с фокусом ввода: в отличие от оверлея, оно не скрывается
/// из демонстрации экрана — это инструмент подготовки, а не подсказка во время разговора.
/// </summary>
public partial class PracticeWindow : Window
{
    private readonly PracticeViewModel _viewModel;

    public PracticeWindow(PracticeViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.ConfirmSolution = () => MessageBox.Show(
            this,
            "Вы ещё не проверяли своё решение. Лучше сначала попробовать самому или взять подсказку.\n\nПоказать эталонное решение?",
            "Тренировка",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question) == MessageBoxResult.Yes;
        Closed += (_, _) => viewModel.Shutdown();
    }

    /// <summary>Tab вставляет четыре пробела, Shift+Tab убирает отступ строки.</summary>
    private void OnEditorKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Tab || !_viewModel.IsCodeTopic)
        {
            return;
        }

        e.Handled = true;
        var box = Editor;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            var lineStart = box.Text.LastIndexOf('\n', Math.Max(0, box.CaretIndex - 1)) + 1;
            if (box.CaretIndex == 0)
            {
                lineStart = 0;
            }

            var spaces = 0;
            while (spaces < 4 && lineStart + spaces < box.Text.Length && box.Text[lineStart + spaces] == ' ')
            {
                spaces++;
            }

            if (spaces > 0)
            {
                var caret = box.CaretIndex;
                box.Text = box.Text.Remove(lineStart, spaces);
                box.CaretIndex = Math.Max(lineStart, caret - spaces);
            }

            return;
        }

        var start = box.SelectionStart;
        box.SelectedText = "    ";
        box.CaretIndex = start + 4;
        box.SelectionLength = 0;
    }
}
