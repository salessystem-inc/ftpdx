using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace FTPDX.Setup;

public class SetupForm : Form
{
    private readonly bool _uninstallMode;
    private bool _isJapanese;
    private bool _isBusy;
    private readonly bool _hasPayload;
    private Font? _titleFont;
    private Font? _boldFont;
    private Font? _monoFont;

    private readonly Color _bgPanel = Color.White;
    private readonly Color _bgBanner = Color.FromArgb(232, 240, 252);
    private readonly Color _bgSub = Color.FromArgb(246, 248, 252);
    private readonly Color _textPrimary = Color.FromArgb(22, 30, 46);
    private readonly Color _textSecondary = Color.FromArgb(88, 102, 124);
    private readonly Color _accentPrimary = Color.FromArgb(37, 99, 235);
    private readonly Color _accentDanger = Color.FromArgb(220, 38, 38);
    private readonly Color _borderColor = Color.FromArgb(203, 213, 225);

    private readonly Label _lblTitle = new() { AutoSize = true };
    private readonly Label _lblSubtitle = new() { AutoSize = true };
    private readonly Button _btnLang = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };

    // Install controls
    private readonly Label _lblDirCaption = new() { AutoSize = true };
    private readonly TextBox _txtInstallDir = new() { Anchor = AnchorStyles.Left | AnchorStyles.Right };
    private readonly Button _btnBrowse = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
    private readonly Label _lblOptionsCaption = new() { AutoSize = true };
    private readonly CheckBox _chkDesktop = new() { AutoSize = true, Checked = true };
    private readonly CheckBox _chkStartMenu = new() { AutoSize = true, Checked = true };
    private readonly CheckBox _chkStartup = new() { AutoSize = true, Checked = false };
    private readonly CheckBox _chkLaunchAfter = new() { AutoSize = true, Checked = true };
    private readonly Label _lblPortableNote = new() { AutoSize = true };

    // Uninstall controls
    private readonly Label _lblUninstallDesc = new() { AutoSize = true };
    private readonly Label _lblUninstallDir = new() { AutoSize = true };
    private readonly CheckBox _chkRemoveUserData = new() { AutoSize = true, Checked = false };

    // Common progress & footer
    private readonly ProgressBar _progress = new() { Dock = DockStyle.Top, Height = 14, Minimum = 0, Maximum = 100 };
    private readonly Label _lblStatus = new() { AutoSize = true };
    private readonly Button _btnAction = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
    private readonly Button _btnClose = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };

    public SetupForm(bool uninstallMode, bool isJapanese)
    {
        _uninstallMode = uninstallMode;
        _isJapanese = isJapanese;

        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Meiryo UI", 9.5f);
        BackColor = _bgPanel;
        ForeColor = _textPrimary;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(560, 0);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        _hasPayload = InstallerEngine.HasEmbeddedPayload();
        _titleFont = new Font(Font.FontFamily, 13f, FontStyle.Bold);
        _boldFont = new Font(Font, FontStyle.Bold);
        _monoFont = new Font("Consolas", 9.5f);

        _lblTitle.Font = _titleFont;
        _lblTitle.ForeColor = _textPrimary;
        _lblSubtitle.ForeColor = _textSecondary;
        _lblDirCaption.Font = _boldFont;
        _lblOptionsCaption.Font = _boldFont;
        _lblUninstallDir.Font = _monoFont;
        _lblUninstallDir.ForeColor = _textSecondary;
        _lblPortableNote.ForeColor = _textSecondary;
        _lblStatus.ForeColor = _textSecondary;

        _txtInstallDir.Text = InstallerEngine.ResolveExistingInstallDir();
        if (string.IsNullOrWhiteSpace(_txtInstallDir.Text))
            _txtInstallDir.Text = InstallerEngine.DefaultInstallDir;

        if (!_uninstallMode)
        {
            _chkStartup.Checked = InstallerEngine.IsStartupRegistered();
        }

        BuildUi();
        BindEvents();
        ApplyLocalization();
    }

    private void StyleFlatButton(Button btn, Color? accent = null)
    {
        btn.FlatStyle = FlatStyle.Flat;
        btn.FlatAppearance.BorderSize = 1;
        btn.UseVisualStyleBackColor = false;
        btn.Cursor = Cursors.Hand;
        btn.Padding = new Padding(12, 4, 12, 4);
        btn.Margin = new Padding(4, 2, 4, 2);

        if (!btn.Enabled)
        {
            btn.Cursor = Cursors.Default;
            btn.BackColor = Color.FromArgb(224, 230, 238);
            btn.ForeColor = Color.FromArgb(142, 152, 168);
            btn.FlatAppearance.BorderColor = Color.FromArgb(204, 212, 224);
            btn.FlatAppearance.MouseOverBackColor = btn.BackColor;
            if (accent.HasValue && _boldFont != null) btn.Font = _boldFont;
            return;
        }

        if (accent.HasValue)
        {
            btn.BackColor = accent.Value;
            btn.ForeColor = Color.White;
            btn.FlatAppearance.BorderColor = accent.Value;
            btn.FlatAppearance.MouseOverBackColor = ControlPaint.Light(accent.Value, 0.14f);
            if (_boldFont != null) btn.Font = _boldFont;
        }
        else
        {
            btn.BackColor = _bgSub;
            btn.ForeColor = _textPrimary;
            btn.FlatAppearance.BorderColor = _borderColor;
            btn.FlatAppearance.MouseOverBackColor = Color.FromArgb(226, 234, 245);
        }
    }

    private void BuildUi()
    {
        SuspendLayout();

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 4,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 4; i++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // 1. Header Banner
        var banner = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = _bgBanner,
            ColumnCount = 2,
            RowCount = 2,
            Padding = new Padding(16, 14, 16, 12),
            Margin = Padding.Empty
        };
        banner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        banner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        banner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        banner.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        StyleFlatButton(_btnLang);
        _btnLang.Padding = new Padding(8, 2, 8, 2);
        _btnLang.Anchor = AnchorStyles.Top | AnchorStyles.Right;

        _lblSubtitle.MaximumSize = new Size(440, 0);
        _lblSubtitle.Margin = new Padding(0, 4, 0, 0);

        banner.Controls.Add(_lblTitle, 0, 0);
        banner.Controls.Add(_btnLang, 1, 0);
        banner.Controls.Add(_lblSubtitle, 0, 1);
        banner.SetColumnSpan(_lblSubtitle, 2);

        // 2. Body Panel
        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Padding = new Padding(18, 14, 18, 10),
            Margin = Padding.Empty
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        if (!_uninstallMode)
        {
            body.RowCount = 8;
            for (int r = 0; r < 8; r++) body.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var dirRow = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0, 4, 0, 12)
            };
            dirRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            dirRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            dirRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _txtInstallDir.Width = 410;
            _txtInstallDir.Margin = new Padding(0, 3, 6, 3);
            StyleFlatButton(_btnBrowse);
            _btnBrowse.Padding = new Padding(10, 2, 10, 2);
            dirRow.Controls.Add(_txtInstallDir, 0, 0);
            dirRow.Controls.Add(_btnBrowse, 1, 0);

            _lblOptionsCaption.Margin = new Padding(0, 2, 0, 6);
            _chkDesktop.Margin = new Padding(6, 3, 0, 3);
            _chkStartMenu.Margin = new Padding(6, 3, 0, 3);
            _chkStartup.Margin = new Padding(6, 3, 0, 3);
            _chkLaunchAfter.Margin = new Padding(6, 3, 0, 8);
            _lblPortableNote.MaximumSize = new Size(510, 0);
            _lblPortableNote.Margin = new Padding(0, 4, 0, 2);

            body.Controls.Add(_lblDirCaption, 0, 0);
            body.Controls.Add(dirRow, 0, 1);
            body.Controls.Add(_lblOptionsCaption, 0, 2);
            body.Controls.Add(_chkDesktop, 0, 3);
            body.Controls.Add(_chkStartMenu, 0, 4);
            body.Controls.Add(_chkStartup, 0, 5);
            body.Controls.Add(_chkLaunchAfter, 0, 6);
            body.Controls.Add(_lblPortableNote, 0, 7);
        }
        else
        {
            body.RowCount = 3;
            for (int r = 0; r < 3; r++) body.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            _lblUninstallDesc.MaximumSize = new Size(510, 0);
            _lblUninstallDesc.Margin = new Padding(0, 0, 0, 10);
            _lblUninstallDir.MaximumSize = new Size(510, 0);
            _lblUninstallDir.Margin = new Padding(0, 0, 0, 14);
            _chkRemoveUserData.Margin = new Padding(4, 4, 0, 6);

            body.Controls.Add(_lblUninstallDesc, 0, 0);
            body.Controls.Add(_lblUninstallDir, 0, 1);
            body.Controls.Add(_chkRemoveUserData, 0, 2);
        }

        // 3. Progress area
        var progPanel = new Panel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(18, 4, 18, 8)
        };
        _lblStatus.Dock = DockStyle.Top;
        _lblStatus.Padding = new Padding(0, 5, 0, 0);
        progPanel.Controls.Add(_lblStatus);
        progPanel.Controls.Add(_progress);

        // 4. Footer buttons
        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            BackColor = _bgSub,
            Padding = new Padding(16, 10, 16, 10),
            Margin = Padding.Empty
        };
        StyleFlatButton(_btnAction, _uninstallMode ? _accentDanger : _accentPrimary);
        StyleFlatButton(_btnClose);
        footer.Controls.Add(_btnClose);
        footer.Controls.Add(_btnAction);

        root.Controls.Add(banner, 0, 0);
        root.Controls.Add(body, 0, 1);
        root.Controls.Add(progPanel, 0, 2);
        root.Controls.Add(footer, 0, 3);

        Controls.Add(root);
        AcceptButton = _btnAction;
        CancelButton = _btnClose;

        ResumeLayout(performLayout: true);
    }

    private void BindEvents()
    {
        _btnLang.Click += (_, _) =>
        {
            _isJapanese = !_isJapanese;
            ApplyLocalization();
        };

        _btnBrowse.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog
            {
                SelectedPath = Directory.Exists(_txtInstallDir.Text) ? _txtInstallDir.Text : InstallerEngine.DefaultInstallDir,
                Description = _isJapanese ? "FTPDX のインストール先フォルダを選択してください" : "Select installation folder for FTPDX"
            };
            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                _txtInstallDir.Text = InstallerEngine.NormalizeChosenInstallDir(dlg.SelectedPath);
            }
        };

        _btnClose.Click += (_, _) => Close();
        _btnAction.Click += async (_, _) =>
        {
            if (_uninstallMode) await RunUninstallAsync();
            else await RunInstallAsync();
        };

        FormClosing += (_, e) =>
        {
            if (_isBusy) e.Cancel = true;
        };

        FormClosed += (_, _) =>
        {
            _titleFont?.Dispose();
            _boldFont?.Dispose();
            _monoFont?.Dispose();
        };
    }

    private void ApplyLocalization()
    {
        _btnLang.Text = _isJapanese ? "English" : "日本語";

        if (!_uninstallMode)
        {
            Text = _isJapanese
                ? $"FTPDX v{InstallerEngine.AppVersion} セットアップ"
                : $"FTPDX v{InstallerEngine.AppVersion} Setup";
            _lblTitle.Text = _isJapanese
                ? $"FTPDX v{InstallerEngine.AppVersion} インストール"
                : $"Install FTPDX v{InstallerEngine.AppVersion}";
            _lblSubtitle.Text = _isJapanese
                ? "軽量・高耐久 並列FTP/FTPSクライアントを Windows へインストールします（管理者権限不要）。"
                : "Install the lightweight, resilient parallel FTP/FTPS client for the current Windows user (no admin rights required).";
            _lblDirCaption.Text = _isJapanese ? "インストール先フォルダ:" : "Installation Folder:";
            _btnBrowse.Text = _isJapanese ? "参照..." : "Browse...";
            _lblOptionsCaption.Text = _isJapanese ? "インストールオプション:" : "Installation Options:";
            _chkDesktop.Text = _isJapanese ? "デスクトップにショートカットを作成する" : "Create a desktop shortcut";
            _chkStartMenu.Text = _isJapanese ? "スタートメニューにショートカットを作成する" : "Create Start Menu shortcuts";
            _chkStartup.Text = _isJapanese ? "Windows 起動時に FTPDX を自動起動する" : "Launch FTPDX automatically when Windows starts";
            _chkLaunchAfter.Text = _isJapanese ? "インストール完了後に FTPDX を起動する" : "Launch FTPDX after installation";
            _lblPortableNote.Text = _isJapanese
                ? "※ インストールせずに利用したい場合は、同梱のポータブル版 FTPDX.exe をそのまま起動できます。"
                : "* Prefer not to install? You can run the standalone/portable FTPDX.exe directly without setup.";
            _btnAction.Text = _isJapanese ? "インストール開始" : "Install";
            _btnClose.Text = _isJapanese ? "キャンセル" : "Cancel";
            if (!_hasPayload)
            {
                _btnAction.Enabled = false;
                StyleFlatButton(_btnAction, _accentPrimary);
                _lblStatus.Text = _isJapanese
                    ? "[エラー] 内蔵ペイロード未同梱です。build.bat / build_installer.bat でビルドしてください。"
                    : "[Error] Embedded payload missing. Build using build.bat or build_installer.bat.";
            }
            else if (!_isBusy)
            {
                _lblStatus.Text = _isJapanese ? "準備完了" : "Ready to install";
            }
        }
        else
        {
            string targetDir = InstallerEngine.ResolveExistingInstallDir();
            Text = _isJapanese
                ? $"FTPDX v{InstallerEngine.AppVersion} アンインストール"
                : $"Uninstall FTPDX v{InstallerEngine.AppVersion}";
            _lblTitle.Text = _isJapanese ? "FTPDX のアンインストール" : "Uninstall FTPDX";
            _lblSubtitle.Text = _isJapanese
                ? "インストール済みの FTPDX 本体、ショートカット、自動起動設定を削除します。"
                : "Remove FTPDX application files, shortcuts, and Windows startup entry.";
            _lblUninstallDesc.Text = _isJapanese
                ? "以下のフォルダから FTPDX をアンインストールします:"
                : "FTPDX will be uninstalled from the following folder:";
            _lblUninstallDir.Text = targetDir;
            _chkRemoveUserData.Text = _isJapanese
                ? "保存済みブックマーク・設定データ (%AppData%\\FTPDX) も削除する"
                : "Also delete saved bookmarks and settings (%AppData%\\FTPDX)";
            _btnAction.Text = _isJapanese ? "アンインストール実行" : "Uninstall";
            _btnClose.Text = _isJapanese ? "キャンセル" : "Cancel";
            if (!_isBusy) _lblStatus.Text = _isJapanese ? "確認後「アンインストール実行」を押してください" : "Click Uninstall to proceed";
        }
        PerformLayout();
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        _btnAction.Enabled = !busy;
        _btnClose.Enabled = !busy;
        _btnLang.Enabled = !busy;
        _txtInstallDir.Enabled = !busy;
        _btnBrowse.Enabled = !busy;
        _chkDesktop.Enabled = !busy;
        _chkStartMenu.Enabled = !busy;
        _chkStartup.Enabled = !busy;
        _chkLaunchAfter.Enabled = !busy;
        _chkRemoveUserData.Enabled = !busy;
        StyleFlatButton(_btnAction, _uninstallMode ? _accentDanger : _accentPrimary);
        StyleFlatButton(_btnClose);
        StyleFlatButton(_btnBrowse);
        StyleFlatButton(_btnLang);
    }

    private async Task RunInstallAsync()
    {
        string rawDir = _txtInstallDir.Text.Trim();
        if (string.IsNullOrWhiteSpace(rawDir))
        {
            MessageBox.Show(
                this,
                _isJapanese ? "インストール先フォルダを指定してください。" : "Please specify an installation folder.",
                Text,
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        var options = new InstallOptions(
            InstallDirectory: rawDir,
            CreateDesktopShortcut: _chkDesktop.Checked,
            CreateStartMenuShortcut: _chkStartMenu.Checked,
            RunAtWindowsStartup: _chkStartup.Checked,
            LaunchAfterInstall: _chkLaunchAfter.Checked,
            IsJapanese: _isJapanese);

        SetBusy(true);
        _progress.Value = 0;

        try
        {
            string installedDir = await Task.Run(() =>
                InstallerEngine.Install(options, (pct, msg) =>
                {
                    try
                    {
                        BeginInvoke(() =>
                        {
                            _progress.Value = Math.Clamp(pct, 0, 100);
                            _lblStatus.Text = msg;
                        });
                    }
                    catch { }
                }));

            _progress.Value = 100;
            MessageBox.Show(
                this,
                _isJapanese
                    ? $"FTPDX v{InstallerEngine.AppVersion} のインストールが完了しました。\n\nインストール先:\n{installedDir}"
                    : $"FTPDX v{InstallerEngine.AppVersion} has been installed successfully.\n\nInstalled to:\n{installedDir}",
                Text,
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);

            if (options.LaunchAfterInstall)
            {
                string exePath = Path.Combine(installedDir, "FTPDX.exe");
                if (File.Exists(exePath))
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(exePath)
                        {
                            WorkingDirectory = installedDir,
                            UseShellExecute = true
                        });
                    }
                    catch { }
                }
            }

            SetBusy(false);
            Close();
        }
        catch (Exception ex)
        {
            SetBusy(false);
            _lblStatus.Text = _isJapanese ? $"エラー: {ex.Message}" : $"Error: {ex.Message}";
            MessageBox.Show(
                this,
                _isJapanese ? $"インストールに失敗しました:\n{ex.Message}" : $"Installation failed:\n{ex.Message}",
                Text,
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    private async Task RunUninstallAsync()
    {
        string targetDir = InstallerEngine.ResolveExistingInstallDir();
        var dr = MessageBox.Show(
            this,
            _isJapanese
                ? $"FTPDX をアンインストールしますか？\n\n対象フォルダ:\n{targetDir}" +
                  (_chkRemoveUserData.Checked ? "\n\n※保存済みブックマーク・設定データも削除されます。" : "\n\n※保存済みブックマーク・設定データは保持されます。")
                : $"Uninstall FTPDX from the folder below?\n\n{targetDir}" +
                  (_chkRemoveUserData.Checked ? "\n\n* Saved bookmarks and settings will ALSO be deleted." : "\n\n* Saved bookmarks and settings will be preserved."),
            Text,
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);

        if (dr != DialogResult.Yes) return;

        bool removeData = _chkRemoveUserData.Checked;
        SetBusy(true);
        _progress.Style = ProgressBarStyle.Marquee;

        try
        {
            var outcome = await Task.Run(() =>
                InstallerEngine.Uninstall(targetDir, removeData, _isJapanese, status =>
                {
                    try { BeginInvoke(() => _lblStatus.Text = status); } catch { }
                }));

            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 100;
            MessageBox.Show(
                this,
                _isJapanese ? "FTPDX のアンインストールが完了しました。" : "FTPDX has been uninstalled successfully.",
                Text,
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);

            // 完了ダイアログを閉じた直後（プロセス終了直前）にアンインストーラー自身と空フォルダの遅延削除を開始
            if (outcome.NeedsDeferredSelfCleanup)
            {
                InstallerEngine.ScheduleSelfCleanupAfterExit(outcome.UninstallerExePath, outcome.InstallDirectory);
            }

            SetBusy(false);
            Close();
        }
        catch (Exception ex)
        {
            _progress.Style = ProgressBarStyle.Continuous;
            SetBusy(false);
            _lblStatus.Text = _isJapanese ? $"エラー: {ex.Message}" : $"Error: {ex.Message}";
            MessageBox.Show(
                this,
                _isJapanese ? $"アンインストールに失敗しました:\n{ex.Message}" : $"Uninstallation failed:\n{ex.Message}",
                Text,
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }
}
