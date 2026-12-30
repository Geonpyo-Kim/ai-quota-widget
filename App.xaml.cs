using System;
using System.Threading;
using System.Windows;

namespace AIUsageWidget;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, exArgs) =>
        {
            try
            {
                var logPath = System.IO.Path.Combine(Services.ConfigStore.ConfigDir, "error.log");
                System.IO.Directory.CreateDirectory(Services.ConfigStore.ConfigDir);
                System.IO.File.AppendAllText(logPath, $"[{DateTime.Now:O}] {exArgs.Exception}\n\n");
            }
            catch { }
        };

        if (e.Args.Length >= 2 && e.Args[0] == "--render-preview")
        {
            var previewWindow = new MainWindow(previewOutputPath: e.Args[1]);
            MainWindow = previewWindow;
            previewWindow.Show();
            return;
        }

        _singleInstanceMutex = new Mutex(true, "Local\\AIUsageWidget_SingleInstance_Mutex", out var isNew);
        if (!isNew)
        {
            Shutdown();
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
        }
        catch
        {
            // Ignore mutex cleanup error
        }
        base.OnExit(e);
    }
}
