using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using SteelCue.App.Interop;
using SteelCue.App.Services;
using SteelCue.App.ViewModels;
using SteelCue.App.Views;
using SteelCue.Core.Diagnostics;
using SteelCue.Core.Settings;

namespace SteelCue.App;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private AppServices? _services;
    private CaptureExclusionManager? _exclusion;
    private ResourceDictionary? _palette;
    private bool _shuttingDown;

    public void ApplyTheme(AppTheme theme)
    {
        // Fluent-тема добавляет собственные словари, поэтому свою палитру держим по ссылке.
        ThemeMode = theme == AppTheme.Dark ? ThemeMode.Dark : ThemeMode.Light;

        var name = theme == AppTheme.Dark ? "Dark" : "Light";
        var palette = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/SteelCue;component/Themes/{name}.xaml", UriKind.Absolute),
        };

        var dictionaries = Resources.MergedDictionaries;
        if (_palette is not null)
        {
            dictionaries.Remove(_palette);
        }

        dictionaries.Add(palette);
        _palette = palette;
    }

    public async Task ExitAsync()
    {
        if (_shuttingDown)
        {
            return;
        }

        _shuttingDown = true;
        Diag.Info("App", "Завершение работы.");

        if (_services is { } services)
        {
            try
            {
                await services.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
            }
            catch (Exception ex)
            {
                Diag.Error("App", "Ошибка при завершении.", ex);
            }
        }

        Shutdown();
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Diag.Initialize(AppPaths.LogsDirectory);

        // Имя зависит от папки данных: разные профили не мешают друг другу.
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AppPaths.DataDirectory.ToUpperInvariant())))[..16];
        _singleInstance = new Mutex(true, $"Local\\SteelCue-{hash}", out var isFirst);
        if (!isFirst)
        {
            MessageBox.Show("SteelCue уже запущен.", "SteelCue", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnDispatcherException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Diag.Error("App", "Необработанное исключение.", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Diag.Error("App", "Необработанное исключение задачи.", args.Exception);
            args.SetObserved();
        };

        Diag.Info("App", $"Запуск {typeof(App).Assembly.GetName().Version}, Windows {Environment.OSVersion.Version}.");

        _services = new AppServices();
        ApplyTheme(_services.Settings.Overlay.Theme);

        var viewModel = new MainViewModel(_services, Dispatcher);
        // Хук ставится до создания окон, чтобы исключение действовало с первого кадра.
        _exclusion = new CaptureExclusionManager();
        var overlay = new OverlayWindow(_services, viewModel, _exclusion);
        MainWindow = overlay;
        overlay.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _exclusion?.Dispose();
        if (_singleInstance is not null)
        {
            try
            {
                _singleInstance.ReleaseMutex();
            }
            catch (ApplicationException)
            {
            }

            _singleInstance.Dispose();
        }

        base.OnExit(e);
    }

    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Diag.Error("App", "Ошибка интерфейса.", e.Exception);
        e.Handled = true;
    }
}
