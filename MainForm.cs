using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using FluentFTP;

namespace FTPDX;

public class MainForm : Form
{
    private const string AppVersion = "v0.1.3";

    private readonly FtpTransferEngine _engine = new();
    private CancellationTokenSource? _transferCts;
    private UiTheme _theme = ThemeManager.Dark;
    private AppSettings _settings = new();

    private string _currentLocalPath = "";
    private string _currentRemotePath = "/";
    private FtpListItem[] _cachedRemoteItems = Array.Empty<FtpListItem>();
    private List<FtpBookmark> _bookmarks = new();
    private List<FailedTransferItem> _failedItems = new();
    private bool _isTransferring;
    private volatile bool _isScanning;
    private bool _suppressEncryptionPortHint;
    private int _remoteLoadSeq;

    private readonly FileListSorter _localSorter = new();
    private readonly FileListSorter _remoteSorter = new();

    // UI更新の間引き＆速度計測
    private readonly ConcurrentQueue<string> _logQueue = new();
    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 100 };
    private readonly Stopwatch _transferWatch = new();
    private int _progCompleted, _progSkipped, _progFailed, _progTotal, _scanFoundCount;
    private long _progBytes;
    private string _scanCurrentDir = "";

    // 1段目: ヘッダー＆ブックマークバー
    private readonly Label _lblBrand = new() { Text = $"FTPDX {AppVersion}", AutoSize = true, Font = new Font("Yu Gothic UI", 11f, FontStyle.Bold) };
    private readonly ComboBox _cmbBookmarks = new() { DropDownStyle = ComboBoxStyle.DropDown, Width = 200 };
    private readonly Button _btnSaveBookmark = new() { Text = "保存", Width = 58, Height = 26 };
    private readonly Button _btnDeleteBookmark = new() { Text = "削除", Width = 58, Height = 26 };
    private readonly Label _lblConnBadge = new() { Text = "● 未接続", AutoSize = true, Font = new Font("Yu Gothic UI", 9.5f, FontStyle.Bold) };
    private readonly Button _btnTheme = new() { Text = "☀ Light", Width = 78, Height = 26 };

    // 2段目: 接続バー
    private readonly TextBox _txtHost = new() { PlaceholderText = "ホスト名 (例: ftp.example.com)", Width = 175 };
    private readonly NumericUpDown _numPort = new() { Minimum = 1, Maximum = 65535, Value = 21, Width = 58 };
    private readonly TextBox _txtUser = new() { PlaceholderText = "ユーザー名", Width = 108 };
    private readonly TextBox _txtPass = new() { PlaceholderText = "パスワード", UseSystemPasswordChar = true, Width = 108 };
    private readonly Button _btnTogglePass = new() { Text = "👁", Width = 30, Height = 25 };
    private readonly ComboBox _cmbEncryption = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 112 };
    private readonly CheckBox _chkAllowInvalidCert = new() { Text = "自己証明書許可", AutoSize = true, Checked = true };
    private readonly Button _btnConnect = new() { Text = "接続", Width = 68, Height = 26, Font = new Font("Yu Gothic UI", 9f, FontStyle.Bold) };
    private readonly Button _btnDisconnect = new() { Text = "切断", Width = 58, Height = 26, Enabled = false };

    // 3段目: 転送コントロールバー
    private readonly TextBox _txtFilterFolder = new() { Text = "data", Width = 148, PlaceholderText = "例: data (カンマ複数可)" };
    private readonly NumericUpDown _numWorkers = new() { Minimum = 1, Maximum = 16, Value = 5, Width = 52 };
    private readonly CheckBox _chkSkipSameSize = new() { Text = "同サイズをスキップ", AutoSize = true, Checked = true };
    private readonly Button _btnDownload = new() { Text = "⬇ 選択をDL (抽出)", Width = 152, Height = 28, Font = new Font("Yu Gothic UI", 9f, FontStyle.Bold) };
    private readonly Button _btnUpload = new() { Text = "⬆ 選択をUP", Width = 112, Height = 28, Font = new Font("Yu Gothic UI", 9f, FontStyle.Bold) };
    private readonly Button _btnCancel = new() { Text = "■ 中断", Width = 76, Height = 28, Enabled = false };

    // 左ペイン（ローカル）
    private readonly TextBox _txtLocalPath = new() { Dock = DockStyle.Fill };
    private readonly Button _btnLocalUp = new() { Text = "↑", Width = 32, Height = 26 };
    private readonly Button _btnLocalBrowse = new() { Text = "参照", Width = 50, Height = 26 };
    private readonly Button _btnLocalRefresh = new() { Text = "↻", Width = 32, Height = 26 };
    private readonly Button _btnLocalSelectAll = new() { Text = "全選択", Width = 58, Height = 26 };
    private readonly BufferedListView _lvLocal = new()
    {
        View = View.Details,
        CheckBoxes = true,
        FullRowSelect = true,
        Dock = DockStyle.Fill,
        BorderStyle = BorderStyle.FixedSingle
    };

    // 右ペイン（リモート）
    private readonly TextBox _txtRemotePath = new() { Text = "/", Dock = DockStyle.Fill };
    private readonly TextBox _txtRemoteSearch = new() { PlaceholderText = "絞り込み...", Width = 125 };
    private readonly Button _btnRemoteUp = new() { Text = "↑", Width = 32, Height = 26 };
    private readonly Button _btnRemoteRefresh = new() { Text = "↻", Width = 32, Height = 26 };
    private readonly Button _btnRemoteNewDir = new() { Text = "+フォルダ", Width = 74, Height = 26 };
    private readonly Button _btnRemoteSelectAll = new() { Text = "全選択", Width = 58, Height = 26 };
    private readonly BufferedListView _lvRemote = new()
    {
        View = View.Details,
        CheckBoxes = true,
        FullRowSelect = true,
        Dock = DockStyle.Fill,
        AllowDrop = true,
        BorderStyle = BorderStyle.FixedSingle
    };

    // 下部（進捗＋タブ：ログ / 失敗リスト）
    private readonly ProgressBar _progressBar = new() { Dock = DockStyle.Top, Height = 10, Style = ProgressBarStyle.Continuous };
    private readonly Label _lblStatus = new() { Text = "準備完了 — サーバーへ接続してください", Dock = DockStyle.Top, Height = 26, Padding = new Padding(8, 5, 8, 0) };
    private readonly TabControl _bottomTabs = new() { Dock = DockStyle.Fill };
    private readonly TabPage _tabLog = new("転送ログ");
    private readonly TabPage _tabFailed = new("失敗リスト (0)");
    private readonly TextBox _txtLog = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Font = new Font("Consolas", 9), BorderStyle = BorderStyle.None };
    private readonly BufferedListView _lvFailed = new() { View = View.Details, FullRowSelect = true, Dock = DockStyle.Fill, BorderStyle = BorderStyle.None };
    private readonly Button _btnRetryFailed = new() { Text = "失敗ファイルを一括再試行", Width = 185, Height = 26, Enabled = false };
    private readonly Button _btnClearLog = new() { Text = "ログ消去", Width = 78, Height = 24 };

    private SplitContainer _paneSplit = null!;
    private SplitContainer _mainSplit = null!;
    private readonly ToolTip _toolTip = new();

    private readonly List<Panel> _themedPanels = new();
    private readonly List<Panel> _themedSubPanels = new();
    private readonly List<Label> _themedLabels = new();
    private readonly List<CheckBox> _themedChecks = new();
    private readonly List<Button> _neutralButtons = new();

    public MainForm()
    {
        _settings = AppSettingsManager.Load();
        _theme = _settings.ThemeName == "Light" ? ThemeManager.Light : ThemeManager.Dark;

        string defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "FTPDX_Downloads");
        _currentLocalPath = !string.IsNullOrWhiteSpace(_settings.LastLocalDir) && Directory.Exists(_settings.LastLocalDir)
            ? _settings.LastLocalDir
            : defaultDir;
        try { Directory.CreateDirectory(_currentLocalPath); } catch { _currentLocalPath = Environment.GetFolderPath(Environment.SpecialFolder.Desktop); }

        Text = $"FTPDX {AppVersion} — 軽量・高耐久 並列FTP/FTPSクライアント";
        Size = new Size(Math.Clamp(_settings.WindowWidth, 980, 2400), Math.Clamp(_settings.WindowHeight, 640, 1400));
        MinimumSize = new Size(980, 640);
        Font = new Font("Yu Gothic UI", 9.5f);
        KeyPreview = true;

        _cmbEncryption.Items.AddRange(new object[] { "自動 (推奨)", "FTP (平文)", "FTPS (Explicit)", "FTPS (Implicit)" });
        _cmbEncryption.SelectedIndex = 0;

        _txtFilterFolder.Text = _settings.LastFilterFolders;
        _numWorkers.Value = Math.Clamp(_settings.DefaultWorkers, 1, 16);
        _chkSkipSameSize.Checked = _settings.SkipSameSize;

        BuildLayout();
        BuildContextMenus();
        SetupToolTips();
        BindEvents();
        LoadBookmarks();
        LoadLocalDirectory(_currentLocalPath);
        ApplyTheme(_theme);
        _uiTimer.Start();
    }

    private Label CreateLabel(string text, Padding? margin = null)
    {
        var lbl = new Label { Text = text, AutoSize = true, Margin = margin ?? new Padding(4, 6, 2, 0) };
        _themedLabels.Add(lbl);
        return lbl;
    }

    private void BuildLayout()
    {
        SuspendLayout();
        // 1段目: ブランド・ブックマーク・接続ステータス・テーマ切替
        var headerBar = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            Padding = new Padding(8, 5, 8, 4)
        };
        headerBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        headerBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _themedPanels.Add(headerBar);

        var headerLeft = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = Padding.Empty
        };
        _themedPanels.Add(headerLeft);
        _lblBrand.Margin = new Padding(0, 3, 14, 0);
        headerLeft.Controls.AddRange(new Control[]
        {
            _lblBrand,
            CreateLabel("ブックマーク:"), _cmbBookmarks, _btnSaveBookmark, _btnDeleteBookmark
        });

        var headerRight = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Margin = Padding.Empty
        };
        _themedPanels.Add(headerRight);
        _lblConnBadge.Margin = new Padding(6, 5, 10, 0);
        headerRight.Controls.AddRange(new Control[] { _lblConnBadge, _btnTheme });

        headerBar.Controls.Add(headerLeft, 0, 0);
        headerBar.Controls.Add(headerRight, 1, 0);

        // 2段目: サーバー接続設定バー（高DPI・狭幅画面では自動で折り返し見切れ防止）
        var connBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(8, 4, 8, 4),
            WrapContents = true
        };
        _themedSubPanels.Add(connBar);
        _chkAllowInvalidCert.Margin = new Padding(6, 5, 6, 0);
        _themedChecks.Add(_chkAllowInvalidCert);
        connBar.Controls.AddRange(new Control[]
        {
            CreateLabel("Host:", new Padding(0, 5, 2, 0)), _txtHost,
            CreateLabel("Port:", new Padding(6, 5, 2, 0)), _numPort,
            CreateLabel("User:", new Padding(6, 5, 2, 0)), _txtUser,
            CreateLabel("Pass:", new Padding(6, 5, 2, 0)), _txtPass, _btnTogglePass,
            CreateLabel("暗号化:", new Padding(6, 5, 2, 0)), _cmbEncryption,
            _chkAllowInvalidCert,
            _btnConnect, _btnDisconnect
        });

        // 3段目: 転送オプション・実行バー
        var actionBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(8, 5, 8, 5),
            WrapContents = true
        };
        _themedPanels.Add(actionBar);
        _chkSkipSameSize.Margin = new Padding(8, 6, 10, 0);
        _themedChecks.Add(_chkSkipSameSize);
        actionBar.Controls.AddRange(new Control[]
        {
            CreateLabel("抽出フォルダ名 (空欄=全DL):", new Padding(0, 6, 2, 0)), _txtFilterFolder,
            CreateLabel("並列数:", new Padding(10, 6, 2, 0)), _numWorkers,
            _chkSkipSameSize,
            _btnDownload, _btnUpload, _btnCancel
        });

        // 左ペイン: ローカルファイル一覧
        var localPane = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6, 4, 3, 4) };
        _themedPanels.Add(localPane);
        var localHeader = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 6,
            Padding = new Padding(0, 0, 0, 3)
        };
        localHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        localHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        localHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        localHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        localHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        localHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        localHeader.Controls.Add(CreateLabel("ローカル:", new Padding(0, 5, 4, 0)), 0, 0);
        localHeader.Controls.Add(_txtLocalPath, 1, 0);
        localHeader.Controls.Add(_btnLocalUp, 2, 0);
        localHeader.Controls.Add(_btnLocalBrowse, 3, 0);
        localHeader.Controls.Add(_btnLocalRefresh, 4, 0);
        localHeader.Controls.Add(_btnLocalSelectAll, 5, 0);

        _lvLocal.Columns.Add("名前 (チェックでUP対象)", 250);
        _lvLocal.Columns.Add("種類", 72);
        _lvLocal.Columns.Add("サイズ", 92);
        _lvLocal.Columns.Add("更新日時", 128);
        localPane.Controls.Add(_lvLocal);
        localPane.Controls.Add(localHeader);

        // 右ペイン: リモートファイル一覧
        var remotePane = new Panel { Dock = DockStyle.Fill, Padding = new Padding(3, 4, 6, 4) };
        _themedPanels.Add(remotePane);
        var remoteHeader = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 7,
            Padding = new Padding(0, 0, 0, 3)
        };
        remoteHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        remoteHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        remoteHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        remoteHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        remoteHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        remoteHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        remoteHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        remoteHeader.Controls.Add(CreateLabel("リモート:", new Padding(0, 5, 4, 0)), 0, 0);
        remoteHeader.Controls.Add(_txtRemotePath, 1, 0);
        remoteHeader.Controls.Add(_txtRemoteSearch, 2, 0);
        remoteHeader.Controls.Add(_btnRemoteUp, 3, 0);
        remoteHeader.Controls.Add(_btnRemoteRefresh, 4, 0);
        remoteHeader.Controls.Add(_btnRemoteNewDir, 5, 0);
        remoteHeader.Controls.Add(_btnRemoteSelectAll, 6, 0);

        _lvRemote.Columns.Add("名前 (チェックでDL対象 / D&DでUP)", 270);
        _lvRemote.Columns.Add("種類", 72);
        _lvRemote.Columns.Add("サイズ", 92);
        _lvRemote.Columns.Add("更新日時", 128);
        remotePane.Controls.Add(_lvRemote);
        remotePane.Controls.Add(remoteHeader);

        _paneSplit = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical
        };
        _paneSplit.Panel1.Controls.Add(localPane);
        _paneSplit.Panel2.Controls.Add(remotePane);

        // 下部: 進捗バー＋ログ／失敗リストタブ
        var logToolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(4, 2, 4, 2)
        };
        _themedSubPanels.Add(logToolbar);
        logToolbar.Controls.Add(_btnClearLog);
        _tabLog.Controls.Add(_txtLog);
        _tabLog.Controls.Add(logToolbar);

        var failToolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(4, 3, 4, 3)
        };
        _themedSubPanels.Add(failToolbar);
        failToolbar.Controls.Add(_btnRetryFailed);
        _lvFailed.Columns.Add("方向", 58);
        _lvFailed.Columns.Add("リモートパス", 420);
        _lvFailed.Columns.Add("エラー内容", 420);
        _lvFailed.Columns.Add("時刻", 85);
        _tabFailed.Controls.Add(_lvFailed);
        _tabFailed.Controls.Add(failToolbar);

        _bottomTabs.TabPages.Add(_tabLog);
        _bottomTabs.TabPages.Add(_tabFailed);

        var bottomContainer = new Panel { Dock = DockStyle.Fill };
        _themedPanels.Add(bottomContainer);
        bottomContainer.Controls.Add(_bottomTabs);
        bottomContainer.Controls.Add(_lblStatus);
        bottomContainer.Controls.Add(_progressBar);

        _mainSplit = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal
        };
        _mainSplit.Panel1.Controls.Add(_paneSplit);
        _mainSplit.Panel2.Controls.Add(bottomContainer);

        Controls.Add(_mainSplit);
        Controls.Add(actionBar);
        Controls.Add(connBar);
        Controls.Add(headerBar);

        _neutralButtons.AddRange(new[]
        {
            _btnSaveBookmark, _btnDeleteBookmark, _btnTheme, _btnTogglePass, _btnDisconnect,
            _btnLocalUp, _btnLocalBrowse, _btnLocalRefresh, _btnLocalSelectAll,
            _btnRemoteUp, _btnRemoteRefresh, _btnRemoteNewDir, _btnRemoteSelectAll, _btnClearLog
        });

        ResumeLayout(performLayout: true);
    }

    private static void ConfigureSplitContainerSafe(SplitContainer sc, int desiredPanel1Min, int desiredPanel2Min, double ratio)
    {
        try
        {
            int total = sc.Orientation == Orientation.Vertical ? sc.Width : sc.Height;
            int sw = sc.SplitterWidth;
            if (total <= sw + 40) return;

            int maxAllowedMin = Math.Max(25, (total - sw) / 3);
            int p1Min = Math.Min(desiredPanel1Min, maxAllowedMin);
            int p2Min = Math.Min(desiredPanel2Min, maxAllowedMin);

            sc.Panel1MinSize = 0;
            sc.Panel2MinSize = 0;

            int minDist = p1Min;
            int maxDist = total - sw - p2Min;
            if (maxDist >= minDist)
            {
                int target = (int)(total * ratio);
                sc.SplitterDistance = Math.Clamp(target, minDist, maxDist);
                sc.Panel1MinSize = p1Min;
                sc.Panel2MinSize = p2Min;
            }
        }
        catch { }
    }

    private void BuildContextMenus()
    {
        // ローカル右クリックメニュー
        var localMenu = new ContextMenuStrip();
        localMenu.Items.Add("チェック項目をアップロード", null, async (_, _) => await StartUploadFromLocalPaneAsync());
        localMenu.Items.Add("エクスプローラーで開く", null, (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_currentLocalPath}\"") { UseShellExecute = true }); } catch { }
        });
        localMenu.Items.Add("新規ローカルフォルダ作成", null, (_, _) => CreateLocalDirectoryPrompt());
        localMenu.Items.Add(new ToolStripSeparator());
        localMenu.Items.Add("最新に更新 (F5)", null, (_, _) => LoadLocalDirectory(_currentLocalPath));
        _lvLocal.ContextMenuStrip = localMenu;

        // リモート右クリックメニュー
        var remoteMenu = new ContextMenuStrip();
        remoteMenu.Items.Add("チェック項目をダウンロード", null, async (_, _) => await StartDownloadAsync());
        remoteMenu.Items.Add("新規リモートフォルダ作成", null, async (_, _) => await CreateRemoteDirectoryPromptAsync());
        remoteMenu.Items.Add("名前の変更", null, async (_, _) => await RenameSelectedRemoteItemAsync());
        remoteMenu.Items.Add("削除... (Delete)", null, async (_, _) => await DeleteSelectedRemoteItemAsync());
        remoteMenu.Items.Add(new ToolStripSeparator());
        remoteMenu.Items.Add("リモートパスをコピー", null, (_, _) =>
        {
            if (_lvRemote.SelectedItems.Count > 0 && _lvRemote.SelectedItems[0].Tag is FtpListItem item)
            {
                try { Clipboard.SetText(item.FullName); } catch { }
            }
        });
        remoteMenu.Items.Add("最新に更新 (F5)", null, async (_, _) => await LoadRemoteDirectoryAsync(_currentRemotePath));
        _lvRemote.ContextMenuStrip = remoteMenu;
    }

    private void SetupToolTips()
    {
        _toolTip.SetToolTip(_txtFilterFolder, "特定フォルダ名のみ一括DLします。カンマ区切りで複数指定可（例: data, images）。空欄なら全フォルダ対象。");
        _toolTip.SetToolTip(_numWorkers, "同時接続ワーカー数（推奨: 4〜6）。サーバー制限に応じて調整してください。");
        _toolTip.SetToolTip(_chkSkipSameSize, "ローカルに同名かつ同サイズのファイルが既にある場合はダウンロードをスキップします（レジューム対応）。");
        _toolTip.SetToolTip(_btnTogglePass, "パスワードの表示／非表示を切替");
        _toolTip.SetToolTip(_btnSaveBookmark, "現在の接続・抽出設定をブックマークへ保存（パスワードはWindows DPAPIで暗号化）");
        _toolTip.SetToolTip(_cmbEncryption, "通常は「自動 (推奨)」で問題ありません。Implicit FTPS 選択時は標準ポート 990 を自動提案します。");
    }

    private void ApplyTheme(UiTheme t)
    {
        _theme = t;
        BackColor = t.BgWindow;
        ForeColor = t.TextPrimary;
        _lblBrand.ForeColor = t.AccentPrimary;

        foreach (var p in _themedPanels) p.BackColor = t.BgPanel;
        foreach (var p in _themedSubPanels) p.BackColor = t.BgSubPanel;
        foreach (var l in _themedLabels) l.ForeColor = t.TextSecondary;
        foreach (var c in _themedChecks) c.ForeColor = t.TextSecondary;

        _tabLog.BackColor = t.BgPanel;
        _tabLog.ForeColor = t.TextPrimary;
        _tabFailed.BackColor = t.BgPanel;
        _tabFailed.ForeColor = t.TextPrimary;

        foreach (Control c in new Control[] { _cmbBookmarks, _txtHost, _numPort, _txtUser, _txtPass, _cmbEncryption, _txtFilterFolder, _numWorkers, _txtLocalPath, _txtRemotePath, _txtRemoteSearch })
        {
            c.BackColor = t.BgInput;
            c.ForeColor = t.TextPrimary;
        }

        foreach (var lv in new ListView[] { _lvLocal, _lvRemote, _lvFailed })
        {
            lv.BackColor = t.BgList;
            lv.ForeColor = t.TextPrimary;
        }

        _txtLog.BackColor = t.BgList;
        _txtLog.ForeColor = t.TextPrimary;
        _lblStatus.ForeColor = t.TextPrimary;

        foreach (var btn in _neutralButtons) ThemeManager.StyleButton(btn, t);
        ThemeManager.StyleButton(_btnConnect, t, t.AccentPrimary);
        ThemeManager.StyleButton(_btnDownload, t, t.AccentPrimary);
        ThemeManager.StyleButton(_btnUpload, t, t.AccentSuccess);
        ThemeManager.StyleButton(_btnCancel, t, t.AccentDanger);
        ThemeManager.StyleButton(_btnRetryFailed, t, t.AccentPrimary);

        _btnTheme.Text = t.Name == "Dark" ? "☀ Light" : "🌙 Dark";
        UpdateConnectionBadge(_engine.IsConnected ? "Connected" : "Disconnected");
    }

    private void UpdateConnectionBadge(string state)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(() => UpdateConnectionBadge(state)); } catch { }
            return;
        }
        switch (state)
        {
            case "Connected":
                _lblConnBadge.Text = "● 接続中 (Keep-Alive)";
                _lblConnBadge.ForeColor = _theme.AccentSuccess;
                _btnDisconnect.Enabled = !_isTransferring;
                break;
            case "Connecting":
            case "Reconnecting":
                _lblConnBadge.Text = "● 接続/再接続中...";
                _lblConnBadge.ForeColor = _theme.AccentWarning;
                break;
            default:
                _lblConnBadge.Text = "● 未接続";
                _lblConnBadge.ForeColor = _theme.TextSecondary;
                _btnDisconnect.Enabled = false;
                break;
        }
    }

    private void BindEvents()
    {
        Shown += (_, _) =>
        {
            ConfigureSplitContainerSafe(_mainSplit, 180, 130, 0.62);
            ConfigureSplitContainerSafe(_paneSplit, 220, 220, 0.50);
        };

        // キーボードショートカット (F5: 更新 / BackSpace: 親フォルダ / Delete: リモート削除)
        KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.F5)
            {
                e.Handled = true;
                if (_lvRemote.Focused && _engine.IsConfigured)
                {
                    await LoadRemoteDirectoryAsync(_currentRemotePath);
                }
                else if (_lvLocal.Focused)
                {
                    LoadLocalDirectory(_currentLocalPath);
                }
                else
                {
                    LoadLocalDirectory(_currentLocalPath);
                    if (_engine.IsConfigured) await LoadRemoteDirectoryAsync(_currentRemotePath);
                }
            }
            else if (e.KeyCode == Keys.Back)
            {
                if (_lvLocal.Focused)
                {
                    e.Handled = true;
                    NavigateLocalUp();
                }
                else if (_lvRemote.Focused && _engine.IsConfigured)
                {
                    e.Handled = true;
                    await NavigateRemoteUpAsync();
                }
            }
            else if (e.KeyCode == Keys.Delete && _lvRemote.Focused && _lvRemote.SelectedItems.Count > 0)
            {
                e.Handled = true;
                await DeleteSelectedRemoteItemAsync();
            }
        };

        _engine.ConnectionStateChanged += UpdateConnectionBadge;

        _btnTheme.Click += (_, _) => ApplyTheme(_theme.Name == "Dark" ? ThemeManager.Light : ThemeManager.Dark);
        _btnTogglePass.Click += (_, _) => _txtPass.UseSystemPasswordChar = !_txtPass.UseSystemPasswordChar;
        _cmbBookmarks.SelectedIndexChanged += (_, _) => ApplySelectedBookmark();
        _btnSaveBookmark.Click += (_, _) => SaveCurrentBookmark();
        _btnDeleteBookmark.Click += (_, _) => DeleteSelectedBookmark();
        _btnConnect.Click += async (_, _) => await ConnectAsync();
        _btnDisconnect.Click += async (_, _) => await DisconnectAsync();

        // Implicit FTPS 選択時の標準ポート (990 <-> 21) 自動切り替え補助
        _cmbEncryption.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressEncryptionPortHint) return;
            var enc = (EncryptionOption)Math.Clamp(_cmbEncryption.SelectedIndex, 0, 3);
            if (enc == EncryptionOption.ImplicitFtps && _numPort.Value == 21)
                _numPort.Value = 990;
            else if (enc != EncryptionOption.ImplicitFtps && _numPort.Value == 990)
                _numPort.Value = 21;
        };

        // Enterキーで接続（Host/User/Pass欄）
        KeyEventHandler connectOnEnter = async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && _btnConnect.Enabled)
            {
                e.SuppressKeyPress = true;
                await ConnectAsync();
            }
        };
        _txtHost.KeyDown += connectOnEnter;
        _txtUser.KeyDown += connectOnEnter;
        _txtPass.KeyDown += connectOnEnter;

        // ローカル操作
        _btnLocalBrowse.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { SelectedPath = _currentLocalPath };
            if (dlg.ShowDialog(this) == DialogResult.OK) LoadLocalDirectory(dlg.SelectedPath);
        };
        _btnLocalUp.Click += (_, _) => NavigateLocalUp();
        _btnLocalRefresh.Click += (_, _) => LoadLocalDirectory(_currentLocalPath);
        _btnLocalSelectAll.Click += (_, _) => ToggleSelectAll(_lvLocal);
        _txtLocalPath.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                string input = _txtLocalPath.Text.Trim();
                if (Directory.Exists(input))
                {
                    LoadLocalDirectory(input);
                }
                else
                {
                    EnqueueLog($"[ローカル警告] 指定フォルダが見つかりません: {input}");
                    _txtLocalPath.Text = _currentLocalPath;
                }
            }
        };
        _lvLocal.DoubleClick += (_, _) =>
        {
            if (_lvLocal.SelectedItems.Count == 0) return;
            if (_lvLocal.SelectedItems[0].Tag is string path && Directory.Exists(path))
                LoadLocalDirectory(path);
        };
        _lvLocal.ColumnClick += (_, e) => SortListView(_lvLocal, _localSorter, e.Column);

        // リモート操作
        _btnRemoteUp.Click += async (_, _) => await NavigateRemoteUpAsync();
        _btnRemoteRefresh.Click += async (_, _) => await LoadRemoteDirectoryAsync(_currentRemotePath);
        _btnRemoteNewDir.Click += async (_, _) => await CreateRemoteDirectoryPromptAsync();
        _btnRemoteSelectAll.Click += (_, _) => ToggleSelectAll(_lvRemote);
        _txtRemotePath.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                await LoadRemoteDirectoryAsync(_txtRemotePath.Text.Trim());
            }
        };
        _txtRemoteSearch.TextChanged += (_, _) => RenderRemoteList();
        _txtRemoteSearch.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                e.SuppressKeyPress = true;
                _txtRemoteSearch.Clear();
            }
        };
        _lvRemote.DoubleClick += async (_, _) =>
        {
            if (_lvRemote.SelectedItems.Count == 0) return;
            if (_lvRemote.SelectedItems[0].Tag is FtpListItem item && item.Type == FtpObjectType.Directory)
                await LoadRemoteDirectoryAsync(item.FullName);
        };
        _lvRemote.ColumnClick += (_, e) => SortListView(_lvRemote, _remoteSorter, e.Column);

        // 転送操作
        _btnDownload.Click += async (_, _) => await StartDownloadAsync();
        _btnUpload.Click += async (_, _) => await StartUploadFromLocalPaneAsync();
        _btnCancel.Click += (_, _) =>
        {
            _btnCancel.Enabled = false;
            _lblStatus.Text = "中断処理中... 進行中の通信を安全に停止しています";
            _transferCts?.Cancel();
        };
        _btnRetryFailed.Click += async (_, _) => await RetryFailedAsync();
        _btnClearLog.Click += (_, _) => _txtLog.Clear();

        // リモート一覧へのD&Dアップロード
        _lvRemote.DragEnter += (_, e) =>
        {
            if (!_isTransferring && e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
                e.Effect = DragDropEffects.Copy;
            else
                e.Effect = DragDropEffects.None;
        };
        _lvRemote.DragDrop += async (_, e) =>
        {
            if (_isTransferring) return;
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
                await ExecuteUploadAsync(paths);
        };

        _uiTimer.Tick += (_, _) => FlushUiUpdates();

        FormClosing += (_, e) =>
        {
            if (_isTransferring)
            {
                var dr = MessageBox.Show(
                    this,
                    "現在ファイル転送中です。中断してアプリを終了しますか？",
                    "FTPDX - 終了確認",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (dr != DialogResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
            }

            _engine.ConnectionStateChanged -= UpdateConnectionBadge;
            SaveAppSettings();
            try { _transferCts?.Cancel(); } catch { }
            _uiTimer.Stop();
            try
            {
                Task.Run(async () => await _engine.DisposeAsync()).Wait(1500);
            }
            catch { }
        };
    }

    private void NavigateLocalUp()
    {
        var parent = Directory.GetParent(_currentLocalPath);
        if (parent != null) LoadLocalDirectory(parent.FullName);
    }

    private async Task NavigateRemoteUpAsync()
    {
        if (!_engine.IsConfigured) return;
        var parent = _currentRemotePath.TrimEnd('/');
        int idx = parent.LastIndexOf('/');
        await LoadRemoteDirectoryAsync(idx <= 0 ? "/" : parent[..idx]);
    }

    private void SaveAppSettings()
    {
        _settings.ThemeName = _theme.Name;
        if (WindowState == FormWindowState.Normal)
        {
            _settings.WindowWidth = Width;
            _settings.WindowHeight = Height;
        }
        _settings.LastLocalDir = _currentLocalPath;
        _settings.LastFilterFolders = _txtFilterFolder.Text.Trim();
        _settings.DefaultWorkers = (int)_numWorkers.Value;
        _settings.SkipSameSize = _chkSkipSameSize.Checked;
        AppSettingsManager.Save(_settings);
    }

    private static void ToggleSelectAll(ListView lv)
    {
        bool anyUnchecked = lv.Items.Cast<ListViewItem>().Any(i => !i.Checked);
        lv.BeginUpdate();
        foreach (ListViewItem item in lv.Items) item.Checked = anyUnchecked;
        lv.EndUpdate();
    }

    private static void SortListView(ListView lv, FileListSorter sorter, int column)
    {
        if (sorter.SortColumn == column)
            sorter.Order = sorter.Order == SortOrder.Ascending ? SortOrder.Descending : SortOrder.Ascending;
        else
        {
            sorter.SortColumn = column;
            sorter.Order = SortOrder.Ascending;
        }
        lv.ListViewItemSorter = sorter;
        lv.Sort();
    }

    private void LoadLocalDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            _currentLocalPath = path;
            _txtLocalPath.Text = path;

            var di = new DirectoryInfo(path);
            var listItems = new List<ListViewItem>();

            foreach (var dir in di.GetDirectories())
            {
                var lvi = new ListViewItem($"📁 {dir.Name}") { Tag = dir.FullName };
                lvi.SubItems.Add("フォルダ");
                lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, "") { Tag = 0L });
                lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, dir.LastWriteTime.ToString("yyyy-MM-dd HH:mm")) { Tag = dir.LastWriteTime });
                listItems.Add(lvi);
            }
            foreach (var file in di.GetFiles())
            {
                var lvi = new ListViewItem(file.Name) { Tag = file.FullName };
                lvi.SubItems.Add("ファイル");
                lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, FormatBytes(file.Length)) { Tag = file.Length });
                lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, file.LastWriteTime.ToString("yyyy-MM-dd HH:mm")) { Tag = file.LastWriteTime });
                listItems.Add(lvi);
            }

            // O(N log N) の高速一括描画（ソーターを一時解除して AddRange）
            _lvLocal.BeginUpdate();
            _lvLocal.ListViewItemSorter = null;
            _lvLocal.Items.Clear();
            if (listItems.Count > 0) _lvLocal.Items.AddRange(listItems.ToArray());
            _lvLocal.ListViewItemSorter = _localSorter;
            _lvLocal.EndUpdate();
        }
        catch (Exception ex)
        {
            EnqueueLog($"[ローカル読込エラー] {ex.Message}");
        }
    }

    private async Task ConnectAsync()
    {
        if (_isTransferring) return;

        string host = _txtHost.Text.Trim();
        if (string.IsNullOrEmpty(host))
        {
            MessageBox.Show(this, "ホスト名を入力してください。", "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            _btnConnect.Enabled = false;
            var enc = (EncryptionOption)Math.Clamp(_cmbEncryption.SelectedIndex, 0, 3);
            var info = new FtpConnectionInfo(host, (int)_numPort.Value, _txtUser.Text.Trim(), _txtPass.Text, enc, _chkAllowInvalidCert.Checked);
            await _engine.ConnectAsync(info, EnqueueLog, CancellationToken.None);
            string initPath = string.IsNullOrWhiteSpace(_txtRemotePath.Text) ? "/" : _txtRemotePath.Text.Trim();
            await LoadRemoteDirectoryAsync(initPath);
        }
        catch (Exception ex)
        {
            EnqueueLog($"[接続エラー] {ex.Message}");
            MessageBox.Show(this, $"接続できませんでした:\n{ex.Message}", "FTPDX - 接続エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _btnConnect.Enabled = !_isTransferring;
        }
    }

    private async Task DisconnectAsync()
    {
        if (_isTransferring) return;
        await _engine.DisconnectAsync();
        _cachedRemoteItems = Array.Empty<FtpListItem>();
        _lvRemote.Items.Clear();
        EnqueueLog("サーバーから切断しました");
    }

    private async Task LoadRemoteDirectoryAsync(string path)
    {
        if (!_engine.IsConfigured) return;
        int seq = Interlocked.Increment(ref _remoteLoadSeq);
        try
        {
            string target = FtpTransferEngine.NormalizeRemotePath(path);
            var items = await _engine.ListDirectoryAsync(target, CancellationToken.None);
            // 古い非同期応答で最新表示を上書きしない
            if (seq != Volatile.Read(ref _remoteLoadSeq)) return;

            _cachedRemoteItems = items;
            _currentRemotePath = target;
            _txtRemotePath.Text = target;
            RenderRemoteList();
        }
        catch (Exception ex)
        {
            if (seq == Volatile.Read(ref _remoteLoadSeq))
            {
                EnqueueLog($"[一覧取得エラー] {ex.Message}");
            }
        }
    }

    private void RenderRemoteList()
    {
        string keyword = _txtRemoteSearch.Text.Trim();
        var filtered = _cachedRemoteItems
            .Where(x => x.Name is not ("." or ".."))
            .Where(x => string.IsNullOrEmpty(keyword) || x.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase));

        var listItems = new List<ListViewItem>();
        foreach (var item in filtered)
        {
            bool isDir = item.Type == FtpObjectType.Directory;
            var lvi = new ListViewItem(isDir ? $"📁 {item.Name}" : item.Name) { Tag = item };
            lvi.SubItems.Add(isDir ? "フォルダ" : "ファイル");
            lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, isDir ? "" : FormatBytes(item.Size)) { Tag = isDir ? 0L : item.Size });
            lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, item.Modified.ToString("yyyy-MM-dd HH:mm")) { Tag = item.Modified });
            listItems.Add(lvi);
        }

        // O(N log N) の高速一括描画
        _lvRemote.BeginUpdate();
        _lvRemote.ListViewItemSorter = null;
        _lvRemote.Items.Clear();
        if (listItems.Count > 0) _lvRemote.Items.AddRange(listItems.ToArray());
        _lvRemote.ListViewItemSorter = _remoteSorter;
        _lvRemote.EndUpdate();
    }

    private async Task StartDownloadAsync()
    {
        if (_isTransferring)
        {
            MessageBox.Show(this, "現在別の転送が実行中です。完了または中断後に実行してください。", "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!_engine.IsConfigured)
        {
            MessageBox.Show(this, "先にサーバーへ接続してください。", "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var targets = _lvRemote.CheckedItems.Cast<ListViewItem>()
            .Select(x => (FtpListItem)x.Tag!)
            .Select(item => new RemoteSelectionTarget(item.FullName, item.Name, item.Type == FtpObjectType.Directory, item.Size))
            .ToList();

        if (targets.Count == 0)
        {
            string curName = _currentRemotePath == "/" ? "" : _currentRemotePath.Split('/').Last();
            targets.Add(new RemoteSelectionTarget(_currentRemotePath, curName, true, 0));
        }

        SetTransferUiState(true, scanning: true);
        _transferCts = new CancellationTokenSource();
        _transferWatch.Restart();
        try
        {
            var res = await _engine.DownloadFilteredAsync(
                targets,
                _txtFilterFolder.Text,
                _currentLocalPath,
                (int)_numWorkers.Value,
                _chkSkipSameSize.Checked,
                EnqueueLog,
                UpdateScanCounters,
                UpdateProgressCounters,
                _transferCts.Token);

            FinishTransfer("ダウンロード", res);
            LoadLocalDirectory(_currentLocalPath);
        }
        catch (Exception ex)
        {
            EnqueueLog($"[転送エラー] {ex.Message}");
            _lblStatus.Text = $"転送エラー: {ex.Message}";
        }
        finally
        {
            _transferWatch.Stop();
            _transferCts?.Dispose();
            _transferCts = null;
            SetTransferUiState(false, scanning: false);
        }
    }

    private async Task StartUploadFromLocalPaneAsync()
    {
        if (_isTransferring)
        {
            MessageBox.Show(this, "現在別の転送が実行中です。完了または中断後に実行してください。", "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!_engine.IsConfigured)
        {
            MessageBox.Show(this, "先にサーバーへ接続してください。", "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var paths = _lvLocal.CheckedItems.Cast<ListViewItem>().Select(i => (string)i.Tag!).ToArray();
        if (paths.Length == 0)
        {
            MessageBox.Show(this, "左側（ローカル）でアップロードしたいファイルまたはフォルダにチェックを入れてください。", "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        await ExecuteUploadAsync(paths);
    }

    private async Task ExecuteUploadAsync(string[] localPaths)
    {
        if (_isTransferring)
        {
            MessageBox.Show(this, "現在別の転送が実行中です。完了または中断後に実行してください。", "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!_engine.IsConfigured)
        {
            MessageBox.Show(this, "先にサーバーへ接続してください。", "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        SetTransferUiState(true, scanning: false);
        _transferCts = new CancellationTokenSource();
        _transferWatch.Restart();
        try
        {
            var res = await _engine.UploadPathsAsync(
                localPaths,
                _currentRemotePath,
                (int)_numWorkers.Value,
                EnqueueLog,
                UpdateProgressCounters,
                _transferCts.Token);

            FinishTransfer("アップロード", res);
            await LoadRemoteDirectoryAsync(_currentRemotePath);
        }
        catch (Exception ex)
        {
            EnqueueLog($"[アップロードエラー] {ex.Message}");
            _lblStatus.Text = $"アップロードエラー: {ex.Message}";
        }
        finally
        {
            _transferWatch.Stop();
            _transferCts?.Dispose();
            _transferCts = null;
            SetTransferUiState(false, scanning: false);
        }
    }

    private async Task RetryFailedAsync()
    {
        if (_isTransferring || !_engine.IsConfigured || _failedItems.Count == 0) return;

        var jobs = _failedItems.Select(f => f.Job).ToList();
        SetTransferUiState(true, scanning: false);
        _transferCts = new CancellationTokenSource();
        _transferWatch.Restart();
        try
        {
            var res = await _engine.RetryJobsAsync(
                jobs,
                (int)_numWorkers.Value,
                _chkSkipSameSize.Checked,
                EnqueueLog,
                UpdateProgressCounters,
                _transferCts.Token);

            FinishTransfer("再試行", res);
            LoadLocalDirectory(_currentLocalPath);
            await LoadRemoteDirectoryAsync(_currentRemotePath);
        }
        catch (Exception ex)
        {
            EnqueueLog($"[再試行エラー] {ex.Message}");
            _lblStatus.Text = $"再試行エラー: {ex.Message}";
        }
        finally
        {
            _transferWatch.Stop();
            _transferCts?.Dispose();
            _transferCts = null;
            SetTransferUiState(false, scanning: false);
        }
    }

    private void FinishTransfer(string label, TransferResult res)
    {
        UpdateFailedList(res.Failures);
        string elapsed = FormatElapsed(_transferWatch.Elapsed);

        if (res.WasCanceled)
        {
            string msg = $"{label}を中断しました (完了: {res.Completed:N0}, スキップ: {res.Skipped:N0}, 失敗: {res.Failed:N0} / 経過: {elapsed})";
            EnqueueLog($"=== {msg} ===");
            _lblStatus.Text = msg;
            return;
        }

        if (res.AuthFailed)
        {
            string msg = $"{label}を停止しました: 認証エラー(530) (失敗: {res.Failed:N0})";
            EnqueueLog($"=== {msg} ===");
            _lblStatus.Text = msg;
            return;
        }

        int total = res.Completed + res.Skipped + res.Failed;
        if (total == 0)
        {
            _progressBar.Maximum = 1;
            _progressBar.Value = 0;
            string msg = $"{label}完了: 対象ファイルは 0 件でした (所要時間: {elapsed})";
            EnqueueLog($"=== {msg} ===");
            _lblStatus.Text = msg;
            return;
        }

        string doneMsg = $"{label}完了: 成功 {res.Completed:N0} / スキップ {res.Skipped:N0} / 失敗 {res.Failed:N0} (所要時間: {elapsed})";
        EnqueueLog($"=== {doneMsg} ===");
        _lblStatus.Text = doneMsg;
    }

    // --- フォルダ作成・リネーム・削除 ---
    private void CreateLocalDirectoryPrompt()
    {
        string? name = ShowInputDialog("新規ローカルフォルダ", "作成するフォルダ名を入力してください:");
        if (string.IsNullOrWhiteSpace(name)) return;
        string trimmed = name.Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\'))
        {
            MessageBox.Show(this, "フォルダ名にスラッシュまたはバックスラッシュは使用できません。", "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        try
        {
            Directory.CreateDirectory(Path.Combine(_currentLocalPath, trimmed));
            LoadLocalDirectory(_currentLocalPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"フォルダ作成に失敗しました:\n{ex.Message}", "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task CreateRemoteDirectoryPromptAsync()
    {
        if (!_engine.IsConfigured || _isTransferring) return;
        string? name = ShowInputDialog("新規リモートフォルダ", $"作成先: {_currentRemotePath}\nフォルダ名を入力してください:");
        if (string.IsNullOrWhiteSpace(name)) return;
        string trimmed = name.Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\'))
        {
            MessageBox.Show(this, "フォルダ名にスラッシュまたはバックスラッシュは使用できません。", "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        try
        {
            string baseDir = _currentRemotePath.TrimEnd('/');
            await _engine.CreateDirectoryAsync($"{baseDir}/{trimmed}", CancellationToken.None);
            EnqueueLog($"リモートフォルダ作成: {baseDir}/{trimmed}");
            await LoadRemoteDirectoryAsync(_currentRemotePath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"フォルダ作成に失敗しました:\n{ex.Message}", "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task RenameSelectedRemoteItemAsync()
    {
        if (!_engine.IsConfigured || _isTransferring || _lvRemote.SelectedItems.Count == 0) return;
        if (_lvRemote.SelectedItems[0].Tag is not FtpListItem item) return;

        string? newName = ShowInputDialog("名前の変更", "新しい名前を入力してください:", item.Name);
        if (string.IsNullOrWhiteSpace(newName) || newName.Trim() == item.Name) return;
        string trimmed = newName.Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\'))
        {
            MessageBox.Show(this, "名前にスラッシュまたはバックスラッシュは使用できません。", "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            string baseDir = _currentRemotePath.TrimEnd('/');
            string destPath = $"{baseDir}/{trimmed}";
            await _engine.RenameAsync(item.FullName, destPath, CancellationToken.None);
            EnqueueLog($"名前変更: {item.FullName} -> {destPath}");
            await LoadRemoteDirectoryAsync(_currentRemotePath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"名前変更に失敗しました:\n{ex.Message}", "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task DeleteSelectedRemoteItemAsync()
    {
        if (!_engine.IsConfigured || _isTransferring || _lvRemote.SelectedItems.Count == 0) return;
        if (_lvRemote.SelectedItems[0].Tag is not FtpListItem item) return;

        bool isDir = item.Type == FtpObjectType.Directory;
        var dr = MessageBox.Show(
            this,
            $"サーバー上の{(isDir ? "フォルダ（中身を含む）" : "ファイル")}を削除しますか？\n\n{item.FullName}\n\n※この操作は取り消せません。",
            "FTPDX - 削除確認",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);

        if (dr != DialogResult.Yes) return;

        try
        {
            await _engine.DeleteItemAsync(item.FullName, isDir, CancellationToken.None);
            EnqueueLog($"削除完了: {item.FullName}");
            await LoadRemoteDirectoryAsync(_currentRemotePath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"削除に失敗しました:\n{ex.Message}", "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private string? ShowInputDialog(string title, string prompt, string defaultValue = "")
    {
        using var form = new Form
        {
            Text = title,
            Width = 430,
            Height = 172,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = _theme.BgPanel,
            ForeColor = _theme.TextPrimary,
            Font = Font
        };
        var lbl = new Label { Left = 14, Top = 14, Width = 386, Height = 38, Text = prompt, ForeColor = _theme.TextPrimary };
        var txt = new TextBox { Left = 14, Top = 56, Width = 386, Text = defaultValue, BackColor = _theme.BgInput, ForeColor = _theme.TextPrimary };
        var ok = new Button { Text = "OK", Left = 236, Width = 78, Height = 28, Top = 92, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "キャンセル", Left = 322, Width = 78, Height = 28, Top = 92, DialogResult = DialogResult.Cancel };
        ThemeManager.StyleButton(ok, _theme, _theme.AccentPrimary);
        ThemeManager.StyleButton(cancel, _theme);
        form.Controls.AddRange(new Control[] { lbl, txt, ok, cancel });
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        return form.ShowDialog(this) == DialogResult.OK ? txt.Text : null;
    }

    // --- 進捗・状態更新 ---
    private void UpdateFailedList(List<FailedTransferItem> failures)
    {
        _failedItems = failures;
        var items = failures.Select(f =>
        {
            var lvi = new ListViewItem(f.Job.IsUpload ? "UP" : "DL");
            lvi.SubItems.Add(f.Job.RemotePath);
            lvi.SubItems.Add(f.ErrorMessage);
            lvi.SubItems.Add(f.FailedAt.ToString("HH:mm:ss"));
            return lvi;
        }).ToArray();

        _lvFailed.BeginUpdate();
        _lvFailed.Items.Clear();
        if (items.Length > 0) _lvFailed.Items.AddRange(items);
        _lvFailed.EndUpdate();

        _tabFailed.Text = $"失敗リスト ({failures.Count})";
        _btnRetryFailed.Enabled = !_isTransferring && failures.Count > 0;
    }

    private void SetTransferUiState(bool running, bool scanning)
    {
        _isTransferring = running;
        _isScanning = scanning;
        _btnDownload.Enabled = !running;
        _btnUpload.Enabled = !running;
        _btnConnect.Enabled = !running;
        _btnDisconnect.Enabled = !running && _engine.IsConnected;
        _btnRetryFailed.Enabled = !running && _failedItems.Count > 0;
        _btnCancel.Enabled = running;

        if (running)
        {
            Volatile.Write(ref _progCompleted, 0);
            Volatile.Write(ref _progSkipped, 0);
            Volatile.Write(ref _progFailed, 0);
            Volatile.Write(ref _progTotal, 0);
            Interlocked.Exchange(ref _progBytes, 0);
            _progressBar.Value = 0;
            _progressBar.Maximum = 100;
        }

        if (scanning)
        {
            Volatile.Write(ref _scanFoundCount, 0);
            Volatile.Write(ref _scanCurrentDir, "");
            _progressBar.Style = ProgressBarStyle.Marquee;
        }
        else
        {
            _progressBar.Style = ProgressBarStyle.Continuous;
        }
    }

    private void EnqueueLog(string message) => _logQueue.Enqueue($"[{DateTime.Now:HH:mm:ss}] {message}");

    private void UpdateScanCounters(int foundCount, string currentDir)
    {
        Volatile.Write(ref _scanFoundCount, foundCount);
        Volatile.Write(ref _scanCurrentDir, currentDir);
    }

    private void UpdateProgressCounters(int completed, int skipped, int failed, int total, long bytes)
    {
        _isScanning = false;
        Volatile.Write(ref _progCompleted, completed);
        Volatile.Write(ref _progSkipped, skipped);
        Volatile.Write(ref _progFailed, failed);
        Volatile.Write(ref _progTotal, total);
        Interlocked.Exchange(ref _progBytes, bytes);
    }

    private void FlushUiUpdates()
    {
        if (!_logQueue.IsEmpty)
        {
            var sb = new StringBuilder();
            int count = 0;
            while (count < 60 && _logQueue.TryDequeue(out var line))
            {
                sb.AppendLine(line);
                count++;
            }
            if (_txtLog.TextLength > 60000) _txtLog.Clear();
            _txtLog.AppendText(sb.ToString());
        }

        if (_isScanning)
        {
            int found = Volatile.Read(ref _scanFoundCount);
            string dir = Volatile.Read(ref _scanCurrentDir);
            _lblStatus.Text = $"リモートフォルダをスキャン中... 検出済み: {found:N0} ファイル | 探索位置: {dir}";
            return;
        }

        if (_progressBar.Style == ProgressBarStyle.Marquee)
        {
            _progressBar.Style = ProgressBarStyle.Continuous;
        }

        if (!_isTransferring) return;

        int total = Volatile.Read(ref _progTotal);
        if (total > 0)
        {
            int done = Volatile.Read(ref _progCompleted);
            int skip = Volatile.Read(ref _progSkipped);
            int fail = Volatile.Read(ref _progFailed);
            long bytes = Interlocked.Read(ref _progBytes);
            int processed = Math.Min(done + skip + fail, total);

            if (_progressBar.Value > total) _progressBar.Value = 0;
            _progressBar.Maximum = total;
            _progressBar.Value = Math.Clamp(processed, _progressBar.Minimum, total);

            double sec = Math.Max(0.1, _transferWatch.Elapsed.TotalSeconds);
            string speed = _transferWatch.IsRunning ? $" | 速度: {FormatBytes((long)(bytes / sec))}/s" : "";
            _lblStatus.Text = $"進捗: {processed:N0} / {total:N0}  (成功: {done:N0}, スキップ: {skip:N0}, 失敗: {fail:N0}) | 転送量: {FormatBytes(bytes)}{speed}";
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "-";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double val = bytes;
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1) { val /= 1024; idx++; }
        return $"{val:0.##} {units[idx]}";
    }

    private static string FormatElapsed(TimeSpan ts)
    {
        return ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    // --- ブックマーク操作 ---
    private void LoadBookmarks()
    {
        _bookmarks = BookmarkManager.Load();
        RefreshBookmarkCombo();
    }

    private void RefreshBookmarkCombo(string? selectName = null)
    {
        _cmbBookmarks.Items.Clear();
        foreach (var b in _bookmarks) _cmbBookmarks.Items.Add(b);
        if (!string.IsNullOrEmpty(selectName))
        {
            int idx = _bookmarks.FindIndex(b => b.Name.Equals(selectName, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) _cmbBookmarks.SelectedIndex = idx;
        }
    }

    private void ApplySelectedBookmark()
    {
        if (_cmbBookmarks.SelectedItem is not FtpBookmark b) return;
        _suppressEncryptionPortHint = true;
        try
        {
            _txtHost.Text = b.Host;
            _cmbEncryption.SelectedIndex = Math.Clamp((int)b.Encryption, 0, 3);
            _numPort.Value = Math.Clamp(b.Port, (int)_numPort.Minimum, (int)_numPort.Maximum);
            _txtUser.Text = b.User;
            _txtPass.Text = b.Password;
            _chkAllowInvalidCert.Checked = b.AllowInvalidCert;
            _txtFilterFolder.Text = b.FilterFolder;
            _numWorkers.Value = Math.Clamp(b.Workers, (int)_numWorkers.Minimum, (int)_numWorkers.Maximum);
            if (!string.IsNullOrWhiteSpace(b.LocalDir) && Directory.Exists(b.LocalDir))
                LoadLocalDirectory(b.LocalDir);
            _txtRemotePath.Text = string.IsNullOrWhiteSpace(b.InitialRemoteDir) ? "/" : b.InitialRemoteDir;
        }
        finally
        {
            _suppressEncryptionPortHint = false;
        }
    }

    private void SaveCurrentBookmark()
    {
        string host = _txtHost.Text.Trim();
        if (string.IsNullOrEmpty(host))
        {
            MessageBox.Show(this, "ホスト名を入力してください。", "FTPDX - 保存エラー", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        string name = string.IsNullOrWhiteSpace(_cmbBookmarks.Text) ? host : _cmbBookmarks.Text.Trim();
        var existing = _bookmarks.Find(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        var target = existing ?? new FtpBookmark { Name = name };

        target.Host = host;
        target.Port = (int)_numPort.Value;
        target.User = _txtUser.Text.Trim();
        target.Password = _txtPass.Text;
        target.Encryption = (EncryptionOption)Math.Clamp(_cmbEncryption.SelectedIndex, 0, 3);
        target.AllowInvalidCert = _chkAllowInvalidCert.Checked;
        target.FilterFolder = _txtFilterFolder.Text.Trim();
        target.Workers = (int)_numWorkers.Value;
        target.LocalDir = _currentLocalPath;
        target.InitialRemoteDir = FtpTransferEngine.NormalizeRemotePath(
            string.IsNullOrWhiteSpace(_txtRemotePath.Text) ? _currentRemotePath : _txtRemotePath.Text);

        if (existing == null) _bookmarks.Add(target);
        try
        {
            BookmarkManager.Save(_bookmarks);
            RefreshBookmarkCombo(name);
            EnqueueLog($"ブックマークを保存しました (DPAPI暗号化): {name}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"ブックマークの保存に失敗しました:\n{ex.Message}", "FTPDX - 保存エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void DeleteSelectedBookmark()
    {
        if (_cmbBookmarks.SelectedItem is not FtpBookmark b) return;
        if (MessageBox.Show(this, $"ブックマーク「{b.Name}」を削除しますか？", "FTPDX - 削除確認", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;

        _bookmarks.Remove(b);
        try
        {
            BookmarkManager.Save(_bookmarks);
            _cmbBookmarks.Text = "";
            RefreshBookmarkCombo();
            EnqueueLog($"ブックマークを削除しました: {b.Name}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"ブックマークの削除保存に失敗しました:\n{ex.Message}", "FTPDX - 削除エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
