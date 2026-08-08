using System.Text;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;

namespace StructSpecAssistant.App;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private bool _ownsSingleInstanceMutex;
    internal static HttpClient SharedHttpClient { get; } = new()
    {
        Timeout = TimeSpan.FromSeconds(90)
    };

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
            WriteCrashLog(eventArgs.ExceptionObject as Exception ?? new Exception(eventArgs.ExceptionObject?.ToString()));
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        _singleInstance = new Mutex(true, "Local\\StructSpecAssistant.Desktop", out var createdNew);
        _ownsSingleInstanceMutex = createdNew;
        if (!createdNew)
        {
            MessageBox.Show("结构规范助手已经在运行。请使用已打开的窗口。", "结构规范助手", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsSingleInstanceMutex)
            _singleInstance?.ReleaseMutex();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteCrashLog(e.Exception);
        MessageBox.Show(
            "刚才的操作未完成，但程序会继续运行。错误已记录到本机日志；请重试或重新打开该规范。",
            "结构规范助手",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
        e.Handled = true;
    }

    private static void WriteCrashLog(Exception exception)
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "StructSpecAssistant",
                "logs");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "app-error.log");
            File.AppendAllText(path,
                $"[{DateTimeOffset.Now:O}]{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}",
                Encoding.UTF8);
        }
        catch
        {
            // Crash reporting must never trigger a second failure.
        }
    }
}
