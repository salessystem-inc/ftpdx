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
    private const string AppVersion = "v0.3.1";

    private readonly FtpTransferEngine _engine = new();
    private CancellationTokenSource? _transferCts;
    private UiTheme _theme = ThemeManager.Light;
    private AppSettings _settings = new();
    private readonly ImageList _fileIcons;

    private string _currentLocalPath = "";
    private string _currentRemotePath = "/";
    private string _connectedHostLabel = "";
    private FtpListItem[] _cachedRemoteItems = Array.Empty<FtpListItem>();
    private List<FtpBookmark> _bookmarks = new();
    private List<FailedTransferItem> _failedItems = new();
    private bool _isTransferring;
    private volatile bool _isScanning;
    private bool _suppressEncryptionPortHint;
    private bool _suppressCheckSummary;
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

    // メニューバー
    private readonly MenuStrip _menuStrip = new();
    private ToolStripMenuItem _miThemeToggle = null!;

    // 1段目: 接続・ブックマークバー
    private readonly ComboBox _cmbBookmarks = new() { DropDownStyle = ComboBoxStyle.DropDown, Width = 185, Anchor = AnchorStyles.Left };
    private readonly Button _btnSaveBookmark;
    private readonly Button _btnDeleteBookmark;
    private readonly Button _btnImportIni;
    private readonly Button _btnExportIni;
    private readonly TextBox _txtHost = new() { PlaceholderText = "ftp.example.com", Width = 195, Anchor = AnchorStyles.Left };
    private readonly NumericUpDown _numPort = new() { Minimum = 1, Maximum = 65535, Value = 21, Width = 72, Anchor = AnchorStyles.Left };
    private readonly TextBox _txtUser = new() { PlaceholderText = "ユーザー名", Width = 115, Anchor = AnchorStyles.Left };
    private readonly TextBox _txtPass = new() { PlaceholderText = "パスワード", UseSystemPasswordChar = true, Width = 115, Anchor = AnchorStyles.Left };
    private readonly Button _btnTogglePass;
    private readonly ComboBox _cmbEncryption = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 152, Anchor = AnchorStyles.Left };
    private readonly CheckBox _chkAllowInvalidCert = new() { Text = "自己証明書許可", AutoSize = true, Checked = true, Anchor = AnchorStyles.Left };
    private readonly Button _btnConnect;
    private readonly Button _btnDisconnect;
    private readonly Button _btnTheme;
    private readonly Label _lblConnBadge = new() { Text = "● 未接続", AutoSize = true, Anchor = AnchorStyles.Left };

    // 2段目: FFFTPライク転送・抽出コントロールバー
    private readonly Button _btnUpload;
    private readonly Button _btnDownload;
    private readonly Button _btnCancel;
    private readonly CheckBox _chkEnableFilter = new() { Text = "特定フォルダのみ抽出:", AutoSize = true, Checked = true, Anchor = AnchorStyles.Left };
    private readonly TextBox _txtFilterFolder = new() { Text = "data", Width = 145, PlaceholderText = "例: data, images", Anchor = AnchorStyles.Left };
    private readonly NumericUpDown _numWorkers = new() { Minimum = 1, Maximum = 16, Value = 5, Width = 64, Anchor = AnchorStyles.Left };
    private readonly CheckBox _chkSkipSameSize = new() { Text = "同サイズをスキップ", AutoSize = true, Checked = true, Anchor = AnchorStyles.Left };

    // 左ペイン（ローカル）
    private readonly Label _lblLocalTitle = new() { Text = "ローカル (PC)", AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly TextBox _txtLocalPath = new() { Anchor = AnchorStyles.Left | AnchorStyles.Right, AllowDrop = true };
    private readonly Button _btnLocalUp;
    private readonly Button _btnLocalBrowse;
    private readonly Button _btnLocalRefresh;
    private readonly Button _btnLocalSelectAll;
    private readonly Label _lblLocalSummary = new() { Text = "フォルダ: 0 / ファイル: 0", AutoSize = true, Margin = new Padding(4, 3, 4, 3) };
    private readonly BufferedListView _lvLocal = new()
    {
        View = View.Details,
        CheckBoxes = true,
        FullRowSelect = true,
        HideSelection = false,
        Dock = DockStyle.Fill,
        AllowDrop = true,
        BorderStyle = BorderStyle.FixedSingle
    };

    // 右ペイン（リモート）
    private readonly Label _lblRemoteTitle = new() { Text = "ホスト (リモート)", AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly TextBox _txtRemotePath = new() { Text = "/", Anchor = AnchorStyles.Left | AnchorStyles.Right };
    private readonly TextBox _txtRemoteSearch = new() { PlaceholderText = "表示絞り込み...", Width = 140, Anchor = AnchorStyles.Left };
    private readonly Button _btnRemoteUp;
    private readonly Button _btnRemoteRefresh;
    private readonly Button _btnRemoteNewDir;
    private readonly Button _btnRemoteSelectAll;
    private readonly Label _lblRemoteSummary = new() { Text = "未接続", AutoSize = true, Margin = new Padding(4, 3, 4, 3) };
    private readonly BufferedListView _lvRemote = new()
    {
        View = View.Details,
        CheckBoxes = true,
        FullRowSelect = true,
        HideSelection = false,
        Dock = DockStyle.Fill,
        AllowDrop = true,
        BorderStyle = BorderStyle.FixedSingle
    };

    // 下部（進捗＋タブ：ログ / 失敗リスト＋ステータスバー）
    private readonly ProgressBar _progressBar = new() { Dock = DockStyle.Top, Height = 12, Style = ProgressBarStyle.Continuous };
    private readonly Label _lblStatus = new() { Text = "準備完了 — サーバーへ接続してください（左: ローカル / 右: ホスト）", AutoSize = true, Margin = new Padding(6, 4, 6, 4) };
    private readonly TabControl _bottomTabs = new() { Dock = DockStyle.Fill, Padding = new Point(14, 6) };
    private readonly TabPage _tabLog = new("転送ログ");
    private readonly TabPage _tabFailed = new("失敗リスト (0)");
    private readonly TextBox _txtLog = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Font = new Font("Consolas", 9f), BorderStyle = BorderStyle.None };
    private readonly BufferedListView _lvFailed = new() { View = View.Details, FullRowSelect = true, Dock = DockStyle.Fill, BorderStyle = BorderStyle.None };
    private readonly Button _btnRetryFailed;
    private readonly Button _btnClearLog;

    private readonly StatusStrip _statusStrip = new() { SizingGrip = true };
    private readonly ToolStripStatusLabel _sslConn = new("未接続") { Spring = false };
    private readonly ToolStripStatusLabel _sslHost = new("") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripStatusLabel _sslHint = new("F5: 更新 | BackSpace: 親フォルダ | Delete: 削除 | 左D&D: フォルダ指定 | 右D&D: 即UP") { Spring = false };

    private Panel _localPane = null!;
    private SplitContainer _paneSplit = null!;
    private SplitContainer _mainSplit = null!;
    private readonly ToolTip _toolTip = new();

    private readonly List<Panel> _themedPanels = new();
    private readonly List<Panel> _themedSubPanels = new();
    private readonly List<Panel> _themedBannerPanels = new();
    private readonly List<Label> _themedLabels = new();
    private readonly List<Label> _themedPrimaryLabels = new();
    private readonly List<CheckBox> _themedChecks = new();
    private readonly List<Button> _neutralButtons = new();

    public MainForm()
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Meiryo UI", 9f);

        _settings = AppSettingsManager.Load();
        _theme = _settings.ThemeName == "Dark" ? ThemeManager.Dark : ThemeManager.Light;
        _fileIcons = ThemeManager.CreateFileIcons();

        // DPI・フォントに完全追従する AutoSize ボタン群を初期化（文字切れを構造的に防止）
        _btnSaveBookmark = CreateButton("保存");
        _btnDeleteBookmark = CreateButton("削除");
        _btnImportIni = CreateButton("INI読込", padH: 8);
        _btnExportIni = CreateButton("INI出力", padH: 8);
        _btnTogglePass = CreateButton("表示");
        _btnConnect = CreateButton("接続", bold: true);
        _btnDisconnect = CreateButton("切断");
        _btnDisconnect.Enabled = false;
        _btnTheme = CreateButton("ダーク表示");

        _btnUpload = CreateButton("↑ アップロード (左→右)", bold: true, padH: 12);
        _btnDownload = CreateButton("↓ 抽出ダウンロード (右→左)", bold: true, padH: 12);
        _btnCancel = CreateButton("■ 中断", bold: true, padH: 10);
        _btnCancel.Enabled = false;

        _btnLocalUp = CreateButton("↑ 上へ", padH: 7);
        _btnLocalBrowse = CreateButton("参照...", padH: 7);
        _btnLocalRefresh = CreateButton("↻ 更新", padH: 7);
        _btnLocalSelectAll = CreateButton("全選択", padH: 7);

        _btnRemoteUp = CreateButton("↑ 上へ", padH: 7);
        _btnRemoteRefresh = CreateButton("↻ 更新", padH: 7);
        _btnRemoteNewDir = CreateButton("+ フォルダ", padH: 7);
        _btnRemoteSelectAll = CreateButton("全選択", padH: 7);

        _btnRetryFailed = CreateButton("失敗ファイルを一括再試行", bold: true, padH: 10);
        _btnRetryFailed.Enabled = false;
        _btnClearLog = CreateButton("ログ消去", padH: 8);

        _lblConnBadge.Font = new Font(Font, FontStyle.Bold);
        _lblLocalTitle.Font = new Font(Font, FontStyle.Bold);
        _lblRemoteTitle.Font = new Font(Font, FontStyle.Bold);

        string defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "FTPDX_Downloads");
        _currentLocalPath = !string.IsNullOrWhiteSpace(_settings.LastLocalDir) && Directory.Exists(_settings.LastLocalDir)
            ? _settings.LastLocalDir
            : defaultDir;
        try { Directory.CreateDirectory(_currentLocalPath); }
        catch { _currentLocalPath = Environment.GetFolderPath(Environment.SpecialFolder.Desktop); }

        Text = $"FTPDX {AppVersion} — 軽量・高耐久 並列FTP/FTPSクライアント";
        Size = new Size(Math.Clamp(_settings.WindowWidth, 1020, 2400), Math.Clamp(_settings.WindowHeight, 660, 1400));
        MinimumSize = new Size(1000, 650);
        KeyPreview = true;

        _cmbEncryption.Items.AddRange(new object[] { "自動 (推奨)", "FTP (平文)", "FTPS (Explicit)", "FTPS (Implicit)" });
        _cmbEncryption.SelectedIndex = 0;

        _chkEnableFilter.Checked = _settings.EnableFolderFilter;
        _txtFilterFolder.Text = _settings.LastFilterFolders;
        _numWorkers.Value = Math.Clamp(_settings.DefaultWorkers, 1, 16);
        _chkSkipSameSize.Checked = _settings.SkipSameSize;

        _lvLocal.SmallImageList = _fileIcons;
        _lvRemote.SmallImageList = _fileIcons;

        BuildMenuBar();
        BuildLayout();
        BuildContextMenus();
        SetupToolTips();
        BindEvents();
        UpdateFilterUiState();
        LoadBookmarks();
        LoadLocalDirectory(_currentLocalPath);
        ApplyTheme(_theme);
        _uiTimer.Start();
    }

    private Button CreateButton(string text, bool bold = false, int padH = 9)
    {
        var btn = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(padH, 3, padH, 3),
            Margin = new Padding(3, 2, 3, 2),
            Anchor = AnchorStyles.Left
        };
        if (bold) btn.Font = new Font(Font, FontStyle.Bold);
        return btn;
    }

    private Label CreateLabel(string text, Padding? margin = null)
    {
        var lbl = new Label
        {
            Text = text,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = margin ?? new Padding(6, 4, 2, 4)
        };
        _themedLabels.Add(lbl);
        return lbl;
    }

    private Panel CreateSeparator()
    {
        var sep = new Panel
        {
            Width = 1,
            Height = 22,
            Margin = new Padding(8, 2, 8, 2),
            Anchor = AnchorStyles.Left
        };
        _themedSubPanels.Add(sep);
        return sep;
    }

    private void BuildMenuBar()
    {
        var mConn = new ToolStripMenuItem("接続(&C)");
        mConn.DropDownItems.Add("サーバーへ接続", null, async (_, _) => await ConnectAsync());
        mConn.DropDownItems.Add("切断", null, async (_, _) => await DisconnectAsync());
        mConn.DropDownItems.Add(new ToolStripSeparator());
        mConn.DropDownItems.Add("現在の設定をブックマーク保存", null, (_, _) => SaveCurrentBookmark());
        mConn.DropDownItems.Add("選択中のブックマークを削除", null, (_, _) => DeleteSelectedBookmark());
        mConn.DropDownItems.Add(new ToolStripSeparator());
        var mMigrate = new ToolStripMenuItem("設定の移行 (FFFTP互換 INI)");
        mMigrate.DropDownItems.Add("INIファイルからインポート (FFFTP / FTPDX)...", null, (_, _) => ImportFromIniWorkflow());
        mMigrate.DropDownItems.Add("INIファイルへエクスポート (FFFTP互換)...", null, (_, _) => ExportToIniWorkflow());
        mConn.DropDownItems.Add(mMigrate);
        mConn.DropDownItems.Add(new ToolStripSeparator());
        mConn.DropDownItems.Add("終了(&X)", null, (_, _) => Close());

        var mCmd = new ToolStripMenuItem("コマンド(&M)");
        mCmd.DropDownItems.Add("アップロード (左→右)", null, async (_, _) => await StartUploadFromLocalPaneAsync());
        mCmd.DropDownItems.Add("ダウンロード (右→左)", null, async (_, _) => await StartDownloadAsync());
        mCmd.DropDownItems.Add("転送を中断", null, (_, _) => CancelTransfer());
        mCmd.DropDownItems.Add(new ToolStripSeparator());
        mCmd.DropDownItems.Add("失敗ファイルを一括再試行", null, async (_, _) => await RetryFailedAsync());
        mCmd.DropDownItems.Add("リモートに新規フォルダ作成", null, async (_, _) => await CreateRemoteDirectoryPromptAsync());

        var mView = new ToolStripMenuItem("表示(&V)");
        mView.DropDownItems.Add("すべて最新に更新 (F5)", null, async (_, _) =>
        {
            LoadLocalDirectory(_currentLocalPath);
            if (_engine.IsConfigured) await LoadRemoteDirectoryAsync(_currentRemotePath);
        });
        mView.DropDownItems.Add("ローカルフォルダをエクスプローラーで開く", null, (_, _) => OpenLocalInExplorer());
        mView.DropDownItems.Add(new ToolStripSeparator());
        _miThemeToggle = new ToolStripMenuItem("ダークモードに切替", null, (_, _) => ToggleTheme());
        mView.DropDownItems.Add(_miThemeToggle);
        mView.DropDownItems.Add("転送ログを消去", null, (_, _) => _txtLog.Clear());

        var mHelp = new ToolStripMenuItem("ヘルプ(&H)");
        mHelp.DropDownItems.Add("ショートカット・基本操作ガイド", null, (_, _) => ShowQuickHelp());
        mHelp.DropDownItems.Add($"バージョン情報 (FTPDX {AppVersion})", null, (_, _) =>
        {
            MessageBox.Show(
                this,
                $"FTPDX {AppVersion}\n軽量・高耐久 並列FTP/FTPSクライアント\n\nAuthor: salessystem-inc\nRepository: https://github.com/salessystem-inc/ftpdx\nLicense: MIT License",
                "FTPDX バージョン情報",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        });

        _menuStrip.Items.AddRange(new ToolStripItem[] { mConn, mCmd, mView, mHelp });
        MainMenuStrip = _menuStrip;
    }

    private void BuildLayout()
    {
        SuspendLayout();

        // 1段目: ブックマーク＆接続設定バー（高DPI・狭幅でも自動折り返しで一切見切れない）
        var bookmarkBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(8, 5, 8, 4),
            WrapContents = true
        };
        _themedPanels.Add(bookmarkBar);
        bookmarkBar.Controls.AddRange(new Control[]
        {
            CreateLabel("ブックマーク:", new Padding(0, 4, 4, 4)),
            _cmbBookmarks, _btnSaveBookmark, _btnDeleteBookmark, _btnImportIni, _btnExportIni,
            CreateSeparator(),
            CreateLabel("Host:", new Padding(2, 4, 2, 4)), _txtHost,
            CreateLabel("Port:"), _numPort,
            CreateLabel("User:"), _txtUser,
            CreateLabel("Pass:"), _txtPass, _btnTogglePass,
            CreateLabel("暗号化:"), _cmbEncryption,
            _chkAllowInvalidCert,
            _btnConnect, _btnDisconnect,
            _lblConnBadge,
            _btnTheme
        });
        _chkAllowInvalidCert.Margin = new Padding(6, 4, 6, 4);
        _lblConnBadge.Margin = new Padding(10, 4, 8, 4);
        _themedChecks.Add(_chkAllowInvalidCert);

        // 2段目: FFFTPライク転送・抽出バー
        var actionBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(8, 5, 8, 5),
            WrapContents = true
        };
        _themedSubPanels.Add(actionBar);
        _chkEnableFilter.Margin = new Padding(4, 4, 4, 4);
        _chkSkipSameSize.Margin = new Padding(8, 4, 4, 4);
        _themedChecks.Add(_chkEnableFilter);
        _themedChecks.Add(_chkSkipSameSize);
        actionBar.Controls.AddRange(new Control[]
        {
            _btnUpload, _btnDownload, _btnCancel,
            CreateSeparator(),
            _chkEnableFilter, _txtFilterFolder,
            CreateLabel("並列数:", new Padding(10, 4, 2, 4)), _numWorkers,
            _chkSkipSameSize
        });

        // 左ペイン: ローカル (PC)
        var localPane = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6, 4, 3, 4), AllowDrop = true };
        _localPane = localPane;
        _themedPanels.Add(localPane);

        var localBanner = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(6, 4, 6, 4),
            WrapContents = true
        };
        _themedBannerPanels.Add(localBanner);
        _themedPrimaryLabels.Add(_lblLocalTitle);
        localBanner.Controls.AddRange(new Control[]
        {
            _lblLocalTitle,
            CreateLabel("— 送信元 / 保存先 (フォルダD&Dで指定可)", new Padding(4, 2, 0, 2))
        });

        var localToolbar = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 5,
            RowCount = 1,
            Padding = new Padding(0, 4, 0, 4)
        };
        localToolbar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        localToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        localToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        localToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        localToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        localToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        localToolbar.Controls.Add(_txtLocalPath, 0, 0);
        localToolbar.Controls.Add(_btnLocalUp, 1, 0);
        localToolbar.Controls.Add(_btnLocalBrowse, 2, 0);
        localToolbar.Controls.Add(_btnLocalRefresh, 3, 0);
        localToolbar.Controls.Add(_btnLocalSelectAll, 4, 0);

        var localFooter = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(4, 2, 4, 2)
        };
        _themedSubPanels.Add(localFooter);
        _themedLabels.Add(_lblLocalSummary);
        localFooter.Controls.Add(_lblLocalSummary);

        _lvLocal.Columns.Add("名前", 260);
        _lvLocal.Columns.Add("サイズ", 95, HorizontalAlignment.Right);
        _lvLocal.Columns.Add("更新日時", 140);
        _lvLocal.Columns.Add("種類", 76);

        localPane.Controls.Add(_lvLocal);
        localPane.Controls.Add(localFooter);
        localPane.Controls.Add(localToolbar);
        localPane.Controls.Add(localBanner);

        // 右ペイン: ホスト (リモート)
        var remotePane = new Panel { Dock = DockStyle.Fill, Padding = new Padding(3, 4, 6, 4) };
        _themedPanels.Add(remotePane);

        var remoteBanner = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(6, 4, 6, 4),
            WrapContents = true
        };
        _themedBannerPanels.Add(remoteBanner);
        _themedPrimaryLabels.Add(_lblRemoteTitle);
        remoteBanner.Controls.AddRange(new Control[]
        {
            _lblRemoteTitle,
            CreateLabel("— チェックまたは選択してDL / D&Dで即UP", new Padding(4, 2, 0, 2))
        });

        var remoteToolbar = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 6,
            RowCount = 1,
            Padding = new Padding(0, 4, 0, 4)
        };
        remoteToolbar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        remoteToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        remoteToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        remoteToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        remoteToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        remoteToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        remoteToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        remoteToolbar.Controls.Add(_txtRemotePath, 0, 0);
        remoteToolbar.Controls.Add(_txtRemoteSearch, 1, 0);
        remoteToolbar.Controls.Add(_btnRemoteUp, 2, 0);
        remoteToolbar.Controls.Add(_btnRemoteRefresh, 3, 0);
        remoteToolbar.Controls.Add(_btnRemoteNewDir, 4, 0);
        remoteToolbar.Controls.Add(_btnRemoteSelectAll, 5, 0);

        var remoteFooter = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(4, 2, 4, 2)
        };
        _themedSubPanels.Add(remoteFooter);
        _themedLabels.Add(_lblRemoteSummary);
        remoteFooter.Controls.Add(_lblRemoteSummary);

        _lvRemote.Columns.Add("名前", 260);
        _lvRemote.Columns.Add("サイズ", 95, HorizontalAlignment.Right);
        _lvRemote.Columns.Add("更新日時", 140);
        _lvRemote.Columns.Add("種類", 76);

        remotePane.Controls.Add(_lvRemote);
        remotePane.Controls.Add(remoteFooter);
        remotePane.Controls.Add(remoteToolbar);
        remotePane.Controls.Add(remoteBanner);

        _paneSplit = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            SplitterWidth = 5
        };
        _paneSplit.Panel1.Controls.Add(localPane);
        _paneSplit.Panel2.Controls.Add(remotePane);

        // 下部: 進捗バー＋ステータス行（AutoSizeで絶対に見切れない）＋ログ／失敗リストタブ
        var statusRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(4, 3, 4, 3),
            WrapContents = true
        };
        _themedPanels.Add(statusRow);
        _themedPrimaryLabels.Add(_lblStatus);
        statusRow.Controls.Add(_lblStatus);

        var logToolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(6, 4, 6, 4)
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
            Padding = new Padding(6, 4, 6, 4)
        };
        _themedSubPanels.Add(failToolbar);
        failToolbar.Controls.Add(_btnRetryFailed);
        _lvFailed.Columns.Add("方向", 60);
        _lvFailed.Columns.Add("リモートパス", 440);
        _lvFailed.Columns.Add("エラー内容", 440);
        _lvFailed.Columns.Add("時刻", 90);
        _tabFailed.Controls.Add(_lvFailed);
        _tabFailed.Controls.Add(failToolbar);

        _bottomTabs.TabPages.Add(_tabLog);
        _bottomTabs.TabPages.Add(_tabFailed);

        var bottomContainer = new Panel { Dock = DockStyle.Fill };
        _themedPanels.Add(bottomContainer);
        bottomContainer.Controls.Add(_bottomTabs);
        bottomContainer.Controls.Add(statusRow);
        bottomContainer.Controls.Add(_progressBar);

        _mainSplit = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            SplitterWidth = 5
        };
        _mainSplit.Panel1.Controls.Add(_paneSplit);
        _mainSplit.Panel2.Controls.Add(bottomContainer);

        _statusStrip.Items.AddRange(new ToolStripItem[] { _sslConn, _sslHost, _sslHint });

        // Dock優先順: 最後に追加したTopコントロールほど最上部に配置される
        Controls.Add(_mainSplit);
        Controls.Add(actionBar);
        Controls.Add(bookmarkBar);
        Controls.Add(_menuStrip);
        Controls.Add(_statusStrip);

        _neutralButtons.AddRange(new[]
        {
            _btnSaveBookmark, _btnDeleteBookmark, _btnImportIni, _btnExportIni, _btnTheme, _btnTogglePass, _btnDisconnect,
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
        var localMenu = new ContextMenuStrip();
        localMenu.Items.Add("選択/チェック項目をアップロード (左→右)", null, async (_, _) => await StartUploadFromLocalPaneAsync());
        localMenu.Items.Add("エクスプローラーで開く", null, (_, _) => OpenLocalInExplorer());
        localMenu.Items.Add("新規ローカルフォルダ作成", null, (_, _) => CreateLocalDirectoryPrompt());
        localMenu.Items.Add(new ToolStripSeparator());
        localMenu.Items.Add("最新に更新 (F5)", null, (_, _) => LoadLocalDirectory(_currentLocalPath));
        _lvLocal.ContextMenuStrip = localMenu;

        var remoteMenu = new ContextMenuStrip();
        remoteMenu.Items.Add("選択/チェック項目をダウンロード (右→左)", null, async (_, _) => await StartDownloadAsync());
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
        _toolTip.SetToolTip(_chkEnableFilter, "ON: 指定した名前のフォルダ（例: data）配下だけを複数フォルダから一括抽出DLします。\nOFF: FFFTP同様に選択したファイル・フォルダをそのまま全件DLします。");
        _toolTip.SetToolTip(_txtFilterFolder, "抽出対象フォルダ名。カンマ区切りで複数指定可（例: data, images）。");
        _toolTip.SetToolTip(_numWorkers, "同時接続ワーカー数（推奨: 4〜6）。サーバー制限に応じて調整してください。");
        _toolTip.SetToolTip(_chkSkipSameSize, "ローカルに同名かつ同サイズのファイルが既にある場合はダウンロードをスキップします（レジューム対応）。");
        _toolTip.SetToolTip(_btnTogglePass, "パスワードの表示／非表示を切替");
        _toolTip.SetToolTip(_btnSaveBookmark, "現在の接続・抽出設定をブックマークへ保存（パスワードはWindows DPAPIで暗号化）");
        _toolTip.SetToolTip(_btnImportIni, "FFFTP（設定をファイルに保存）または FTPDX の INI ファイルからホスト設定を一括移行します。");
        _toolTip.SetToolTip(_btnExportIni, "現在のブックマーク一覧を FFFTP 互換の INI ファイルとして保存します（別PCやFFFTPへの移行用）。");
        _toolTip.SetToolTip(_cmbEncryption, "通常は「自動 (推奨)」で問題ありません。Implicit FTPS 選択時は標準ポート 990 を自動提案します。");
        _toolTip.SetToolTip(_txtLocalPath, "ローカルフォルダのパスです。エクスプローラーからフォルダをドラッグ＆ドロップして指定することもできます。");
        _toolTip.SetToolTip(_lvLocal, "ローカルファイル一覧です。エクスプローラーからフォルダをドラッグ＆ドロップすると、そのフォルダがダウンロード先・アップロード元になります。");
    }

    private void ToggleTheme()
    {
        ApplyTheme(_theme.Name == "Dark" ? ThemeManager.Light : ThemeManager.Dark);
    }

    private void ApplyTheme(UiTheme t)
    {
        _theme = t;
        BackColor = t.BgWindow;
        ForeColor = t.TextPrimary;

        var menuRenderer = new ToolStripProfessionalRenderer(new ThemedColorTable(t));
        _menuStrip.Renderer = menuRenderer;
        _menuStrip.BackColor = t.BgPanel;
        _menuStrip.ForeColor = t.TextPrimary;
        ApplyMenuItemColors(_menuStrip.Items, t.TextPrimary);

        if (_lvLocal.ContextMenuStrip != null)
        {
            _lvLocal.ContextMenuStrip.Renderer = menuRenderer;
            _lvLocal.ContextMenuStrip.BackColor = t.BgPanel;
            _lvLocal.ContextMenuStrip.ForeColor = t.TextPrimary;
            ApplyMenuItemColors(_lvLocal.ContextMenuStrip.Items, t.TextPrimary);
        }
        if (_lvRemote.ContextMenuStrip != null)
        {
            _lvRemote.ContextMenuStrip.Renderer = menuRenderer;
            _lvRemote.ContextMenuStrip.BackColor = t.BgPanel;
            _lvRemote.ContextMenuStrip.ForeColor = t.TextPrimary;
            ApplyMenuItemColors(_lvRemote.ContextMenuStrip.Items, t.TextPrimary);
        }

        _statusStrip.BackColor = t.BgSubPanel;
        _statusStrip.ForeColor = t.TextSecondary;

        foreach (var p in _themedPanels) p.BackColor = t.BgPanel;
        foreach (var p in _themedSubPanels) p.BackColor = t.BgSubPanel;
        foreach (var p in _themedBannerPanels) p.BackColor = t.BgPaneBanner;
        foreach (var l in _themedLabels) l.ForeColor = t.TextSecondary;
        foreach (var l in _themedPrimaryLabels) l.ForeColor = t.TextPrimary;
        foreach (var c in _themedChecks) c.ForeColor = t.TextPrimary;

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

        foreach (var btn in _neutralButtons) ThemeManager.StyleButton(btn, t);
        ThemeManager.StyleButton(_btnConnect, t, t.AccentPrimary);
        ThemeManager.StyleButton(_btnDownload, t, t.AccentPrimary);
        ThemeManager.StyleButton(_btnUpload, t, t.AccentSuccess);
        ThemeManager.StyleButton(_btnCancel, t, t.AccentDanger);
        ThemeManager.StyleButton(_btnRetryFailed, t, t.AccentPrimary);

        bool isDark = t.Name == "Dark";
        _btnTheme.Text = isDark ? "ライト表示" : "ダーク表示";
        _miThemeToggle.Text = isDark ? "ライトモードに切替" : "ダークモードに切替";
        UpdateConnectionBadge(_engine.IsConnected ? "Connected" : "Disconnected");
    }

    private static void ApplyMenuItemColors(ToolStripItemCollection items, Color foreColor)
    {
        foreach (ToolStripItem item in items)
        {
            item.ForeColor = foreColor;
            if (item is ToolStripMenuItem mi && mi.DropDownItems.Count > 0)
            {
                ApplyMenuItemColors(mi.DropDownItems, foreColor);
            }
        }
    }

    private void UpdateFilterUiState()
    {
        bool enabled = _chkEnableFilter.Checked;
        _txtFilterFolder.Enabled = enabled;
        string filterLabel = _txtFilterFolder.Text.Trim();
        _btnDownload.Text = enabled && !string.IsNullOrEmpty(filterLabel)
            ? $"↓ 抽出DL [{filterLabel}] (右→左)"
            : "↓ ダウンロード (右→左)";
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
                _sslConn.Text = "接続中 (Keep-Alive)";
                _sslHost.Text = string.IsNullOrEmpty(_connectedHostLabel) ? "" : $"ホスト: {_connectedHostLabel}";
                break;
            case "Connecting":
            case "Reconnecting":
                _lblConnBadge.Text = "● 接続/再接続中...";
                _lblConnBadge.ForeColor = _theme.AccentWarning;
                _sslConn.Text = "接続/再接続中...";
                break;
            default:
                _lblConnBadge.Text = "● 未接続";
                _lblConnBadge.ForeColor = _theme.TextSecondary;
                _btnDisconnect.Enabled = false;
                _sslConn.Text = "未接続";
                _sslHost.Text = "";
                break;
        }
    }

    private void BindEvents()
    {
        Shown += (_, _) =>
        {
            ConfigureSplitContainerSafe(_mainSplit, 180, 150, 0.64);
            ConfigureSplitContainerSafe(_paneSplit, 240, 240, 0.50);
        };

        // キーボードショートカット (F5: 更新 / BackSpace: 親フォルダ / Delete: リモート削除)
        KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.F5)
            {
                e.Handled = true;
                if (_lvRemote.Focused && _engine.IsConfigured)
                    await LoadRemoteDirectoryAsync(_currentRemotePath);
                else if (_lvLocal.Focused)
                    LoadLocalDirectory(_currentLocalPath);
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

        _btnTheme.Click += (_, _) => ToggleTheme();
        _btnTogglePass.Click += (_, _) =>
        {
            _txtPass.UseSystemPasswordChar = !_txtPass.UseSystemPasswordChar;
            _btnTogglePass.Text = _txtPass.UseSystemPasswordChar ? "表示" : "隠す";
        };
        _cmbBookmarks.SelectedIndexChanged += (_, _) => ApplySelectedBookmark();
        _btnSaveBookmark.Click += (_, _) => SaveCurrentBookmark();
        _btnDeleteBookmark.Click += (_, _) => DeleteSelectedBookmark();
        _btnImportIni.Click += (_, _) => ImportFromIniWorkflow();
        _btnExportIni.Click += (_, _) => ExportToIniWorkflow();
        _btnConnect.Click += async (_, _) => await ConnectAsync();
        _btnDisconnect.Click += async (_, _) => await DisconnectAsync();

        _chkEnableFilter.CheckedChanged += (_, _) => UpdateFilterUiState();
        _txtFilterFolder.TextChanged += (_, _) => UpdateFilterUiState();

        _cmbEncryption.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressEncryptionPortHint) return;
            var enc = (EncryptionOption)Math.Clamp(_cmbEncryption.SelectedIndex, 0, 3);
            if (enc == EncryptionOption.ImplicitFtps && _numPort.Value == 21)
                _numPort.Value = 990;
            else if (enc != EncryptionOption.ImplicitFtps && _numPort.Value == 990)
                _numPort.Value = 21;
        };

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
        _btnLocalSelectAll.Click += (_, _) =>
        {
            ToggleSelectAll(_lvLocal);
            UpdateLocalSummary();
        };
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
            var tag = _lvLocal.SelectedItems[0].Tag;
            if (ReferenceEquals(tag, ParentDirectorySentinel.Instance))
            {
                NavigateLocalUp();
            }
            else if (tag is string path && Directory.Exists(path))
            {
                LoadLocalDirectory(path);
            }
        };
        _lvLocal.ItemChecked += (_, e) =>
        {
            if (ReferenceEquals(e.Item.Tag, ParentDirectorySentinel.Instance) && e.Item.Checked)
            {
                e.Item.Checked = false;
                return;
            }
            if (!_suppressCheckSummary) UpdateLocalSummary();
        };
        _lvLocal.ColumnClick += (_, e) => SortListView(_lvLocal, _localSorter, e.Column);

        // リモート操作
        _btnRemoteUp.Click += async (_, _) => await NavigateRemoteUpAsync();
        _btnRemoteRefresh.Click += async (_, _) => await LoadRemoteDirectoryAsync(_currentRemotePath);
        _btnRemoteNewDir.Click += async (_, _) => await CreateRemoteDirectoryPromptAsync();
        _btnRemoteSelectAll.Click += (_, _) =>
        {
            ToggleSelectAll(_lvRemote);
            UpdateRemoteSummary();
        };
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
            var tag = _lvRemote.SelectedItems[0].Tag;
            if (ReferenceEquals(tag, ParentDirectorySentinel.Instance))
            {
                await NavigateRemoteUpAsync();
            }
            else if (tag is FtpListItem item && item.Type == FtpObjectType.Directory)
            {
                await LoadRemoteDirectoryAsync(item.FullName);
            }
        };
        _lvRemote.ItemChecked += (_, e) =>
        {
            if (ReferenceEquals(e.Item.Tag, ParentDirectorySentinel.Instance) && e.Item.Checked)
            {
                e.Item.Checked = false;
                return;
            }
            if (!_suppressCheckSummary) UpdateRemoteSummary();
        };
        _lvRemote.ColumnClick += (_, e) => SortListView(_lvRemote, _remoteSorter, e.Column);

        // 転送操作
        _btnDownload.Click += async (_, _) => await StartDownloadAsync();
        _btnUpload.Click += async (_, _) => await StartUploadFromLocalPaneAsync();
        _btnCancel.Click += (_, _) => CancelTransfer();
        _btnRetryFailed.Click += async (_, _) => await RetryFailedAsync();
        _btnClearLog.Click += (_, _) => _txtLog.Clear();

        // 左ペイン全体へのD&D（エクスプローラーからフォルダ指定・ファイル親フォルダ指定）
        AttachLocalFolderDropTargetRecursive(_localPane);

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
            _fileIcons.Dispose();
        };
    }

    private void CancelTransfer()
    {
        if (!_isTransferring) return;
        _btnCancel.Enabled = false;
        _lblStatus.Text = "中断処理中... 進行中の通信を安全に停止しています";
        _transferCts?.Cancel();
    }

    private void OpenLocalInExplorer()
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_currentLocalPath}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private void ShowQuickHelp()
    {
        MessageBox.Show(
            this,
            "【基本操作（FFFTPライク）】\n" +
            "・左ペインが「ローカル(PC)」、右ペインが「ホスト(リモート)」です。\n" +
            "・フォルダのダブルクリックで中へ移動、一番上の「..」ダブルクリックで親フォルダへ戻ります。\n" +
            "・項目にチェック（または行選択）をして「アップロード(左→右)」「ダウンロード(右→左)」を押します。\n" +
            "・エクスプローラーから左ペインへフォルダをドラッグ＆ドロップすると、そのフォルダがダウンロード先／アップロード元になります。\n" +
            "・エクスプローラーから右ペインへのドラッグ＆ドロップで、即座に並列アップロードできます。\n\n" +
            "【特定フォルダ一括抽出（FTPDXの強み）】\n" +
            "・「特定フォルダのみ抽出」をONにしてフォルダ名（例: data / カンマ区切り複数可）を指定すると、\n" +
            "  複数選択したリモートフォルダ配下から該当フォルダだけを一括ダウンロードします。\n" +
            "・通常の全件ダウンロードをしたい場合はチェックをOFFにしてください。\n\n" +
            "【FFFTP からの設定移行 (INI インポート / エクスポート)】\n" +
            "・FFFTP の「接続 → 設定 → 設定をファイルに保存(INI)」で出力したファイルを「INI読込」で取り込めます。\n" +
            "・「INI出力」で現在のブックマークを FFFTP 互換の INI ファイルとして別PCへ移行できます。\n\n" +
            "【ショートカット】\n" +
            "・F5 : 一覧更新 / BackSpace : 親フォルダ / Delete : リモート削除 / Esc : 絞り込みクリア",
            "FTPDX 操作ガイド",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    private void AttachLocalFolderDropTargetRecursive(Control root)
    {
        root.AllowDrop = true;
        root.DragEnter += HandleLocalFolderDragEnter;
        root.DragDrop += HandleLocalFolderDragDrop;
        foreach (Control child in root.Controls)
        {
            AttachLocalFolderDropTargetRecursive(child);
        }
    }

    private static void HandleLocalFolderDragEnter(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
        {
            e.Effect = (e.AllowedEffect & DragDropEffects.Link) != 0
                ? DragDropEffects.Link
                : DragDropEffects.Copy;
        }
        else
        {
            e.Effect = DragDropEffects.None;
        }
    }

    private void HandleLocalFolderDragDrop(object? sender, DragEventArgs e)
    {
        try
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
                return;

            // フォルダが含まれていれば最初のフォルダを直接指定
            string? targetDir = paths.FirstOrDefault(Directory.Exists);
            HashSet<string>? filesToHighlight = null;

            // ファイルのみがドロップされた場合は、その親フォルダを開いて該当ファイルを選択状態にする
            if (targetDir == null)
            {
                string? firstFile = paths.FirstOrDefault(File.Exists);
                if (firstFile == null) return;

                targetDir = Path.GetDirectoryName(firstFile);
                if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir)) return;

                filesToHighlight = paths
                    .Where(File.Exists)
                    .Where(p => string.Equals(Path.GetDirectoryName(p), targetDir, StringComparison.OrdinalIgnoreCase))
                    .Select(Path.GetFullPath)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }

            string normalizedDir = Path.GetFullPath(targetDir);
            LoadLocalDirectory(normalizedDir);

            if (filesToHighlight != null && filesToHighlight.Count > 0)
            {
                ListViewItem? firstMatched = null;
                _suppressCheckSummary = true;
                _lvLocal.BeginUpdate();
                try
                {
                    foreach (ListViewItem item in _lvLocal.Items)
                    {
                        if (item.Tag is string itemPath && filesToHighlight.Contains(Path.GetFullPath(itemPath)))
                        {
                            item.Selected = true;
                            item.Checked = true;
                            firstMatched ??= item;
                        }
                    }
                }
                finally
                {
                    _lvLocal.EndUpdate();
                    _suppressCheckSummary = false;
                }
                firstMatched?.EnsureVisible();
                UpdateLocalSummary();
                EnqueueLog($"ローカルフォルダを指定しました (D&D・{filesToHighlight.Count}件選択): {normalizedDir}");
            }
            else
            {
                EnqueueLog($"ローカルフォルダを指定しました (D&D): {normalizedDir}");
            }

            if (!_isTransferring)
            {
                _lblStatus.Text = $"ローカルフォルダを指定しました (DL先 / UP元): {normalizedDir}";
            }
            _lvLocal.Focus();
        }
        catch (Exception ex)
        {
            EnqueueLog($"[ローカルD&Dエラー] {ex.Message}");
        }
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
        _settings.EnableFolderFilter = _chkEnableFilter.Checked;
        _settings.LastFilterFolders = _txtFilterFolder.Text.Trim();
        _settings.DefaultWorkers = (int)_numWorkers.Value;
        _settings.SkipSameSize = _chkSkipSameSize.Checked;
        AppSettingsManager.Save(_settings);
    }

    private void ToggleSelectAll(ListView lv)
    {
        var selectable = lv.Items.Cast<ListViewItem>()
            .Where(i => !ReferenceEquals(i.Tag, ParentDirectorySentinel.Instance))
            .ToList();
        bool anyUnchecked = selectable.Any(i => !i.Checked);

        _suppressCheckSummary = true;
        lv.BeginUpdate();
        try
        {
            foreach (var item in selectable) item.Checked = anyUnchecked;
        }
        finally
        {
            lv.EndUpdate();
            _suppressCheckSummary = false;
        }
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

    private void UpdateLocalSummary()
    {
        int dirs = 0, files = 0, checkedCount = 0;
        foreach (ListViewItem item in _lvLocal.Items)
        {
            if (ReferenceEquals(item.Tag, ParentDirectorySentinel.Instance)) continue;
            if (item.SubItems.Count > 3 && item.SubItems[3].Text == "フォルダ") dirs++;
            else files++;
            if (item.Checked) checkedCount++;
        }
        _lblLocalSummary.Text = checkedCount > 0
            ? $"フォルダ: {dirs:N0} / ファイル: {files:N0}  (チェック: {checkedCount:N0})"
            : $"フォルダ: {dirs:N0} / ファイル: {files:N0}";
    }

    private void UpdateRemoteSummary()
    {
        if (!_engine.IsConfigured)
        {
            _lblRemoteSummary.Text = "未接続";
            return;
        }
        int dirs = 0, files = 0, checkedCount = 0;
        foreach (ListViewItem item in _lvRemote.Items)
        {
            if (ReferenceEquals(item.Tag, ParentDirectorySentinel.Instance)) continue;
            if (item.SubItems.Count > 3 && item.SubItems[3].Text == "フォルダ") dirs++;
            else files++;
            if (item.Checked) checkedCount++;
        }
        _lblRemoteSummary.Text = checkedCount > 0
            ? $"フォルダ: {dirs:N0} / ファイル: {files:N0}  (チェック: {checkedCount:N0})"
            : $"フォルダ: {dirs:N0} / ファイル: {files:N0}";
    }

    private static ListViewItem CreateParentListItem()
    {
        var lvi = new ListViewItem("..", 0) { Tag = ParentDirectorySentinel.Instance };
        lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, "") { Tag = 0L });
        lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, "") { Tag = DateTime.MinValue });
        lvi.SubItems.Add("親フォルダ");
        return lvi;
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

            if (di.Parent != null)
            {
                listItems.Add(CreateParentListItem());
            }

            foreach (var dir in di.GetDirectories())
            {
                var lvi = new ListViewItem(dir.Name, 1) { Tag = dir.FullName };
                lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, "") { Tag = 0L });
                lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, dir.LastWriteTime.ToString("yyyy-MM-dd HH:mm")) { Tag = dir.LastWriteTime });
                lvi.SubItems.Add("フォルダ");
                listItems.Add(lvi);
            }
            foreach (var file in di.GetFiles())
            {
                var lvi = new ListViewItem(file.Name, 2) { Tag = file.FullName };
                lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, FormatBytes(file.Length)) { Tag = file.Length });
                lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, file.LastWriteTime.ToString("yyyy-MM-dd HH:mm")) { Tag = file.LastWriteTime });
                lvi.SubItems.Add("ファイル");
                listItems.Add(lvi);
            }

            _suppressCheckSummary = true;
            _lvLocal.BeginUpdate();
            try
            {
                _lvLocal.ListViewItemSorter = null;
                _lvLocal.Items.Clear();
                if (listItems.Count > 0) _lvLocal.Items.AddRange(listItems.ToArray());
                _lvLocal.ListViewItemSorter = _localSorter;
            }
            finally
            {
                _lvLocal.EndUpdate();
                _suppressCheckSummary = false;
            }
            UpdateLocalSummary();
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
            _connectedHostLabel = $"{info.Host}:{info.Port}";
            await _engine.ConnectAsync(info, EnqueueLog, CancellationToken.None);
            string initPath = string.IsNullOrWhiteSpace(_txtRemotePath.Text) ? "/" : _txtRemotePath.Text.Trim();
            await LoadRemoteDirectoryAsync(initPath);
        }
        catch (Exception ex)
        {
            _connectedHostLabel = "";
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
        _connectedHostLabel = "";
        await _engine.DisconnectAsync();
        _cachedRemoteItems = Array.Empty<FtpListItem>();
        _lvRemote.Items.Clear();
        UpdateRemoteSummary();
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
        if (_currentRemotePath != "/")
        {
            listItems.Add(CreateParentListItem());
        }

        foreach (var item in filtered)
        {
            bool isDir = item.Type == FtpObjectType.Directory;
            var lvi = new ListViewItem(item.Name, isDir ? 1 : 2) { Tag = item };
            lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, isDir ? "" : FormatBytes(item.Size)) { Tag = isDir ? 0L : item.Size });
            lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, item.Modified.ToString("yyyy-MM-dd HH:mm")) { Tag = item.Modified });
            lvi.SubItems.Add(isDir ? "フォルダ" : "ファイル");
            listItems.Add(lvi);
        }

        _suppressCheckSummary = true;
        _lvRemote.BeginUpdate();
        try
        {
            _lvRemote.ListViewItemSorter = null;
            _lvRemote.Items.Clear();
            if (listItems.Count > 0) _lvRemote.Items.AddRange(listItems.ToArray());
            _lvRemote.ListViewItemSorter = _remoteSorter;
        }
        finally
        {
            _lvRemote.EndUpdate();
            _suppressCheckSummary = false;
        }
        UpdateRemoteSummary();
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

        // チェック項目を優先し、未チェック時は選択（ハイライト）項目を対象にする（FFFTPライク操作）
        var pickedItems = _lvRemote.CheckedItems.Cast<ListViewItem>()
            .Select(x => x.Tag)
            .OfType<FtpListItem>()
            .ToList();

        if (pickedItems.Count == 0)
        {
            pickedItems = _lvRemote.SelectedItems.Cast<ListViewItem>()
                .Select(x => x.Tag)
                .OfType<FtpListItem>()
                .ToList();
        }

        var targets = pickedItems
            .Select(item => new RemoteSelectionTarget(item.FullName, item.Name, item.Type == FtpObjectType.Directory, item.Size))
            .ToList();

        string activeFilter = _chkEnableFilter.Checked ? _txtFilterFolder.Text.Trim() : "";

        if (targets.Count == 0)
        {
            if (string.IsNullOrEmpty(activeFilter))
            {
                var dr = MessageBox.Show(
                    this,
                    $"項目が選択されていません。\n現在表示中のリモートフォルダ「{_currentRemotePath}」配下をすべてダウンロードしますか？",
                    "FTPDX - ダウンロード確認",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (dr != DialogResult.Yes) return;
            }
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
                activeFilter,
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

        // チェック項目を優先し、未チェック時は選択（ハイライト）項目を対象にする（FFFTPライク操作）
        var paths = _lvLocal.CheckedItems.Cast<ListViewItem>()
            .Select(i => i.Tag)
            .OfType<string>()
            .ToArray();

        if (paths.Length == 0)
        {
            paths = _lvLocal.SelectedItems.Cast<ListViewItem>()
                .Select(i => i.Tag)
                .OfType<string>()
                .ToArray();
        }

        if (paths.Length == 0)
        {
            MessageBox.Show(this, "左側（ローカル）でアップロードしたいファイルまたはフォルダを選択（またはチェック）してください。", "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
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
            _progressBar.Value = 0;
            _progressBar.Maximum = 1;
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
            AutoScaleMode = AutoScaleMode.Dpi,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(420, 0),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = _theme.BgPanel,
            ForeColor = _theme.TextPrimary,
            Font = Font,
            Padding = new Padding(14)
        };

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 3
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var lbl = new Label
        {
            Text = prompt,
            AutoSize = true,
            MaximumSize = new Size(390, 0),
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 8)
        };
        var txt = new TextBox
        {
            Text = defaultValue,
            Width = 390,
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            BackColor = _theme.BgInput,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 12)
        };

        var btnPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            Margin = Padding.Empty
        };
        var ok = CreateButton("OK", bold: true, padH: 14);
        ok.DialogResult = DialogResult.OK;
        var cancel = CreateButton("キャンセル", padH: 12);
        cancel.DialogResult = DialogResult.Cancel;
        ThemeManager.StyleButton(ok, _theme, _theme.AccentPrimary);
        ThemeManager.StyleButton(cancel, _theme);

        btnPanel.Controls.Add(cancel);
        btnPanel.Controls.Add(ok);

        root.Controls.Add(lbl, 0, 0);
        root.Controls.Add(txt, 0, 1);
        root.Controls.Add(btnPanel, 0, 2);

        form.Controls.Add(root);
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
        _btnImportIni.Enabled = !running;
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
            _chkEnableFilter.Checked = b.EnableFolderFilter;
            _txtFilterFolder.Text = b.FilterFolder;
            _numWorkers.Value = Math.Clamp(b.Workers, (int)_numWorkers.Minimum, (int)_numWorkers.Maximum);
            if (!string.IsNullOrWhiteSpace(b.LocalDir) && Directory.Exists(b.LocalDir))
                LoadLocalDirectory(b.LocalDir);
            _txtRemotePath.Text = string.IsNullOrWhiteSpace(b.InitialRemoteDir) ? "/" : b.InitialRemoteDir;
            UpdateFilterUiState();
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
        target.EnableFolderFilter = _chkEnableFilter.Checked;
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

    // --- FFFTP互換 INI インポート / エクスポート（設定移行） ---
    private void ImportFromIniWorkflow()
    {
        if (_isTransferring)
        {
            MessageBox.Show(this, "転送中は設定インポートを実行できません。完了または中断後に実行してください。", "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using var ofd = new OpenFileDialog
        {
            Title = "インポートする FFFTP / FTPDX 設定ファイル (INI) を選択",
            Filter = "INI 設定ファイル (*.ini)|*.ini|すべてのファイル (*.*)|*.*",
            CheckFileExists = true
        };
        if (ofd.ShowDialog(this) != DialogResult.OK) return;

        IniPreviewSummary preview;
        try
        {
            preview = FfftpIniMigrator.InspectIniFile(ofd.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"INI ファイルの解析に失敗しました:\n{ex.Message}", "FTPDX - インポートエラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        if (preview.HostCount == 0)
        {
            MessageBox.Show(
                this,
                "インポート可能なホスト設定が見つかりませんでした。\nFFFTP の「接続 → 設定 → 設定をファイルに保存」で作成した INI ファイルを選択してください。",
                "FTPDX - インポート",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        var opt = ShowIniImportOptionsDialog(Path.GetFileName(ofd.FileName), preview);
        if (opt == null) return;

        try
        {
            string? masterPass = opt.Value.MasterPassword;
            var res = FfftpIniMigrator.ImportFromIni(ofd.FileName, masterPass, opt.Value.IncludeGroupPrefix);

            // 復号できなかった暗号化パスワードがある場合、任意でマスターパスワード再入力（最大3回、スキップ可）
            int retryAttempt = 0;
            while (res.PasswordUndecryptedCount > 0 && retryAttempt < 3)
            {
                string prompt = string.IsNullOrEmpty(masterPass)
                    ? $"{res.PasswordUndecryptedCount} 件のパスワードが標準鍵で復号できませんでした。\nFFFTP でカスタムのマスターパスワードを設定している場合は入力してください（スキップでパスワード未設定のまま続行）。"
                    : $"入力されたマスターパスワードでは {res.PasswordUndecryptedCount} 件のパスワードを復号できませんでした。\n正しいマスターパスワードを再入力してください（スキップで続行）。";

                string? retryMaster = ShowPasswordInputDialog("FFFTP マスターパスワードの入力", prompt);
                if (string.IsNullOrEmpty(retryMaster))
                {
                    break;
                }

                masterPass = retryMaster;
                res = FfftpIniMigrator.ImportFromIni(ofd.FileName, masterPass, opt.Value.IncludeGroupPrefix);
                retryAttempt++;
            }

            int added = 0;
            int updated = 0;

            if (opt.Value.ReplaceAll)
            {
                _bookmarks = new List<FtpBookmark>(res.Bookmarks);
                added = res.Bookmarks.Count;
            }
            else
            {
                foreach (var incoming in res.Bookmarks)
                {
                    int existingIdx = _bookmarks.FindIndex(b => b.Name.Equals(incoming.Name, StringComparison.OrdinalIgnoreCase));
                    if (existingIdx >= 0)
                    {
                        _bookmarks[existingIdx] = incoming;
                        updated++;
                    }
                    else
                    {
                        _bookmarks.Add(incoming);
                        added++;
                    }
                }
            }

            BookmarkManager.Save(_bookmarks);
            string? selectName = res.Bookmarks.FirstOrDefault()?.Name;
            RefreshBookmarkCombo(selectName);

            var msg = new StringBuilder();
            msg.AppendLine("INI ファイルからの設定移行が完了しました（パスワードは Windows DPAPI で再暗号化保存済み）。");
            msg.AppendLine();
            msg.AppendLine($"・文字コード: {res.DetectedEncodingName}");
            msg.AppendLine(opt.Value.ReplaceAll
                ? $"・取り込み件数 (全置換): {added:N0} 件"
                : $"・新規追加: {added:N0} 件 / 同名上書き: {updated:N0} 件");
            if (res.GroupSkippedCount > 0)
                msg.AppendLine($"・グループ見出し除外: {res.GroupSkippedCount:N0} 件");
            if (res.PasswordDecryptedCount > 0)
                msg.AppendLine($"・暗号化パスワード復号成功: {res.PasswordDecryptedCount:N0} 件");
            if (res.PasswordUndecryptedCount > 0)
            {
                msg.AppendLine();
                msg.AppendLine($"[注意] {res.PasswordUndecryptedCount:N0} 件はパスワードを復号できませんでした（接続前に再入力してください）:");
                foreach (var n in res.UndecryptedHostNames.Take(5))
                    msg.AppendLine($"  - {n}");
                if (res.UndecryptedHostNames.Count > 5)
                    msg.AppendLine($"  ...ほか {res.UndecryptedHostNames.Count - 5} 件");
            }

            EnqueueLog($"INIインポート完了: {Path.GetFileName(ofd.FileName)} (追加:{added}, 上書き:{updated}, 復号:{res.PasswordDecryptedCount}, 未復号:{res.PasswordUndecryptedCount})");
            MessageBox.Show(this, msg.ToString(), "FTPDX - INI インポート完了", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            EnqueueLog($"[INIインポートエラー] {ex.Message}");
            MessageBox.Show(this, $"インポート中にエラーが発生しました:\n{ex.Message}", "FTPDX - インポートエラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ExportToIniWorkflow()
    {
        if (_bookmarks.Count == 0)
        {
            MessageBox.Show(this, "エクスポートするブックマークが登録されていません。\n先に接続設定を「保存」してから実行してください。", "FTPDX - INI エクスポート", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var opt = ShowIniExportOptionsDialog(_bookmarks.Count);
        if (opt == null) return;

        using var sfd = new SaveFileDialog
        {
            Title = "FFFTP 互換 INI ファイルとして保存",
            Filter = "INI 設定ファイル (*.ini)|*.ini|すべてのファイル (*.*)|*.*",
            FileName = "ffftp.ini",
            OverwritePrompt = true
        };
        if (sfd.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            FfftpIniMigrator.ExportToIni(sfd.FileName, _bookmarks, opt.Value.IncludePasswords, opt.Value.MasterPassword);
            EnqueueLog($"INIエクスポート完了 ({_bookmarks.Count:N0} 件): {sfd.FileName}");
            MessageBox.Show(
                this,
                $"ブックマーク {_bookmarks.Count:N0} 件を FFFTP 互換 INI ファイルへ保存しました。\n\n保存先:\n{sfd.FileName}\n\n" +
                (opt.Value.IncludePasswords
                    ? "※パスワードは AES-256-CBC (0C形式) で暗号化して出力しています。"
                    : "※パスワードは除外して出力しました。"),
                "FTPDX - INI エクスポート完了",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            EnqueueLog($"[INIエクスポートエラー] {ex.Message}");
            MessageBox.Show(this, $"エクスポート中にエラーが発生しました:\n{ex.Message}", "FTPDX - エクスポートエラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private (bool ReplaceAll, bool IncludeGroupPrefix, string MasterPassword)? ShowIniImportOptionsDialog(
        string fileName,
        IniPreviewSummary preview)
    {
        using var form = new Form
        {
            Text = "INI ファイルからインポート (FFFTP / FTPDX)",
            AutoScaleMode = AutoScaleMode.Dpi,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(470, 0),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = _theme.BgPanel,
            ForeColor = _theme.TextPrimary,
            Font = Font,
            Padding = new Padding(14)
        };

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 7
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int r = 0; r < 7; r++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var lblSummary = new Label
        {
            Text = $"ファイル: {fileName}\n検出ホスト: {preview.HostCount:N0} 件 / グループ見出し: {preview.GroupCount:N0} 件 / 暗号化PW: {preview.EncryptedPasswordCount:N0} 件\n文字コード: {preview.DetectedEncodingName}",
            AutoSize = true,
            MaximumSize = new Size(440, 0),
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 10)
        };

        var rbMerge = new RadioButton
        {
            Text = "既存ブックマークへ追加・同名上書き（推奨）",
            AutoSize = true,
            Checked = true,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 2, 0, 2)
        };
        var rbReplace = new RadioButton
        {
            Text = "既存ブックマークをすべて置き換える",
            AutoSize = true,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 2, 0, 8)
        };
        var chkGroup = new CheckBox
        {
            Text = "FFFTP のグループ名をブックマーク名に含める（例: グループ / ホスト名）",
            AutoSize = true,
            Checked = true,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 10)
        };
        var lblMaster = new Label
        {
            Text = "マスターパスワード（未設定・標準のままの場合は空欄でOK）:",
            AutoSize = true,
            ForeColor = _theme.TextSecondary,
            Margin = new Padding(0, 0, 0, 4)
        };
        var txtMaster = new TextBox
        {
            UseSystemPasswordChar = true,
            Width = 430,
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            BackColor = _theme.BgInput,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 12)
        };

        var btnPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            Margin = Padding.Empty
        };
        var ok = CreateButton("インポート実行", bold: true, padH: 12);
        ok.DialogResult = DialogResult.OK;
        var cancel = CreateButton("キャンセル", padH: 12);
        cancel.DialogResult = DialogResult.Cancel;
        ThemeManager.StyleButton(ok, _theme, _theme.AccentPrimary);
        ThemeManager.StyleButton(cancel, _theme);
        btnPanel.Controls.Add(cancel);
        btnPanel.Controls.Add(ok);

        root.Controls.Add(lblSummary, 0, 0);
        root.Controls.Add(rbMerge, 0, 1);
        root.Controls.Add(rbReplace, 0, 2);
        root.Controls.Add(chkGroup, 0, 3);
        root.Controls.Add(lblMaster, 0, 4);
        root.Controls.Add(txtMaster, 0, 5);
        root.Controls.Add(btnPanel, 0, 6);

        form.Controls.Add(root);
        form.AcceptButton = ok;
        form.CancelButton = cancel;

        if (form.ShowDialog(this) != DialogResult.OK) return null;
        return (rbReplace.Checked, chkGroup.Checked, txtMaster.Text);
    }

    private (bool IncludePasswords, string MasterPassword)? ShowIniExportOptionsDialog(int count)
    {
        using var form = new Form
        {
            Text = "INI ファイルへエクスポート (FFFTP 互換)",
            AutoScaleMode = AutoScaleMode.Dpi,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(460, 0),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = _theme.BgPanel,
            ForeColor = _theme.TextPrimary,
            Font = Font,
            Padding = new Padding(14)
        };

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 5
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int r = 0; r < 5; r++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var lblInfo = new Label
        {
            Text = $"現在のブックマーク {count:N0} 件を FFFTP 互換 INI 形式で保存します。\nFTPDX の抽出フォルダ設定や並列数も拡張キーとして併記されます。",
            AutoSize = true,
            MaximumSize = new Size(430, 0),
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 10)
        };
        var chkPass = new CheckBox
        {
            Text = "パスワードを暗号化 (AES-256-CBC / 0C形式) して含める",
            AutoSize = true,
            Checked = true,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 8)
        };
        var lblMaster = new Label
        {
            Text = "暗号化用マスターパスワード（空欄時は標準鍵 DefaultPassword を使用）:",
            AutoSize = true,
            ForeColor = _theme.TextSecondary,
            Margin = new Padding(0, 0, 0, 4)
        };
        var txtMaster = new TextBox
        {
            UseSystemPasswordChar = true,
            Width = 420,
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            BackColor = _theme.BgInput,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 12)
        };
        chkPass.CheckedChanged += (_, _) => txtMaster.Enabled = chkPass.Checked;

        var btnPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            Margin = Padding.Empty
        };
        var ok = CreateButton("保存先を選択...", bold: true, padH: 12);
        ok.DialogResult = DialogResult.OK;
        var cancel = CreateButton("キャンセル", padH: 12);
        cancel.DialogResult = DialogResult.Cancel;
        ThemeManager.StyleButton(ok, _theme, _theme.AccentPrimary);
        ThemeManager.StyleButton(cancel, _theme);
        btnPanel.Controls.Add(cancel);
        btnPanel.Controls.Add(ok);

        root.Controls.Add(lblInfo, 0, 0);
        root.Controls.Add(chkPass, 0, 1);
        root.Controls.Add(lblMaster, 0, 2);
        root.Controls.Add(txtMaster, 0, 3);
        root.Controls.Add(btnPanel, 0, 4);

        form.Controls.Add(root);
        form.AcceptButton = ok;
        form.CancelButton = cancel;

        if (form.ShowDialog(this) != DialogResult.OK) return null;
        return (chkPass.Checked, txtMaster.Text);
    }

    private string? ShowPasswordInputDialog(string title, string prompt)
    {
        using var form = new Form
        {
            Text = title,
            AutoScaleMode = AutoScaleMode.Dpi,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(440, 0),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = _theme.BgPanel,
            ForeColor = _theme.TextPrimary,
            Font = Font,
            Padding = new Padding(14)
        };

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 3
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int r = 0; r < 3; r++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var lbl = new Label
        {
            Text = prompt,
            AutoSize = true,
            MaximumSize = new Size(410, 0),
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 8)
        };
        var txt = new TextBox
        {
            UseSystemPasswordChar = true,
            Width = 410,
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            BackColor = _theme.BgInput,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 12)
        };

        var btnPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            Margin = Padding.Empty
        };
        var ok = CreateButton("OK", bold: true, padH: 14);
        ok.DialogResult = DialogResult.OK;
        var cancel = CreateButton("スキップ", padH: 12);
        cancel.DialogResult = DialogResult.Cancel;
        ThemeManager.StyleButton(ok, _theme, _theme.AccentPrimary);
        ThemeManager.StyleButton(cancel, _theme);
        btnPanel.Controls.Add(cancel);
        btnPanel.Controls.Add(ok);

        root.Controls.Add(lbl, 0, 0);
        root.Controls.Add(txt, 0, 1);
        root.Controls.Add(btnPanel, 0, 2);

        form.Controls.Add(root);
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        return form.ShowDialog(this) == DialogResult.OK ? txt.Text : null;
    }
}
