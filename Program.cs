using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace FTPDX;

internal static class Program
{
    private static void LogExceptionToFile(string kind, Exception ex)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "FTPDX");
            Directory.CreateDirectory(dir);
            string logPath = Path.Combine(dir, "error.log");
            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{kind}]{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}";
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
                LocalizationManager.T("app.err_unhandled", e.Exception.Message),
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
                    LocalizationManager.T("app.err_fatal", ex.Message),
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
