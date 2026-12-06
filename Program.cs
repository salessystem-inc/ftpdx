using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace FTPDX;

public static class LogSanitizer
{
    private static readonly Regex SecretMaskRegex = new(
        @"(?i)(\bPASS\s+|\bpassword\s*[:=]\s*|\bpwd\s*[:=]\s*|\bPassWord\s*=\s*|://[^:\s/]+:)([^\r\n\s;&@]+)",
        RegexOptions.Compiled);

    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return SecretMaskRegex.Replace(text, "$1***");
    }
}

internal static class Program
{
    private const long MaxErrorLogBytes = 1024 * 1024; // 1MB

    private static string SanitizeLogText(string text) => LogSanitizer.Sanitize(text);

    private static void LogExceptionToFile(string kind, Exception ex)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "FTPDX");
            Directory.CreateDirectory(dir);
            string logPath = Path.Combine(dir, "error.log");

            if (File.Exists(logPath) && new FileInfo(logPath).Length > MaxErrorLogBytes)
            {
                string oldPath = logPath + ".old";
                File.Move(logPath, oldPath, overwrite: true);
            }

            string sanitized = SanitizeLogText(ex.ToString());
            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{kind}]{Environment.NewLine}{sanitized}{Environment.NewLine}{Environment.NewLine}";
            File.AppendAllText(logPath, entry, Encoding.UTF8);
        }
        catch { }
    }

    [STAThread]
    static void Main()
    {
        // Shift_JIS 等のレガシー文字コード対応を有効化
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            LogExceptionToFile("ThreadException", e.Exception);
            MessageBox.Show(
                LocalizationManager.T("app.err_unhandled", SanitizeLogText(e.Exception.Message)),
                LocalizationManager.T("app.err_title"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                LogExceptionToFile("UnhandledException", ex);
                MessageBox.Show(
                    LocalizationManager.T("app.err_fatal", SanitizeLogText(ex.Message)),
                    LocalizationManager.T("app.err_title"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        };

        TaskScheduler.UnobservedTaskException += (_, e) => e.SetObserved();

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}
