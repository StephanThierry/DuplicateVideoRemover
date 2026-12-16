using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using deepduplicates;
using DuplicateVideoRemover.Desktop.ViewModels;
using DuplicateVideoRemover.Desktop.Views;

namespace DuplicateVideoRemover.Desktop;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var splash = new SplashWindow();
            desktop.MainWindow = splash;
            // Closing the app stops a running scan and frees scan.lock, so other programs can scan right away
            desktop.Exit += (_, _) =>
            {
                if (Program.Controller is not { } controller) return;
                controller.Scanner.Cancel();
                // Stops FFmpeg and deletes its partial file; the rest of the queue is kept for the next start
                controller.Encoder.Shutdown();
                ScanLock.ReleaseAll();
            };

            splash.Show();
            _ = InitializeAndShowMainWindowAsync(desktop, splash);
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static async Task InitializeAndShowMainWindowAsync(
        IClassicDesktopStyleApplicationLifetime desktop,
        SplashWindow splash)
    {
        var dataFolder = Program.DataFolder(Program.Args);
        var timingFile = Path.Combine(dataFolder, "output", "startup-time.txt");
        var lastStartupMs = ReadLastStartupMs(timingFile);

        var sw = Stopwatch.StartNew();
        DispatcherTimer? timer = null;

        if (lastStartupMs is > 100)
        {
            splash.SetProgress(0);
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            timer.Tick += (_, _) =>
            {
                var pct = Math.Min(95.0, sw.Elapsed.TotalMilliseconds / lastStartupMs.Value * 100.0);
                splash.SetProgress(pct);
            };
            timer.Start();
        }
        else
        {
            splash.SetIndeterminate(true);
        }

        try
        {
            var (controller, vm) = await Task.Run(() =>
            {
                var c = AppController.Open(dataFolder, DataLocation.ResolveDatabaseFolder(Program.Args));
                c.Scanner.ProgramName = "the desktop app";
                var model = new MainViewModel(c);
                return (c, model);
            });
            Program.Controller = controller;

            timer?.Stop();
            if (!splash.IsVisible)
                return;

            splash.SetStatus("Opening workspace...");
            splash.SetProgress(95);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);

            var mainWindow = new MainWindow { DataContext = vm };

            sw.Stop();
            splash.SetProgress(100);
            SaveStartupMs(timingFile, sw.Elapsed.TotalMilliseconds);

            desktop.MainWindow = mainWindow;
            mainWindow.Show();
            splash.Close();
        }
        catch (Exception ex)
        {
            timer?.Stop();
            Console.Error.WriteLine(ex);
            splash.SetIndeterminate(false);
            splash.SetStatus($"Startup failed: {ex.Message}");
        }
    }

    private static double? ReadLastStartupMs(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path).Trim();
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) && ms > 0
                ? ms
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static void SaveStartupMs(string path, double ms)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, Math.Round(ms).ToString(CultureInfo.InvariantCulture));
        }
        catch
        {
            // Ignore timing persistence failures
        }
    }
}
