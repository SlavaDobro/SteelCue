using System.Runtime.InteropServices;
using System.Windows;

namespace SteelCue.App.Views;

/// <summary>
/// Окно для своего вопроса. Ему нужен ввод с клавиатуры, поэтому оно, в отличие от оверлея,
/// активируется. После закрытия фокус возвращается в окно, где пользователь был до этого.
/// </summary>
public partial class QuestionWindow : Window
{
    private readonly nint _previousForeground;

    public QuestionWindow(Window owner)
    {
        InitializeComponent();
        _previousForeground = GetForegroundWindow();
        Owner = owner;
        Loaded += (_, _) =>
        {
            Activate();
            QuestionBox.Focus();
        };
        Closed += (_, _) =>
        {
            if (_previousForeground != 0 && IsWindow(_previousForeground))
            {
                SetForegroundWindow(_previousForeground);
            }
        };
    }

    public string Question => QuestionBox.Text.Trim();

    public bool WantsScreenshot => AttachScreen.IsChecked == true;

    private void OnSend(object sender, RoutedEventArgs e)
    {
        if (Question.Length == 0 && !WantsScreenshot)
        {
            QuestionBox.Focus();
            return;
        }

        DialogResult = true;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hwnd);
}
