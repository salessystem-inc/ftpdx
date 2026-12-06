using System;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace FTPDX.Setup;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        bool uninstallMode = args.Any(a =>
            a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("-u", StringComparison.OrdinalIgnoreCase));

        bool quietMode = args.Any(a =>
            a.Equals("--quiet", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("/quiet", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("/S", StringComparison.OrdinalIgnoreCase));

        bool isJapanese = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName
            .Equals("ja", StringComparison.OrdinalIgnoreCase);

        if (uninstallMode && quietMode)
        {
            try
            {
                string targetDir = InstallerEngine.ResolveExistingInstallDir();
                var outcome = InstallerEngine.Uninstall(targetDir, removeUserData: false, isJapanese, _ => { });
                if (outcome.NeedsDeferredSelfCleanup)
                {
                    InstallerEngine.ScheduleSelfCleanupAfterExit(outcome.UninstallerExePath, outcome.InstallDirectory);
                }
            }
            catch
            {
                Environment.ExitCode = 1;
            }
            return;
        }

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            MessageBox.Show(
                isJapanese
                    ? $"セットアップ中に予期せぬエラーが発生しました:\n{e.Exception.Message}"
                    : $"An unexpected error occurred during setup:\n{e.Exception.Message}",
                "FTPDX Setup",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        };

        ApplicationConfiguration.Initialize();
        try
        {
            Application.Run(new SetupForm(uninstallMode, isJapanese));
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                isJapanese
                    ? $"セットアップの起動中にエラーが発生しました:\n{ex.Message}"
                    : $"Failed to start setup:\n{ex.Message}",
                "FTPDX Setup",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            Environment.ExitCode = 1;
        }
    }
}
