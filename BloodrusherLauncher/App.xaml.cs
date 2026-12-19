using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace BloodrusherLauncher;

public partial class App : Application
{
    private static readonly object LogLock = new();

    internal static string LogFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Bloodrusher", "launcher-startup.log");

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        WriteDiagnostic("App object created", details:
            $"Executable: {Environment.ProcessPath}{Environment.NewLine}" +
            $"Base directory: {AppContext.BaseDirectory}{Environment.NewLine}" +
            $"OS: {Environment.OSVersion}{Environment.NewLine}" +
            $"64-bit process: {Environment.Is64BitProcess}");
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        WriteDiagnostic("Application startup");
        base.OnStartup(e);
    }

    internal static void WriteDiagnostic(string stage, Exception? exception = null, string? details = null)
    {
        try
        {
            var directory = Path.GetDirectoryName(LogFilePath)!;
            Directory.CreateDirectory(directory);
            var entry = new StringBuilder()
                .AppendLine($"[{DateTimeOffset.Now:O}] {stage}");

            if (!string.IsNullOrWhiteSpace(details))
                entry.AppendLine(details);

            if (exception is not null)
                entry.AppendLine(exception.ToString());

            entry.AppendLine();
            lock (LogLock)
                File.AppendAllText(LogFilePath, entry.ToString(), Encoding.UTF8);
        }
        catch
        {
            // Diagnostics must never prevent the launcher from starting.
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteDiagnostic("Dispatcher unhandled exception", e.Exception);
        try
        {
            MessageBox.Show(
                $"Bloodrusher Launcher столкнулся с ошибкой.\n\n{e.Exception.Message}\n\nЖурнал: {LogFilePath}",
                "Ошибка запуска Bloodrusher",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch
        {
            // The original exception remains unhandled and will be recorded by AppDomain.
        }
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
            WriteDiagnostic("AppDomain unhandled exception", exception,
                $"Process is terminating: {e.IsTerminating}");
        else
            WriteDiagnostic("AppDomain unhandled non-Exception object",
                details: $"Process is terminating: {e.IsTerminating}; object type: {e.ExceptionObject?.GetType().FullName ?? "null"}");
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteDiagnostic("Unobserved task exception", e.Exception);
        e.SetObserved();
    }
}