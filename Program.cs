using System;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace FTPDX;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        // Shift_JIS 等のレガシー文字コード対応を有効化
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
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
