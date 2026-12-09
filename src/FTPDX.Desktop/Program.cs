using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Avalonia;

namespace FTPDX.Desktop;

internal static class Program
{
    private const long MaxErrorLogBytes = 1024 * 1024; // 1MB

    internal static void LogExceptionToFile(string kind, Exception ex)
    {
        try
        {
            string dir = PlatformServices.AppDataPaths.GetAppDataDirectory();
            PlatformServices.AppDataPaths.EnsureSecureDirectory(dir);
            string logPath = Path.Combine(dir, "error.log");

            if (File.Exists(logPath) && new FileInfo(logPath).Length > MaxErrorLogBytes)
            {
                string oldPath = logPath + ".old";
                File.Move(logPath, oldPath, overwrite: true);
            }

            string sanitized = LogSanitizer.Sanitize(ex.ToString());
            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{kind}]{Environment.NewLine}{sanitized}{Environment.NewLine}{Environment.NewLine}";
            File.AppendAllText(logPath, entry, Encoding.UTF8);
        }
        catch
        {
        }
    }

    [STAThread]
    public static void Main(string[] args)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                LogExceptionToFile("UnhandledException", ex);
            }
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogExceptionToFile("UnobservedTaskException", e.Exception);
            e.SetObserved();
        };

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
