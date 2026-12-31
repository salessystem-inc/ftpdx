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
using Microsoft.Win32;

namespace FTPDX;

public class MainForm : Form
{
    private const string AppVersion = "v2.7.41";

    private readonly FtpTransferEngine _engine = new();
    private CancellationTokenSource? _transferCts;
    private CancellationTokenSource? _remoteMutationCts;
    private UiTheme _theme = ThemeManager.Light;
    private AppSettings _settings = new();
    private readonly ImageList _fileIcons;
    private readonly Icon? _appIcon;

    private string _currentLocalPath = "";
    private string _currentRemotePath = "/";
    private string _connectedHostLabel = "";
    private string _connectedBookmarkName = "";
    private readonly Dictionary<string, List<FailedTransferItem>> _failedItemsBySite = new(StringComparer.Ordinal);
    private string _lastConnectionState = "Disconnected";
    private FtpListItem[] _cachedRemoteItems = Array.Empty<FtpListItem>();
    private List<FtpBookmark> _bookmarks = new();
    private List<FailedTransferItem> _failedItems = new();
    private bool _isTransferring;
    private bool _isRecoveryOperationRunning;
    private CancellationTokenSource? _onDemandRecoveryCts;
    private bool _isRemoteMutationRunning;
    private bool _isLocalZipExtracting;
    private bool _remoteListValid;
    private string _remoteLoadedSessionId = "";
    private string _remoteLoadedPath = "";
    private bool _isConnecting;

    private bool IsRemoteViewBoundToActiveSession()
        => _engine.IsConfigured &&
           _remoteListValid &&
           !string.IsNullOrEmpty(_remoteLoadedSessionId) &&
           string.Equals(_remoteLoadedSessionId, _engine.ActiveSessionId, StringComparison.Ordinal);

    private void InvalidateRemoteView(bool resetPathInput = false)
    {
        Interlocked.Increment(ref _remoteLoadSeq);
        _remoteListValid = false;
        _remoteLoadedSessionId = "";
        _remoteLoadedPath = "";
        _cachedRemoteItems = Array.Empty<FtpListItem>();
        _lvRemote.Items.Clear();
        if (resetPathInput)
        {
            _currentRemotePath = "/";
            _txtRemotePath.Text = "/";
        }
        UpdateRemoteSummary();
    }
    private volatile bool _isScanning;
    private volatile bool _isPreviewScanning;
    private volatile bool _isBackingUp;
    private volatile bool _isProgressDisplayActive;
    private int _backupChecked, _backupSaved, _backupTotal;
    private string _backupCurrentPath = "";
    private bool _suppressEncryptionPortHint;
    private bool _suppressCheckSummary;
    private bool _suppressBookmarkEvents;
    private bool _suppressBackupEvents;
    private int _remoteLoadSeq;

    private readonly FileListSorter _localSorter = new() { SortColumn = 2, Order = SortOrder.Descending };
    private readonly FileListSorter _remoteSorter = new();
    private bool _suppressAutoCheckOnNextSelect;
    private bool _isApplyingAutoSelectionCheck;
    private readonly HashSet<string> _autoCheckedLocalPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _autoCheckedRemotePaths = new(StringComparer.Ordinal);

    // UI更新の間引き＆速度計測
    private readonly UiLogFlushLagTracker _logQueue = new();
    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 100 };
    private readonly Stopwatch _transferWatch = new();
    private int _progCompleted, _progSkipped, _progFailed, _progTotal, _scanFoundCount;
    private long _progBytes;
    private string _scanCurrentDir = "";

    // 上部メニューバー（太陽・月テーマ切替＆地球アイコン言語切替付き）
    private readonly MenuStrip _menuStrip = new() { ShowItemToolTips = true };
    private ToolStripMenuItem _miConn = null!;
    private ToolStripMenuItem _miConnConnect = null!;
    private ToolStripMenuItem _miConnDisconnect = null!;
    private ToolStripMenuItem _miConnSearchBm = null!;
    private ToolStripMenuItem _miConnSaveBm = null!;
    private ToolStripMenuItem _miConnDelBm = null!;
    private ToolStripMenuItem _miConnMigrate = null!;
    private ToolStripMenuItem _miConnImportIni = null!;
    private ToolStripMenuItem _miConnExportIni = null!;
    private ToolStripMenuItem _miConnSftpHosts = null!;
    private ToolStripMenuItem _miConnExit = null!;

    private ToolStripMenuItem _miCmd = null!;
    private ToolStripMenuItem _miCmdUpload = null!;
    private ToolStripMenuItem _miCmdDownload = null!;
    private ToolStripMenuItem _miCmdPreview = null!;
    private ToolStripMenuItem _miCmdCancel = null!;
    private ToolStripMenuItem _miCmdRetry = null!;
    private ToolStripMenuItem _miCmdMkdir = null!;
    private ToolStripMenuItem _miCmdConfirmOverwrite = null!;
    private ToolStripMenuItem _miCmdUploadBackup = null!;
    private ToolStripMenuItem _miCmdSelectBackupDir = null!;
    private ToolStripMenuItem _miCmdOpenBackupDir = null!;
    private ToolStripMenuItem _miCmdRemoteArchiveSettings = null!;
    private ToolStripMenuItem _miCmdOpenRemoteTrash = null!;
    private ToolStripMenuItem _miCmdPendingRecovery = null!;
    private ToolStripMenuItem _miCmdRunAutoRecovery = null!;
    private ToolStripMenuItem _miCmdResetAutoTurboCap = null!;
    private ToolStripMenuItem _miCmdExportPerfReport = null!;

    private ToolStripMenuItem _miView = null!;
    private ToolStripMenuItem _miViewRefreshAll = null!;
    private ToolStripMenuItem _miViewOpenExplorer = null!;
    private ToolStripMenuItem _miViewThemeLight = null!;
    private ToolStripMenuItem _miViewThemeDark = null!;
    private ToolStripMenuItem _miViewRunAtStartup = null!;
    private ToolStripMenuItem _miViewDetailedPerfLog = null!;
    private ToolStripMenuItem _miViewClearLog = null!;

    private ToolStripMenuItem _miHelp = null!;
    private ToolStripMenuItem _miHelpGuide = null!;
    private ToolStripMenuItem _miHelpAbout = null!;

    private ToolStripButton _tsbLightTheme = null!;
    private ToolStripButton _tsbDarkTheme = null!;
    private ToolStripDropDownButton _tsddLang = null!;

    // 1段目: 接続・ブックマークバー
    private Label _lblBookmark = null!;
    private readonly TextBox _txtBookmarkSearch = new() { Width = 148, Anchor = AnchorStyles.Left };
    private readonly ComboBox _cmbBookmarks = new()
    {
        DropDownStyle = ComboBoxStyle.DropDown,
        Width = 210,
        MaxDropDownItems = 20,
        AutoCompleteMode = AutoCompleteMode.Suggest,
        AutoCompleteSource = AutoCompleteSource.ListItems,
        Anchor = AnchorStyles.Left
    };
    private readonly Label _lblBookmarkCount = new() { Text = "", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(2, 4, 4, 4) };
    private readonly Button _btnSaveBookmark;
    private Label _lblHost = null!;
    private readonly TextBox _txtHost = new() { Width = 195, Anchor = AnchorStyles.Left };
    private Label _lblPort = null!;
    private readonly NumericUpDown _numPort = new() { Minimum = 1, Maximum = 65535, Value = 21, Width = 72, Anchor = AnchorStyles.Left };
    private Label _lblUser = null!;
    private readonly TextBox _txtUser = new() { Width = 115, Anchor = AnchorStyles.Left };
    private Label _lblPass = null!;
    private readonly TextBox _txtPass = new() { UseSystemPasswordChar = true, Width = 115, Anchor = AnchorStyles.Left };
    private readonly Button _btnTogglePass;
    private Label _lblEncryption = null!;
    private readonly ComboBox _cmbEncryption = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 178, Anchor = AnchorStyles.Left };
    private readonly CheckBox _chkAllowInvalidCert = new() { AutoSize = true, Checked = false, Anchor = AnchorStyles.Left };
    private readonly Button _btnConnect;
    private readonly Button _btnDisconnect;
    private readonly Label _lblConnBadge = new() { AutoSize = true, Anchor = AnchorStyles.Left };

    // v1.2.0: プロトコル専用オプションバー（FTP/FTPS時は非表示、SFTP/WebDAV/S3選択時のみ表示）
    private FlowLayoutPanel _protocolBar = null!;
    private Label _lblSftpKey = null!;
    private readonly TextBox _txtSftpKeyPath = new() { Width = 240, Anchor = AnchorStyles.Left };
    private readonly Button _btnSftpKeyBrowse;
    private readonly Button _btnSftpKeyClear;
    private readonly Button _btnSftpKnownHosts;
    private Label _lblWebDavBase = null!;
    private readonly TextBox _txtWebDavBasePath = new() { Text = "/", Width = 260, Anchor = AnchorStyles.Left };
    private bool _suppressExplicitAdvancedEvents;
    private readonly FtpTransferEngine.ConnectionUiExplicitState _connExplicitState = new();
    private Label _lblWebDavHint = null!;
    private Label _lblS3Bucket = null!;
    private readonly TextBox _txtS3Bucket = new() { Width = 155, Anchor = AnchorStyles.Left };
    private Label _lblS3Region = null!;
    private readonly ComboBox _cmbS3Region = new() { DropDownStyle = ComboBoxStyle.DropDown, Width = 135, Anchor = AnchorStyles.Left };
    private readonly CheckBox _chkS3ForcePathStyle = new() { AutoSize = true, Checked = false, Anchor = AnchorStyles.Left };
    private readonly CheckBox _chkS3UseHttp = new() { AutoSize = true, Checked = false, Anchor = AnchorStyles.Left };
    private Label _lblS3Token = null!;
    private readonly TextBox _txtS3SessionToken = new() { UseSystemPasswordChar = true, Width = 150, Anchor = AnchorStyles.Left };

    // 2段目: FFFTPライク転送・抽出コントロールバー
    private readonly Button _btnUpload;
    private readonly Button _btnDownload;
    private readonly Button _btnCancel;
    private readonly CheckBox _chkEnableFilter = new() { AutoSize = true, Checked = false, Anchor = AnchorStyles.Left };
    private readonly TextBox _txtFilterFolder = new() { Text = "", Width = 145, Anchor = AnchorStyles.Left };
    private Label _lblWorkers = null!;
    private readonly NumericUpDown _numWorkers = new() { Minimum = 1, Maximum = TransferConcurrencyPolicy.MaxWorkersFtpAndSftp, Value = TransferConcurrencyPolicy.DefaultWorkers, Width = 64, Anchor = AnchorStyles.Left };
    private readonly CheckBox _chkAutoTurbo = new() { AutoSize = true, Checked = true };
    private readonly CheckBox _chkAutoCompression = new() { AutoSize = true, Checked = true };
    private readonly CheckBox _chkAutoPipeline = new() { AutoSize = true, Checked = true };
    private readonly CheckBox _chkAutoCommand2 = new() { AutoSize = true, Checked = true };
    private readonly CheckBox _chkAutoRecoveryStrict = new() { AutoSize = true, Checked = false };
    private int _lastConfirmedWorkers = TransferConcurrencyPolicy.DefaultWorkers;
    private bool _suppressWorkersWarn = false;
    private readonly CheckBox _chkSkipSameSize = new() { AutoSize = true, Checked = true, Anchor = AnchorStyles.Left };
    private readonly CheckBox _chkConfirmBeforeUpload = new() { AutoSize = true, Checked = true, Anchor = AnchorStyles.Left };
    private readonly Button _btnPreview;
    private readonly CheckBox _chkUploadBackup = new() { AutoSize = true, Checked = false, Anchor = AnchorStyles.Left };
    private readonly TextBox _txtUploadBackupDir = new() { Text = "", Width = 190, Anchor = AnchorStyles.Left };
    private readonly Button _btnUploadBackupBrowse;
    private readonly Button _btnUploadBackupOpen;
    private Label _lblRemoteArchive = null!;
    private readonly ComboBox _cmbRemoteArchiveMode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 158, Anchor = AnchorStyles.Left };
    private readonly TextBox _txtRemoteArchiveTrashDir = new() { Text = FtpTransferEngine.DefaultRemoteArchiveTrashDir, Width = 128, Anchor = AnchorStyles.Left };
    private readonly Button _btnRemoteArchiveSettings;
    private readonly Button _btnOpenRemoteTrash;

    // 左ペイン（ローカル）
    private readonly Label _lblLocalTitle = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private Label _lblLocalSub = null!;
    private readonly TextBox _txtLocalPath = new() { Anchor = AnchorStyles.Left | AnchorStyles.Right, AllowDrop = true };
    private readonly Button _btnLocalUp;
    private readonly Button _btnLocalBrowse;
    private readonly Button _btnLocalRefresh;
    private readonly Button _btnLocalSelectAll;
    private readonly Button _btnLocalClearSelection;
    private bool _isAdjustingColumns;
    private int _lastLocalClientWidth;
    private int _lastRemoteClientWidth;
    private readonly Label _lblLocalSummary = new() { AutoSize = true, Margin = new Padding(4, 3, 4, 3) };
    private readonly BufferedListView _lvLocal = new()
    {
        View = View.Details,
        CheckBoxes = true,
        FullRowSelect = true,
        HideSelection = false,
        ShowItemToolTips = true,
        Dock = DockStyle.Fill,
        AllowDrop = true,
        BorderStyle = BorderStyle.FixedSingle
    };

    // 右ペイン（リモート）
    private readonly Label _lblRemoteTitle = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private Label _lblRemoteSub = null!;
    private readonly TextBox _txtRemotePath = new() { Text = "/", Anchor = AnchorStyles.Left | AnchorStyles.Right };
    private readonly TextBox _txtLocalSearch = new() { Width = 140, Anchor = AnchorStyles.Left };
    private readonly Button _btnLocalSearchClear;
    private readonly TextBox _txtRemoteSearch = new() { Width = 140, Anchor = AnchorStyles.Left };
    private readonly Button _btnRemoteSearchClear;
    private readonly CheckBox _chkDiffHighlight = new() { AutoSize = true };
    private readonly ComboBox _cmbDiffFilter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 115 };
    private readonly CheckBox _chkSyncBrowse = new() { AutoSize = true };
    private readonly CheckBox _chkShowHidden = new() { AutoSize = true };
    private readonly Button _btnSiteProtection;
    private FlowLayoutPanel _diffLegendBar = null!;
    private Label _lblDiffLegend = null!;
    private Panel _remoteAccentStripe = null!;
    private Panel _remoteBannerPanel = null!;
    private ToolStripMenuItem _miConnSiteProtection = null!;
    private ToolStripMenuItem _miViewDiffToggle = null!;
    private ToolStripMenuItem _miViewSyncBrowse = null!;
    private ToolStripMenuItem _miViewShowHidden = null!;

    private sealed record LocalEntryCacheItem(string Name, string FullPath, bool IsDirectory, long Size, DateTime ModifiedLocal, DateTime ModifiedUtc, bool IsHidden);
    private List<LocalEntryCacheItem> _cachedLocalItems = new();
    private readonly HashSet<string> _checkedLocalPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _checkedRemotePaths = new(StringComparer.Ordinal);
    private DirectoryDiffResult _currentDiffResult = DirectoryDiffResult.Empty;
    private int _diffSeq = 0;
    private bool _suppressDiffEvents = false;
    private bool _suppressSyncNavigation = false;
    private bool _suppressSyncToggleEvent = false;
    private bool _syncOutOfSync = false;
    private string _syncLocalRoot = "";
    private string _syncRemoteRoot = "";
    private ServerEnvironmentKind _editEnv = ServerEnvironmentKind.Unset;
    private string _editAccentColorHex = "";
    private ServerProtectionLevel _editProtectionLevel = ServerProtectionLevel.Normal;
    private bool _editRequireBackupOnOverwrite = false;
    private UploadTransferMode _editUploadTransferMode = UploadTransferMode.StandardSafe;
    private bool _editEnableSyncBrowsing = false;
    private WorkspaceBoundaryMode _editLocalWorkspaceMode = WorkspaceBoundaryMode.Unrestricted;
    private List<string> _editAllowedLocalWorkspaceDirs = new();
    private WorkspaceBoundaryMode _editRemoteWorkspaceMode = WorkspaceBoundaryMode.Unrestricted;
    private string _editRemoteWorkspaceRoot = "";
    private FilenameCaseSensitivityMode _editFilenameCaseSensitivity = FilenameCaseSensitivityMode.Auto;
    private bool _hasUnsavedSiteProtectionChanges = false;

    private readonly Button _btnBookmarkManage;
    private readonly ContextMenuStrip _bmManageMenu = new();
    private ToolStripMenuItem _miBmManageDelete = null!;
    private ToolStripMenuItem _miBmManageImport = null!;
    private ToolStripMenuItem _miBmManageExport = null!;
    private readonly Label _lblSecurityFlags = new() { AutoSize = true, Margin = new Padding(6, 5, 4, 4) };
    private Panel _sessionStripHost = null!;
    private Panel _sessionStripAccent = null!;
    private TableLayoutPanel _sessionStripPanel = null!;
    private Label _lblSessionStripDot = null!;
    private Label _lblSessionStripMain = null!;
    private Button _btnSessionPendingRecovery = null!;
    private TableLayoutPanel _statusRow = null!;
    private PendingRecoveryBadgeState _cachedPendingRecoveryState = new(PendingRecoveryCheckStatus.Unknown, 0);
    private int _pendingRecoveryCheckSeq = 0;
    private readonly Button _btnTransferSettingsToggle;
    private Label _lblTransferSummary = null!;
    private FlowLayoutPanel _transferSettingsPanel = null!;
    private readonly Button _btnDiffLegendToggle;
    private Label _lblDiffCompactSummary = null!;
    private readonly Button _btnToggleBottomLog;
    private readonly Button _btnFailedAlertBadge;
    private ToolStripMenuItem _miViewTransferSettings = null!;
    private ToolStripMenuItem _miViewBottomLog = null!;
    private bool _isBottomLogCollapsed = false;
    private bool _suppressBottomSplitterTracking = false;
    private int _savedBottomPanelHeight = AppSettings.DefaultBottomPanelHeight;
    private readonly Button _btnRemoteUp;
    private readonly Button _btnRemoteRefresh;
    private readonly Button _btnRemoteNewDir;
    private readonly Button _btnRemoteSelectAll;
    private readonly Button _btnRemoteClearSelection;
    private readonly Label _lblRemoteSummary = new() { AutoSize = true, Margin = new Padding(4, 3, 4, 3) };
    private readonly BufferedListView _lvRemote = new()
    {
        View = View.Details,
        CheckBoxes = true,
        FullRowSelect = true,
        HideSelection = false,
        ShowItemToolTips = true,
        Dock = DockStyle.Fill,
        AllowDrop = true,
        BorderStyle = BorderStyle.FixedSingle
    };

    // コンテキストメニュー項目（動的言語切替用）
    private ToolStripMenuItem _ctxLocalUpload = null!;
    private ToolStripMenuItem _ctxLocalClearSelection = null!;
    private ToolStripMenuItem _ctxLocalExtractZip = null!;
    private ToolStripMenuItem _ctxLocalDelete = null!;
    private ToolStripMenuItem _ctxLocalExplorer = null!;
    private ToolStripMenuItem _ctxLocalMkdir = null!;
    private ToolStripMenuItem _ctxLocalRefresh = null!;
    private ToolStripMenuItem _ctxRemoteDownload = null!;
    private ToolStripMenuItem _ctxRemoteClearSelection = null!;
    private ToolStripMenuItem _ctxRemoteMkdir = null!;
    private ToolStripMenuItem _ctxRemoteRename = null!;
    private ToolStripMenuItem _ctxRemoteChmod = null!;
    private ToolStripMenuItem _ctxRemoteDelete = null!;
    private ToolStripMenuItem _ctxRemoteCopyPath = null!;
    private ToolStripMenuItem _ctxRemoteRefresh = null!;

    // 下部（進捗＋タブ：ログ / 失敗リスト＋ステータスバー）
    private readonly ProgressBar _progressBar = new() { Dock = DockStyle.Top, Height = 12, Style = ProgressBarStyle.Continuous };
    private readonly Label _lblStatus = new() { AutoSize = true, Margin = new Padding(6, 4, 6, 4) };
    private readonly TabControl _bottomTabs = new() { Dock = DockStyle.Fill, Padding = new Point(14, 6) };
    private readonly TabPage _tabLog = new();
    private readonly TabPage _tabFailed = new();
    private readonly TextBox _txtLog = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Font = new Font("Consolas", 9f), BorderStyle = BorderStyle.None };
    private readonly BufferedListView _lvFailed = new() { View = View.Details, FullRowSelect = true, ShowItemToolTips = true, Dock = DockStyle.Fill, BorderStyle = BorderStyle.None };
    private int _lastFailedClientWidth = -1;
    private bool _failedColumnsManuallyResized = false;
    private readonly Button _btnRetryFailed;
    private readonly Button _btnClearLog;

    private readonly StatusStrip _statusStrip = new() { SizingGrip = true };
    private readonly ToolStripStatusLabel _sslConn = new("") { Spring = false };
    private readonly ToolStripStatusLabel _sslHost = new("") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripStatusLabel _sslHint = new("") { Spring = false };

    private Panel _localPane = null!;
    private Panel _remotePane = null!;
    private const string InternalLocalDragFormat = "FTPDX_InternalLocalDrag";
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

    private static string T(string key) => LocalizationManager.T(key);
    private static string T(string key, params object[] args) => LocalizationManager.T(key, args);

    public MainForm()
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Meiryo UI", 9f);

        _settings = AppSettingsManager.Load();
        LocalizationManager.ReloadLanguages();
        LocalizationManager.SetLanguage(_settings.LanguageCode);
        _theme = _settings.ThemeName == "Dark" ? ThemeManager.Dark : ThemeManager.Light;
        _fileIcons = ThemeManager.CreateFileIcons();
        _appIcon = LoadEmbeddedAppIcon();
        if (_appIcon != null) Icon = _appIcon;

        // DPI・フォントに完全追従する AutoSize ボタン群を初期化（文字切れを構造的に防止）
        _btnSaveBookmark = CreateButton(T("bar.save"));
        _btnTogglePass = CreateButton(T("bar.pass_show"));
        _btnConnect = CreateButton(T("bar.connect"), bold: true);
        _btnDisconnect = CreateButton(T("bar.disconnect"));
        _btnDisconnect.Enabled = false;
        _btnSftpKeyBrowse = CreateButton(T("proto.sftp_key_browse"), padH: 7);
        _btnSftpKeyClear = CreateButton(T("proto.sftp_key_clear"), padH: 7);
        _btnSftpKnownHosts = CreateButton(T("proto.sftp_known_hosts"), padH: 7);
        _cmbS3Region.Items.AddRange(new object[]
        {
            "ap-northeast-1",
            "ap-northeast-3",
            "us-east-1",
            "us-west-2",
            "eu-west-1",
            "ap-southeast-1",
            "auto"
        });
        _cmbS3Region.Text = "ap-northeast-1";

        _btnUpload = CreateButton(T("action.upload"), bold: true, padH: 12);
        _btnUpload.Enabled = false;
        _btnDownload = CreateButton(T("action.download"), bold: true, padH: 12);
        _btnDownload.Enabled = false;
        _btnCancel = CreateButton(T("action.cancel"), bold: true, padH: 10);
        _btnCancel.Enabled = false;
        _btnPreview = CreateButton(T("action.preview"), bold: true, padH: 10);
        _btnPreview.Enabled = false;
        _btnUploadBackupBrowse = CreateButton(T("action.backup_browse"), padH: 7);
        _btnUploadBackupOpen = CreateButton(T("action.backup_open"), padH: 7);
        _btnRemoteArchiveSettings = CreateButton(T("action.remote_archive_settings"), padH: 7);
        _btnOpenRemoteTrash = CreateButton(T("action.remote_archive_open_trash"), padH: 7);

        _btnLocalUp = CreateButton(T("pane.up"), padH: 7);
        _btnLocalBrowse = CreateButton(T("pane.browse"), padH: 7);
        _btnLocalRefresh = CreateButton(T("pane.refresh"), padH: 7);
        _btnLocalSelectAll = CreateButton(T("pane.select_all"), padH: 7);
        _btnLocalClearSelection = CreateButton(T("pane.clear_selection"), padH: 7);

        _btnRemoteUp = CreateButton(T("pane.up"), padH: 7);
        _btnRemoteRefresh = CreateButton(T("pane.refresh"), padH: 7);
        _btnRemoteNewDir = CreateButton(T("pane.new_folder"), padH: 7);
        _btnRemoteSelectAll = CreateButton(T("pane.select_all"), padH: 7);
        _btnRemoteClearSelection = CreateButton(T("pane.clear_selection"), padH: 7);

        _btnLocalSearchClear = CreateButton("×", padH: 5);
        _btnRemoteSearchClear = CreateButton("×", padH: 5);
        _btnSiteProtection = CreateButton(T("action.site_protection"), padH: 7);
        _btnBookmarkManage = CreateButton(T("ui.bm_manage"), padH: 8);
        _btnTransferSettingsToggle = CreateButton(T("ui.transfer_settings_show"), padH: 8);
        _btnDiffLegendToggle = CreateButton(T("ui.legend_toggle_show"), padH: 7);
        _btnToggleBottomLog = CreateButton(T("ui.log_toggle_hide"), padH: 7);
        _btnFailedAlertBadge = CreateButton("", bold: true, padH: 7);
        _btnFailedAlertBadge.Visible = false;
        _chkDiffHighlight.Checked = _settings.EnableDiffHighlight;
        _chkShowHidden.Checked = _settings.ShowHiddenFiles;
        _isBottomLogCollapsed = _settings.CollapseBottomLogPanel;
        _savedBottomPanelHeight = AppSettings.NormalizeBottomPanelHeight(_settings.BottomPanelHeight);
        _btnRetryFailed = CreateButton(T("btn.retry_failed"), bold: true, padH: 10);
        _btnRetryFailed.Enabled = false;
        _btnClearLog = CreateButton(T("btn.clear_log"), padH: 8);

        _lblConnBadge.Font = new Font(Font, FontStyle.Bold);
        _lblLocalTitle.Font = new Font(Font, FontStyle.Bold);
        _lblRemoteTitle.Font = new Font(Font, FontStyle.Bold);

        string defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "FTPDX_Downloads");
        _currentLocalPath = !string.IsNullOrWhiteSpace(_settings.LastLocalDir) && Directory.Exists(_settings.LastLocalDir)
            ? _settings.LastLocalDir
            : defaultDir;
        try { Directory.CreateDirectory(_currentLocalPath); }
        catch { _currentLocalPath = Environment.GetFolderPath(Environment.SpecialFolder.Desktop); }

        Size = new Size(Math.Clamp(_settings.WindowWidth, 1020, 2400), Math.Clamp(_settings.WindowHeight, 660, 1400));
        MinimumSize = new Size(1000, 650);
        KeyPreview = true;

        _chkEnableFilter.Checked = _settings.EnableFolderFilter;
        _txtFilterFolder.Text = _settings.LastFilterFolders;
        _suppressWorkersWarn = true;
        try
        {
            _chkAutoTurbo.Checked = _settings.EnableAutoTurboConcurrency;
            _chkAutoCompression.Checked = _settings.EnableAutoCompression;
            _engine.EnableAutoCompression = _settings.EnableAutoCompression;
            _chkAutoPipeline.Checked = _settings.EnableAutoPipeline;
            _chkAutoCommand2.Checked = _settings.EnableAutoCommand2;
            _chkAutoRecoveryStrict.Checked = _settings.AutoRecoveryMode == AutoRecoveryMode.Strict;
            _engine.ApplyTransferSettings(_settings);
            int initMax = TransferConcurrencyPolicy.GetMaxWorkersForProtocol(GetSelectedEncryptionOption());
            _numWorkers.Maximum = initMax;
            _numWorkers.Value = Math.Clamp(_settings.DefaultWorkers, 1, initMax);
            _lastConfirmedWorkers = (int)_numWorkers.Value;
            _numWorkers.Enabled = !_chkAutoTurbo.Checked;
        }
        finally { _suppressWorkersWarn = false; }
        _chkSkipSameSize.Checked = _settings.SkipSameSize;
        _chkConfirmBeforeUpload.Checked = _settings.ConfirmBeforeUpload;
        _chkUploadBackup.Checked = _settings.EnableUploadBackup;
        _txtUploadBackupDir.Text = _settings.UploadBackupDir;
        _txtRemoteArchiveTrashDir.Text = string.IsNullOrWhiteSpace(_settings.RemoteArchiveTrashDir)
            ? FtpTransferEngine.DefaultRemoteArchiveTrashDir
            : _settings.RemoteArchiveTrashDir;

        _lvLocal.SmallImageList = _fileIcons;
        _lvRemote.SmallImageList = _fileIcons;

        BuildMenuBar();
        BuildLayout();
        BuildContextMenus();
        BindEvents();
        LoadBookmarks();
        ApplyLanguage(initialLoad: true);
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

    private int ScaleDpi(int px96)
        => (int)Math.Ceiling(px96 * Math.Max(1.0f, DeviceDpi / 96.0f));

    private Button CreateDialogButton(string text, bool bold = false, int padH = 14)
    {
        var btn = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(ScaleDpi(88), ScaleDpi(32)),
            Padding = new Padding(ScaleDpi(padH), ScaleDpi(4), ScaleDpi(padH), ScaleDpi(4)),
            Margin = new Padding(ScaleDpi(8), ScaleDpi(2), 0, ScaleDpi(2))
        };
        if (bold) btn.Font = new Font(Font, FontStyle.Bold);
        return btn;
    }

    private FlowLayoutPanel CreateDialogButtonPanel(Padding? padding = null, Color? backColor = null)
        => new()
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Padding = padding ?? new Padding(0, ScaleDpi(10), 0, ScaleDpi(2)),
            BackColor = backColor ?? _theme.BgWindow
        };

    /// <summary>
    /// v2.7.41 (P2-03): 全 WinForms ポップアップを現在モニターの作業領域・DPI・ウィンドウ枠内へ安全クランプし、
    /// 小画面や高 DPI モニターへの移動時にも縮小・再中央配置で画面外見切れを防止する共通ヘルパー。
    /// </summary>
    internal static void ApplyResponsiveDialogBoundsCore(
        Form dlg,
        Rectangle workingArea,
        int desiredClientW,
        int desiredClientH,
        int minClientW,
        int minClientH,
        int marginPx = 24,
        bool allowShrinkToFit = true)
    {
        int ncW = dlg.IsHandleCreated ? Math.Max(0, dlg.Width - dlg.ClientSize.Width) : 16;
        int ncH = dlg.IsHandleCreated ? Math.Max(0, dlg.Height - dlg.ClientSize.Height) : 39;
        var b = DialogLayoutPolicy.ComputeWinFormsClampedBounds(
            desiredClientW, desiredClientH, minClientW, minClientH,
            workingArea.Width, workingArea.Height,
            nonClientWidth: ncW, nonClientHeight: ncH, marginPx: marginPx);

        dlg.MaximumSize = new Size(b.MaxOuterWidth, b.MaxOuterHeight);
        dlg.MinimumSize = new Size(b.MinOuterWidth, b.MinOuterHeight);
        if (!dlg.IsHandleCreated)
        {
            dlg.ClientSize = new Size(b.ClientWidth, b.ClientHeight);
        }
        else if (allowShrinkToFit)
        {
            int nextW = Math.Clamp(dlg.ClientSize.Width, Math.Max(160, b.MinOuterWidth - ncW), Math.Max(160, b.MaxOuterWidth - ncW));
            int nextH = Math.Clamp(dlg.ClientSize.Height, Math.Max(100, b.MinOuterHeight - ncH), Math.Max(100, b.MaxOuterHeight - ncH));
            if (nextW != dlg.ClientSize.Width || nextH != dlg.ClientSize.Height)
            {
                dlg.ClientSize = new Size(nextW, nextH);
            }
        }
        if (allowShrinkToFit &&
            (dlg.Right > workingArea.Right || dlg.Bottom > workingArea.Bottom || dlg.Left < workingArea.Left || dlg.Top < workingArea.Top))
        {
            int x = Math.Clamp(dlg.Left, workingArea.Left, Math.Max(workingArea.Left, workingArea.Right - dlg.Width));
            int y = Math.Clamp(dlg.Top, workingArea.Top, Math.Max(workingArea.Top, workingArea.Bottom - dlg.Height));
            dlg.Location = new Point(x, y);
        }
    }

    private static int ScaleForDpi(int px96, float dpi)
        => (int)Math.Ceiling(px96 * Math.Max(1.0f, dpi / 96.0f));

    /// <summary>
    /// v2.7.41 (P2-02): 初回表示・DPI 変更・同一 DPI の別解像度モニター移動 (LocationChanged)・
    /// 解像度／タスクバー領域変更 (DisplaySettingsChanged) を共通検知し、所属モニターや作業領域が
    /// 変化したときのみ再帰ガード付きで安全に再クランプ・位置補正するテスト可能コア。
    /// </summary>
    internal static void AttachMonitorWorkAreaTrackingCore(
        Form dlg,
        Func<Rectangle> getWorkingArea,
        Func<float> getDpi,
        int desiredClientW96,
        int desiredClientH96,
        int minClientW96,
        int minClientH96,
        Action? onReclamped = null)
    {
        Rectangle initWa = getWorkingArea();
        float initDpi = Math.Max(96f, getDpi());
        ApplyResponsiveDialogBoundsCore(
            dlg, initWa,
            ScaleForDpi(desiredClientW96, initDpi), ScaleForDpi(desiredClientH96, initDpi),
            ScaleForDpi(minClientW96, initDpi), ScaleForDpi(minClientH96, initDpi),
            marginPx: ScaleForDpi(24, initDpi), allowShrinkToFit: false);

        DialogMonitorSignature? lastSig = new DialogMonitorSignature(
            initWa.Left, initWa.Top, initWa.Width, initWa.Height, (int)Math.Round(initDpi / 96.0f * 100.0f));
        bool isClamping = false;

        void ReclampIfChanged(bool force)
        {
            if (dlg.IsDisposed || isClamping) return;
            Rectangle curWa = getWorkingArea();
            float curDpi = Math.Max(96f, getDpi());
            var curSig = new DialogMonitorSignature(
                curWa.Left, curWa.Top, curWa.Width, curWa.Height, (int)Math.Round(curDpi / 96.0f * 100.0f));
            if (!force && !DialogLayoutPolicy.HasMonitorOrWorkAreaChanged(lastSig, curSig))
            {
                return;
            }
            isClamping = true;
            try
            {
                lastSig = curSig;
                ApplyResponsiveDialogBoundsCore(
                    dlg, curWa,
                    ScaleForDpi(desiredClientW96, curDpi), ScaleForDpi(desiredClientH96, curDpi),
                    ScaleForDpi(minClientW96, curDpi), ScaleForDpi(minClientH96, curDpi),
                    marginPx: ScaleForDpi(24, curDpi), allowShrinkToFit: true);
                onReclamped?.Invoke();
            }
            finally
            {
                isClamping = false;
            }
        }

        void OnDisplayChanged(object? sender, EventArgs e)
        {
            if (dlg.IsDisposed) return;
            try
            {
                if (dlg.IsHandleCreated && dlg.InvokeRequired)
                    dlg.BeginInvoke((Action)(() => ReclampIfChanged(force: true)));
                else
                    ReclampIfChanged(force: true);
            }
            catch { }
        }

        dlg.Shown += (_, _) => ReclampIfChanged(force: true);
        dlg.DpiChanged += (_, _) => ReclampIfChanged(force: true);
        dlg.LocationChanged += (_, _) => ReclampIfChanged(force: false);
        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        void UnhookDisplay(object? s, EventArgs e) => SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        dlg.FormClosed += UnhookDisplay;
        dlg.Disposed += UnhookDisplay;
    }

    private void ApplyResponsiveDialogBounds(Form dlg, int desiredClientW96, int desiredClientH96, int minClientW96, int minClientH96)
    {
        AttachMonitorWorkAreaTrackingCore(
            dlg,
            getWorkingArea: () => (Screen.FromControl(dlg.IsHandleCreated ? dlg : this) ?? Screen.PrimaryScreen)?.WorkingArea ?? new Rectangle(0, 0, 1280, 720),
            getDpi: () => dlg.IsHandleCreated && dlg.DeviceDpi > 0 ? dlg.DeviceDpi : DeviceDpi,
            desiredClientW96: desiredClientW96,
            desiredClientH96: desiredClientH96,
            minClientW96: minClientW96,
            minClientH96: minClientH96);
    }

    /// <summary>
    /// v2.7.41 / v2.7.41 (P2-03 / P2-05): WinForms の CheckBox / RadioButton に対して
    /// 親の利用可能幅 (maxWidth) を超える最小幅を強制せず、実測折り返し高さで複数行表示を適用する。
    /// </summary>
    internal static void ApplyWrappingSizeToCheckableControl(ButtonBase ctrl, int maxWidth, float dpi = 96f)
    {
        if (ctrl.IsDisposed) return;
        float scale = Math.Max(1.0f, dpi / 96.0f);
        int safeMaxW = Math.Max(48, maxWidth);
        int glyphAndPadW = (int)Math.Ceiling(26 * scale) + ctrl.Padding.Horizontal;
        int textMaxW = Math.Max(24, safeMaxW - glyphAndPadW);
        var measured = TextRenderer.MeasureText(
            ctrl.Text ?? "",
            ctrl.Font,
            new Size(textMaxW, int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl);
        int minLineH = (int)Math.Ceiling(22 * scale);
        int targetH = Math.Max(minLineH, measured.Height + (int)Math.Ceiling(6 * scale) + ctrl.Padding.Vertical);

        if (ctrl is CheckBox chk)
        {
            chk.CheckAlign = ContentAlignment.TopLeft;
            chk.TextAlign = ContentAlignment.TopLeft;
        }
        else if (ctrl is RadioButton rb)
        {
            rb.CheckAlign = ContentAlignment.TopLeft;
            rb.TextAlign = ContentAlignment.TopLeft;
        }
        ctrl.AutoSize = false;
        ctrl.MaximumSize = new Size(safeMaxW, 0);
        ctrl.Size = new Size(safeMaxW, targetH);
    }

    /// <summary>
    /// v2.7.41 (P2-03): 狭幅時でもフッター内ボタンが親幅をはみ出さず折り返し・全文表示できるよう、
    /// ダイアログ自身の DPI と実利用可能幅に合わせてボタンの最小／最大幅を動的クランプする。
    /// </summary>
    internal static void ClampFooterButtonsToPanelWidth(FlowLayoutPanel footer, float dpi = 96f)
    {
        if (footer.IsDisposed) return;
        int availW = footer.ClientSize.Width > 0 ? footer.ClientSize.Width - footer.Padding.Horizontal : 0;
        if (availW <= 0) return;
        int stdMinW = ScaleForDpi(88, dpi);
        int stdMinH = ScaleForDpi(32, dpi);
        foreach (Control c in footer.Controls)
        {
            if (c is not Button btn || btn.IsDisposed) continue;
            int maxBtnW = Math.Max(48, availW - btn.Margin.Horizontal);
            btn.MinimumSize = new Size(Math.Min(stdMinW, maxBtnW), stdMinH);
            btn.MaximumSize = new Size(maxBtnW, 0);
        }
    }

    /// <summary>
    /// v2.7.41 (P2-02): 復旧保留確認画面の通常 3 領域表示と極小画面向けコンパクトタブ切替表示を
    /// 同一コントロールインスタンスのまま無損失で切り替えるテスト可能コア。
    /// </summary>
    internal static bool ApplyPendingRecoveryLayoutCore(
        Form form,
        Panel descHost,
        Label lblDesc,
        TabPage tabPending,
        Control lvEntries,
        Label lblCandTitle,
        Control lvCandidates,
        TextBox txtDetail,
        TabControl compactSubTabs,
        TabPage compactEntriesTab,
        TabPage compactCandTab,
        TabPage compactDetailTab,
        FlowLayoutPanel btnBar,
        bool currentlyCompact,
        float dpi)
    {
        float effDpi = dpi > 0 ? dpi : 96f;
        double scale = Math.Max(1.0, effDpi / 96.0);

        // 上部説明欄の折り返し幅と最大高さを画面高さに応じてクランプ (長文でもスクロール閲覧可能)
        int descAvailW = Math.Max(100, form.ClientSize.Width - form.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - ScaleForDpi(12, effDpi));
        lblDesc.MaximumSize = new Size(descAvailW, 0);
        int prefDescH = lblDesc.GetPreferredSize(new Size(descAvailW, 0)).Height + ScaleForDpi(8, effDpi);
        int maxDescH = form.ClientSize.Height < ScaleForDpi(380, effDpi)
            ? ScaleForDpi(44, effDpi)
            : ScaleForDpi(68, effDpi);
        int targetDescH = Math.Clamp(prefDescH, ScaleForDpi(24, effDpi), Math.Max(ScaleForDpi(28, effDpi), maxDescH));
        if (descHost.Height != targetDescH)
        {
            descHost.Height = targetDescH;
        }

        ClampFooterButtonsToPanelWidth(btnBar, effDpi);
        form.PerformLayout();

        int availH = tabPending.ClientSize.Height - tabPending.Padding.Vertical;
        if (availH <= 0) return currentlyCompact;
        int candHdrH = lblCandTitle.Height > 0 ? lblCandTitle.Height : ScaleForDpi(24, effDpi);
        var plan = RecoveryAndDetailLayoutHelper.ComputeRecoveryPaneLayout(availH, candHdrH, scale);

        if (plan.UseCompactTabbedMode)
        {
            if (!currentlyCompact)
            {
                tabPending.SuspendLayout();
                compactSubTabs.SuspendLayout();
                try
                {
                    tabPending.Controls.Clear();
                    compactEntriesTab.Controls.Clear();
                    compactCandTab.Controls.Clear();
                    compactDetailTab.Controls.Clear();

                    lvEntries.Dock = DockStyle.Fill;
                    compactEntriesTab.Controls.Add(lvEntries);

                    lblCandTitle.Dock = DockStyle.Top;
                    lvCandidates.Dock = DockStyle.Fill;
                    compactCandTab.Controls.Add(lvCandidates);
                    compactCandTab.Controls.Add(lblCandTitle);

                    txtDetail.Dock = DockStyle.Fill;
                    compactDetailTab.Controls.Add(txtDetail);

                    compactSubTabs.Dock = DockStyle.Fill;
                    tabPending.Controls.Add(compactSubTabs);
                }
                finally
                {
                    compactSubTabs.ResumeLayout(performLayout: true);
                    tabPending.ResumeLayout(performLayout: true);
                }
            }
            return true;
        }

        if (currentlyCompact)
        {
            tabPending.SuspendLayout();
            compactSubTabs.SuspendLayout();
            try
            {
                compactEntriesTab.Controls.Clear();
                compactCandTab.Controls.Clear();
                compactDetailTab.Controls.Clear();
                tabPending.Controls.Clear();

                lvEntries.Dock = DockStyle.Fill;
                lblCandTitle.Dock = DockStyle.Bottom;
                lvCandidates.Dock = DockStyle.Bottom;
                txtDetail.Dock = DockStyle.Bottom;

                tabPending.Controls.Add(lvEntries);
                tabPending.Controls.Add(lblCandTitle);
                tabPending.Controls.Add(lvCandidates);
                tabPending.Controls.Add(txtDetail);
            }
            finally
            {
                compactSubTabs.ResumeLayout(performLayout: true);
                tabPending.ResumeLayout(performLayout: true);
            }
        }

        if (lvCandidates.Height != plan.CandidatesHeight) lvCandidates.Height = plan.CandidatesHeight;
        if (txtDetail.Height != plan.DetailHeight) txtDetail.Height = plan.DetailHeight;
        tabPending.PerformLayout();
        return false;
    }

    private void AttachDialogWrapTracking(Form dlg, Control bodyHost, params Control[] wrapTargets)
    {
        bool syncing = false;
        void Sync()
        {
            if (dlg.IsDisposed || syncing) return;
            syncing = true;
            try
            {
                float curDpi = dlg.IsHandleCreated && dlg.DeviceDpi > 0 ? dlg.DeviceDpi : DeviceDpi;
                int availW = bodyHost.ClientSize.Width > 0
                    ? bodyHost.ClientSize.Width
                    : Math.Max(80, dlg.ClientSize.Width - dlg.Padding.Horizontal);
                int scrollAllow = bodyHost is ScrollableControl { AutoScroll: true }
                    ? SystemInformation.VerticalScrollBarWidth + ScaleForDpi(8, curDpi)
                    : ScaleForDpi(8, curDpi);
                int maxW = Math.Max(60, availW - scrollAllow);
                maxW = Math.Min(maxW, Math.Max(60, availW));
                foreach (var c in wrapTargets)
                {
                    if (c.IsDisposed) continue;
                    if (c is CheckBox or RadioButton)
                    {
                        ApplyWrappingSizeToCheckableControl((ButtonBase)c, maxW, curDpi);
                    }
                    else
                    {
                        c.MaximumSize = new Size(maxW, 0);
                    }
                }
                foreach (Control topChild in dlg.Controls)
                {
                    if (topChild is FlowLayoutPanel flp && flp.Dock == DockStyle.Bottom)
                    {
                        ClampFooterButtonsToPanelWidth(flp, curDpi);
                    }
                }
            }
            finally
            {
                syncing = false;
            }
        }
        dlg.Shown += (_, _) => Sync();
        dlg.SizeChanged += (_, _) => Sync();
        dlg.DpiChanged += (_, _) => Sync();
        bodyHost.SizeChanged += (_, _) => Sync();
        Sync();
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
        _miConn = new ToolStripMenuItem();
        _miConnConnect = new ToolStripMenuItem("", null, async (_, _) => await ConnectAsync());
        _miConnDisconnect = new ToolStripMenuItem("", null, async (_, _) => await DisconnectAsync());
        _miConnSearchBm = new ToolStripMenuItem("", null, (_, _) => FocusBookmarkSearch());
        _miConnSaveBm = new ToolStripMenuItem("", null, (_, _) => SaveCurrentBookmark());
        _miConnDelBm = new ToolStripMenuItem("", null, (_, _) => DeleteSelectedBookmark());
        _miConnSiteProtection = new ToolStripMenuItem("", null, (_, _) => ShowSiteProtectionDialog());
        _miConnMigrate = new ToolStripMenuItem();
        _miConnImportIni = new ToolStripMenuItem("", null, (_, _) => ImportFromIniWorkflow());
        _miConnExportIni = new ToolStripMenuItem("", null, (_, _) => ExportToIniWorkflow());
        _miConnMigrate.DropDownItems.AddRange(new ToolStripItem[] { _miConnImportIni, _miConnExportIni });
        _miConnSftpHosts = new ToolStripMenuItem("", null, (_, _) => ShowSftpKnownHostsDialog());
        _miConnExit = new ToolStripMenuItem("", null, (_, _) => Close());

        _miConn.DropDownItems.AddRange(new ToolStripItem[]
        {
            _miConnConnect, _miConnDisconnect,
            new ToolStripSeparator(),
            _miConnSearchBm, _miConnSaveBm, _miConnDelBm, _miConnSiteProtection,
            new ToolStripSeparator(),
            _miConnMigrate,
            _miConnSftpHosts,
            new ToolStripSeparator(),
            _miConnExit
        });

        _miCmd = new ToolStripMenuItem();
        _miCmdUpload = new ToolStripMenuItem("", null, async (_, _) => await StartUploadFromLocalPaneAsync());
        _miCmdDownload = new ToolStripMenuItem("", null, async (_, _) => await StartDownloadAsync());
        _miCmdPreview = new ToolStripMenuItem("", null, async (_, _) => await StartPreviewAsync());
        _miCmdCancel = new ToolStripMenuItem("", null, (_, _) => CancelTransfer());
        _miCmdRetry = new ToolStripMenuItem("", null, async (_, _) => await RetryFailedAsync());
        _miCmdMkdir = new ToolStripMenuItem("", null, async (_, _) => await CreateRemoteDirectoryPromptAsync());
        _miCmdConfirmOverwrite = new ToolStripMenuItem
        {
            CheckOnClick = false,
            Checked = !_settings.AlwaysOverwriteOnUpload
        };
        _miCmdConfirmOverwrite.Click += (_, _) =>
        {
            _settings.AlwaysOverwriteOnUpload = !_settings.AlwaysOverwriteOnUpload;
            _miCmdConfirmOverwrite.Checked = !_settings.AlwaysOverwriteOnUpload;
            AppSettingsManager.Save(_settings);
        };

        _miCmdUploadBackup = new ToolStripMenuItem
        {
            CheckOnClick = false,
            Checked = _settings.EnableUploadBackup
        };
        _miCmdUploadBackup.Click += (_, _) =>
        {
            _chkUploadBackup.Checked = !_chkUploadBackup.Checked;
        };
        _miCmdSelectBackupDir = new ToolStripMenuItem("", null, (_, _) => BrowseUploadBackupDirectory());
        _miCmdOpenBackupDir = new ToolStripMenuItem("", null, (_, _) => OpenUploadBackupDirectory());
        _miCmdRemoteArchiveSettings = new ToolStripMenuItem("", null, (_, _) => ShowRemoteArchiveSettingsDialog());
        _miCmdOpenRemoteTrash = new ToolStripMenuItem("", null, async (_, _) => await OpenRemoteArchiveTrashDirAsync());
        _miCmdPendingRecovery = new ToolStripMenuItem("", null, async (_, _) => await ShowPendingRecoveryDialogAsync());
        _miCmdRunAutoRecovery = new ToolStripMenuItem("", null, async (_, _) => await RunOnDemandAutoRecoveryFromUiAsync());
        _miCmdResetAutoTurboCap = new ToolStripMenuItem("", null, (_, _) =>
        {
            _engine.ResetLearnedConcurrencyCaps();
            EnqueueLog("[⚡ Auto-Turbo] サーバー別の学習済み並列上限キャッシュをリセットしました。");
            _lblStatus.Text = T("status.auto_turbo_cap_reset");
        });
        _miCmdExportPerfReport = new ToolStripMenuItem("", null, (_, _) => ExportLastPerformanceReport());

        _miCmd.DropDownItems.AddRange(new ToolStripItem[]
        {
            _miCmdUpload, _miCmdDownload, _miCmdPreview, _miCmdCancel,
            new ToolStripSeparator(),
            _miCmdRetry, _miCmdMkdir,
            new ToolStripSeparator(),
            _miCmdConfirmOverwrite,
            _miCmdUploadBackup,
            _miCmdSelectBackupDir,
            _miCmdOpenBackupDir,
            new ToolStripSeparator(),
            _miCmdRemoteArchiveSettings,
            _miCmdOpenRemoteTrash,
            new ToolStripSeparator(),
            _miCmdPendingRecovery, _miCmdRunAutoRecovery,
            new ToolStripSeparator(),
            _miCmdResetAutoTurboCap,
            _miCmdExportPerfReport
        });

        _miView = new ToolStripMenuItem();
        _miViewRefreshAll = new ToolStripMenuItem("", null, async (_, _) =>
        {
            LoadLocalDirectory(_currentLocalPath);
            if (_engine.IsConfigured) await LoadRemoteDirectoryAsync(_currentRemotePath);
        });
        _miViewOpenExplorer = new ToolStripMenuItem("", null, (_, _) => OpenLocalInExplorer());
        _miViewDiffToggle = new ToolStripMenuItem { CheckOnClick = false, Checked = _settings.EnableDiffHighlight };
        _miViewDiffToggle.Click += (_, _) => _chkDiffHighlight.Checked = !_chkDiffHighlight.Checked;
        _miViewSyncBrowse = new ToolStripMenuItem { CheckOnClick = false, Checked = false };
        _miViewSyncBrowse.Click += (_, _) => _chkSyncBrowse.Checked = !_chkSyncBrowse.Checked;
        _miViewShowHidden = new ToolStripMenuItem { CheckOnClick = false, Checked = _settings.ShowHiddenFiles };
        _miViewShowHidden.Click += (_, _) => _chkShowHidden.Checked = !_chkShowHidden.Checked;
        _miViewTransferSettings = new ToolStripMenuItem { CheckOnClick = false, Checked = _settings.ExpandTransferSettings };
        _miViewTransferSettings.Click += (_, _) => SetTransferSettingsExpanded(!_settings.ExpandTransferSettings, persist: true);
        _miViewBottomLog = new ToolStripMenuItem { CheckOnClick = false, Checked = !_settings.CollapseBottomLogPanel };
        _miViewBottomLog.Click += (_, _) => SetBottomLogCollapsed(!_isBottomLogCollapsed, persist: true);
        _miViewThemeLight = new ToolStripMenuItem("", null, (_, _) => SwitchTheme(ThemeManager.Light));
        _miViewThemeDark = new ToolStripMenuItem("", null, (_, _) => SwitchTheme(ThemeManager.Dark));
        _miViewRunAtStartup = new ToolStripMenuItem
        {
            CheckOnClick = false,
            Checked = StartupManager.IsStartupEnabled()
        };
        _miViewRunAtStartup.Click += (_, _) =>
        {
            bool next = !StartupManager.IsStartupEnabled();
            try
            {
                StartupManager.SetStartupEnabled(next);
                _miViewRunAtStartup.Checked = StartupManager.IsStartupEnabled();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, T("msg.startup_err", ex.Message), T("app.err_title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        };
        _miViewDetailedPerfLog = new ToolStripMenuItem("", null, (_, _) =>
        {
            _settings.EnableDetailedPerformanceLog = _miViewDetailedPerfLog.Checked;
            _engine.EnableDetailedPerformanceLog = _settings.EnableDetailedPerformanceLog;
            AppSettingsManager.Save(_settings);
            _lblStatus.Text = T("status.detailed_perf_log_changed", _settings.EnableDetailedPerformanceLog ? "ON" : "OFF");
        })
        { CheckOnClick = true, Checked = _settings.EnableDetailedPerformanceLog };
        _miViewClearLog = new ToolStripMenuItem("", null, (_, _) => _txtLog.Clear());

        _miView.DropDownItems.AddRange(new ToolStripItem[]
        {
            _miViewRefreshAll, _miViewOpenExplorer,
            new ToolStripSeparator(),
            _miViewDiffToggle, _miViewSyncBrowse, _miViewShowHidden,
            _miViewTransferSettings, _miViewBottomLog,
            new ToolStripSeparator(),
            _miViewThemeLight, _miViewThemeDark,
            new ToolStripSeparator(),
            _miViewRunAtStartup,
            new ToolStripSeparator(),
            _miViewDetailedPerfLog,
            _miViewClearLog
        });
        _miView.DropDownOpening += (_, _) => _miViewRunAtStartup.Checked = StartupManager.IsStartupEnabled();

        _miHelp = new ToolStripMenuItem();
        _miHelpGuide = new ToolStripMenuItem("", null, (_, _) => ShowQuickHelp());
        _miHelpAbout = new ToolStripMenuItem("", null, (_, _) => ShowAboutDialog());
        _miHelp.DropDownItems.AddRange(new ToolStripItem[] { _miHelpGuide, _miHelpAbout });

        // 右寄せボタン（ToolStripのRight配置は追加順が右から左になるため、月 → 太陽 → 区切り → 言語の順に登録）
        _tsbDarkTheme = new ToolStripButton
        {
            Alignment = ToolStripItemAlignment.Right,
            DisplayStyle = ToolStripItemDisplayStyle.Image,
            ImageScaling = ToolStripItemImageScaling.None,
            Padding = new Padding(4, 2, 4, 2),
            Margin = new Padding(1, 1, 4, 1)
        };
        _tsbDarkTheme.Click += (_, _) => SwitchTheme(ThemeManager.Dark);

        _tsbLightTheme = new ToolStripButton
        {
            Alignment = ToolStripItemAlignment.Right,
            DisplayStyle = ToolStripItemDisplayStyle.Image,
            ImageScaling = ToolStripItemImageScaling.None,
            Padding = new Padding(4, 2, 4, 2),
            Margin = new Padding(2, 1, 1, 1)
        };
        _tsbLightTheme.Click += (_, _) => SwitchTheme(ThemeManager.Light);

        var rightSep = new ToolStripSeparator
        {
            Alignment = ToolStripItemAlignment.Right,
            Margin = new Padding(4, 2, 4, 2)
        };

        _tsddLang = new ToolStripDropDownButton
        {
            Alignment = ToolStripItemAlignment.Right,
            DisplayStyle = ToolStripItemDisplayStyle.ImageAndText,
            ImageScaling = ToolStripItemImageScaling.None,
            Padding = new Padding(4, 2, 4, 2),
            Margin = new Padding(2, 1, 2, 1)
        };

        _menuStrip.Items.AddRange(new ToolStripItem[]
        {
            _miConn, _miCmd, _miView, _miHelp,
            _tsbDarkTheme, _tsbLightTheme, rightSep, _tsddLang
        });
        MainMenuStrip = _menuStrip;
    }

    private void RebuildLanguageMenu()
    {
        _tsddLang.DropDownItems.Clear();

        foreach (var pack in LocalizationManager.GetAvailableLanguages())
        {
            string label = pack.IsBuiltIn
                ? $"{pack.DisplayName} ({pack.Code})"
                : $"{pack.DisplayName} ({pack.Code}) [JSON]";

            var mi = new ToolStripMenuItem(label)
            {
                Checked = pack.Code.Equals(LocalizationManager.CurrentCode, StringComparison.OrdinalIgnoreCase),
                Tag = pack.Code
            };
            mi.Click += (_, _) => SwitchLanguage(pack.Code);
            _tsddLang.DropDownItems.Add(mi);
        }

        _tsddLang.DropDownItems.Add(new ToolStripSeparator());

        var miAdd = new ToolStripMenuItem(T("lang.add_file"));
        miAdd.Click += (_, _) => ImportLanguageFileWorkflow();
        _tsddLang.DropDownItems.Add(miAdd);

        var miExportTpl = new ToolStripMenuItem(T("lang.export_template"));
        miExportTpl.Click += (_, _) => ExportLanguageTemplateWorkflow();
        _tsddLang.DropDownItems.Add(miExportTpl);

        var miOpenDir = new ToolStripMenuItem(T("lang.open_folder"));
        miOpenDir.Click += (_, _) => OpenLanguageFolderInExplorer();
        _tsddLang.DropDownItems.Add(miOpenDir);

        var miReload = new ToolStripMenuItem(T("lang.reload"));
        miReload.Click += (_, _) =>
        {
            LocalizationManager.ReloadLanguages();
            ApplyLanguage(initialLoad: false);
            EnqueueLog(T("lang.reloaded_log", LocalizationManager.GetAvailableLanguages().Count));
        };
        _tsddLang.DropDownItems.Add(miReload);

        _tsddLang.Text = LocalizationManager.CurrentDisplayName;
        _tsddLang.ToolTipText = T("lang.menu_tip");
        ApplyMenuItemColors(_tsddLang.DropDownItems, _theme.TextPrimary);
    }

    private void SwitchLanguage(string code)
    {
        if (!LocalizationManager.SetLanguage(code)) return;
        _settings.LanguageCode = LocalizationManager.CurrentCode;
        AppSettingsManager.Save(_settings);
        ApplyLanguage(initialLoad: false);
    }

    private void SwitchTheme(UiTheme theme)
    {
        ApplyTheme(theme);
        _settings.ThemeName = theme.Name;
        AppSettingsManager.Save(_settings);
    }

    private void ImportLanguageFileWorkflow()
    {
        using var ofd = new OpenFileDialog
        {
            Title = T("lang.add_title"),
            Filter = T("lang.file_filter"),
            CheckFileExists = true
        };
        if (ofd.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var res = LocalizationManager.ImportLanguageFile(ofd.FileName);
            _settings.LanguageCode = res.Pack.Code;
            AppSettingsManager.Save(_settings);
            ApplyLanguage(initialLoad: false);

            EnqueueLog($"Language added: {res.Pack.DisplayName} ({res.Pack.Code}) -> {res.SavedPath}");
            MessageBox.Show(
                this,
                T("lang.added_body", res.Pack.DisplayName, res.Pack.Code, res.Pack.TranslatedKeyCount, res.TotalKeyCount, res.SavedPath),
                T("lang.added_title"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            EnqueueLog($"[Language Import Error] {ex.Message}");
            MessageBox.Show(
                this,
                T("lang.add_failed", ex.Message),
                T("lang.add_failed_title"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    private void ExportLanguageTemplateWorkflow()
    {
        using var sfd = new SaveFileDialog
        {
            Title = T("lang.export_title"),
            Filter = T("lang.file_filter"),
            FileName = "custom_lang.json",
            OverwritePrompt = true
        };
        if (sfd.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            string baseCode = LocalizationManager.CurrentCode.Equals("ja", StringComparison.OrdinalIgnoreCase) ? "ja" : "en";
            LocalizationManager.ExportTemplate(sfd.FileName, baseCode);
            EnqueueLog($"Language template exported: {sfd.FileName}");
            MessageBox.Show(
                this,
                T("lang.exported_body", sfd.FileName),
                T("lang.exported_title"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                T("lang.export_failed", ex.Message),
                T("app.err_title"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    private static void OpenFolderInExplorerSafe(string folderPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
            string fullDir = Path.GetFullPath(folderPath);
            string explorerExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (!File.Exists(explorerExe)) explorerExe = "explorer.exe";

            var psi = new ProcessStartInfo
            {
                FileName = explorerExe,
                UseShellExecute = false
            };
            psi.ArgumentList.Add(fullDir);
            Process.Start(psi);
        }
        catch { }
    }

    private void OpenLanguageFolderInExplorer()
    {
        try
        {
            Directory.CreateDirectory(LocalizationManager.UserLangDirectory);
            OpenFolderInExplorerSafe(LocalizationManager.UserLangDirectory);
        }
        catch { }
    }

    private void BuildLayout()
    {
        SuspendLayout();

        _miBmManageDelete = new ToolStripMenuItem("", null, (_, _) => DeleteSelectedBookmark());
        _miBmManageImport = new ToolStripMenuItem("", null, (_, _) => ImportFromIniWorkflow());
        _miBmManageExport = new ToolStripMenuItem("", null, (_, _) => ExportToIniWorkflow());
        _bmManageMenu.Opening += (_, _) =>
        {
            bool busy = _isTransferring || _isConnecting || _isRecoveryOperationRunning || _isRemoteMutationRunning || _isLocalZipExtracting;
            bool configured = _engine.IsConfigured;
            _miBmManageDelete.Enabled = !busy && !configured && _cmbBookmarks.SelectedItem is FtpBookmark;
            _miBmManageImport.Enabled = !busy && !configured;
            _miBmManageExport.Enabled = !busy;
        };
        _bmManageMenu.Items.AddRange(new ToolStripItem[] { _miBmManageDelete, new ToolStripSeparator(), _miBmManageImport, _miBmManageExport });

        var bookmarkBar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8, 4, 8, 3), WrapContents = true };
        _themedPanels.Add(bookmarkBar);
        _lblBookmark = CreateLabel("", new Padding(0, 5, 4, 4));
        bookmarkBar.Controls.AddRange(new Control[] { _lblBookmark, _txtBookmarkSearch, _cmbBookmarks, _lblBookmarkCount, _btnSaveBookmark, _btnSiteProtection, _btnBookmarkManage });

        var connBar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8, 3, 8, 4), WrapContents = true };
        _themedPanels.Add(connBar);
        _lblHost = CreateLabel("", new Padding(2, 5, 2, 4));
        _lblPort = CreateLabel("", new Padding(6, 5, 2, 4));
        _lblUser = CreateLabel("", new Padding(6, 5, 2, 4));
        _lblPass = CreateLabel("", new Padding(6, 5, 2, 4));
        _lblEncryption = CreateLabel("", new Padding(6, 5, 2, 4));
        connBar.Controls.AddRange(new Control[] { _lblEncryption, _cmbEncryption, _lblHost, _txtHost, _lblPort, _numPort, _lblUser, _txtUser, _lblPass, _txtPass, _btnTogglePass, _chkAllowInvalidCert, _btnConnect, _btnDisconnect, _lblConnBadge, _lblSecurityFlags });
        _chkAllowInvalidCert.Margin = new Padding(6, 5, 6, 4);
        _lblConnBadge.Margin = new Padding(8, 5, 4, 4);
        _themedChecks.Add(_chkAllowInvalidCert);

        _protocolBar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8, 2, 8, 4), WrapContents = true, Visible = false };
        _themedPanels.Add(_protocolBar);
        _lblSftpKey = CreateLabel("", new Padding(2, 4, 2, 4));
        _lblWebDavBase = CreateLabel("", new Padding(2, 4, 2, 4));
        _lblWebDavHint = CreateLabel("", new Padding(8, 4, 2, 4));
        _lblS3Bucket = CreateLabel("", new Padding(2, 4, 2, 4));
        _lblS3Region = CreateLabel("", new Padding(8, 4, 2, 4));
        _lblS3Token = CreateLabel("", new Padding(8, 4, 2, 4));
        _chkS3ForcePathStyle.Margin = new Padding(8, 4, 4, 4);
        _chkS3UseHttp.Margin = new Padding(4, 4, 4, 4);
        _themedChecks.Add(_chkS3ForcePathStyle);
        _themedChecks.Add(_chkS3UseHttp);
        _protocolBar.Controls.AddRange(new Control[] { _lblSftpKey, _txtSftpKeyPath, _btnSftpKeyBrowse, _btnSftpKeyClear, _btnSftpKnownHosts, _lblWebDavBase, _txtWebDavBasePath, _lblWebDavHint, _lblS3Bucket, _txtS3Bucket, _lblS3Region, _cmbS3Region, _chkS3ForcePathStyle, _chkS3UseHttp, _lblS3Token, _txtS3SessionToken });

        _sessionStripHost = new Panel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Visible = false };
        _sessionStripAccent = new Panel { Dock = DockStyle.Left, Width = 6 };
        _sessionStripPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 1,
            Padding = new Padding(8, 3, 8, 3)
        };
        _sessionStripPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _sessionStripPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _sessionStripPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _sessionStripPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _themedBannerPanels.Add(_sessionStripPanel);
        _lblSessionStripDot = new Label { Text = "●", AutoSize = true, Margin = new Padding(0, 4, 4, 2), Font = new Font(Font, FontStyle.Bold) };
        _lblSessionStripMain = new Label
        {
            AutoSize = false,
            AutoEllipsis = true,
            Dock = DockStyle.Fill,
            Height = 24,
            TextAlign = ContentAlignment.MiddleLeft,
            Margin = new Padding(2, 1, 8, 1),
            Font = new Font(Font, FontStyle.Bold)
        };
        _btnSessionPendingRecovery = CreateButton("", bold: true, padH: 8);
        _btnSessionPendingRecovery.Visible = false;
        _sessionStripPanel.Controls.Add(_lblSessionStripDot, 0, 0);
        _sessionStripPanel.Controls.Add(_lblSessionStripMain, 1, 0);
        _sessionStripPanel.Controls.Add(_btnSessionPendingRecovery, 2, 0);
        _sessionStripHost.Controls.Add(_sessionStripPanel);
        _sessionStripHost.Controls.Add(_sessionStripAccent);

        var actionBar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8, 4, 8, 4), WrapContents = true };
        _themedSubPanels.Add(actionBar);
        _lblTransferSummary = new Label { AutoSize = true, Margin = new Padding(6, 6, 6, 4), Cursor = Cursors.Hand };
        actionBar.Controls.AddRange(new Control[] { _btnUpload, _btnDownload, _btnPreview, _btnCancel, CreateSeparator(), _btnTransferSettingsToggle, _lblTransferSummary });

        _transferSettingsPanel = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(10, 4, 10, 4), WrapContents = true, Visible = _settings.ExpandTransferSettings };
        _themedPanels.Add(_transferSettingsPanel);
        _chkEnableFilter.Margin = new Padding(2, 4, 4, 4);
        _chkAutoTurbo.Margin = new Padding(8, 4, 4, 4);
        _chkAutoCompression.Margin = new Padding(6, 4, 4, 4);
        _chkAutoPipeline.Margin = new Padding(6, 4, 4, 4);
        _chkAutoCommand2.Margin = new Padding(6, 4, 4, 4);
        _chkAutoRecoveryStrict.Margin = new Padding(6, 4, 4, 4);
        _chkSkipSameSize.Margin = new Padding(8, 4, 4, 4);
        _themedChecks.Add(_chkAutoTurbo);
        _themedChecks.Add(_chkAutoCompression);
        _themedChecks.Add(_chkAutoPipeline);
        _themedChecks.Add(_chkAutoCommand2);
        _themedChecks.Add(_chkAutoRecoveryStrict);
        _chkUploadBackup.Margin = new Padding(4, 4, 4, 4);
        _themedChecks.Add(_chkEnableFilter);
        _chkConfirmBeforeUpload.Margin = new Padding(6, 4, 4, 4);
        _themedChecks.Add(_chkSkipSameSize);
        _themedChecks.Add(_chkConfirmBeforeUpload);
        _themedChecks.Add(_chkUploadBackup);
        _lblWorkers = CreateLabel("", new Padding(8, 4, 2, 4));
        _lblRemoteArchive = CreateLabel("", new Padding(4, 4, 2, 4));
        _transferSettingsPanel.Controls.AddRange(new Control[] { _chkEnableFilter, _txtFilterFolder, _chkAutoTurbo, _chkAutoCompression, _chkAutoPipeline, _chkAutoCommand2, _chkAutoRecoveryStrict, _lblWorkers, _numWorkers, _chkSkipSameSize, _chkConfirmBeforeUpload, CreateSeparator(), _chkUploadBackup, _txtUploadBackupDir, _btnUploadBackupBrowse, _btnUploadBackupOpen, CreateSeparator(), _lblRemoteArchive, _cmbRemoteArchiveMode, _txtRemoteArchiveTrashDir, _btnRemoteArchiveSettings, _btnOpenRemoteTrash });

        var viewCompareBar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8, 3, 8, 3), WrapContents = true };
        _themedSubPanels.Add(viewCompareBar);
        _chkDiffHighlight.Margin = new Padding(2, 4, 4, 4);
        _cmbDiffFilter.Margin = new Padding(2, 2, 6, 2);
        _cmbDiffFilter.Visible = _chkDiffHighlight.Checked;
        _chkSyncBrowse.Margin = new Padding(6, 4, 6, 4);
        _chkShowHidden.Margin = new Padding(4, 4, 6, 4);
        _btnDiffLegendToggle.Visible = _chkDiffHighlight.Checked;
        _lblDiffCompactSummary = new Label { AutoSize = true, Margin = new Padding(6, 5, 4, 2) };
        _themedChecks.Add(_chkDiffHighlight);
        _themedChecks.Add(_chkSyncBrowse);
        _themedChecks.Add(_chkShowHidden);
        viewCompareBar.Controls.AddRange(new Control[] { _chkDiffHighlight, _cmbDiffFilter, _chkSyncBrowse, _chkShowHidden, _btnDiffLegendToggle, _lblDiffCompactSummary });

        _diffLegendBar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(10, 2, 10, 3), WrapContents = true, Visible = _chkDiffHighlight.Checked && _settings.ExpandDiffLegendDetails };
        _themedSubPanels.Add(_diffLegendBar);
        _lblDiffLegend = CreateLabel("", new Padding(0, 2, 8, 2));
        _diffLegendBar.Controls.Add(_lblDiffLegend);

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
        _lblLocalSub = CreateLabel("", new Padding(4, 2, 0, 2));
        localBanner.Controls.AddRange(new Control[] { _lblLocalTitle, _lblLocalSub });

        var localToolbar = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, RowCount = 2, Padding = new Padding(0, 3, 0, 3) };
        localToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        localToolbar.RowStyles.Add(new RowStyle(SizeType.AutoSize)); localToolbar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var localPathRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 4, RowCount = 1, Margin = new Padding(0, 0, 0, 2) };
        localPathRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        localPathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); localPathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); localPathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); localPathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        localPathRow.Controls.Add(_btnLocalUp, 0, 0); localPathRow.Controls.Add(_txtLocalPath, 1, 0); localPathRow.Controls.Add(_btnLocalBrowse, 2, 0); localPathRow.Controls.Add(_btnLocalRefresh, 3, 0);
        var localSearchRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 4, RowCount = 1, Margin = new Padding(0) };
        localSearchRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        localSearchRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); localSearchRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); localSearchRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); localSearchRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _txtLocalSearch.Dock = DockStyle.Fill;
        localSearchRow.Controls.Add(_txtLocalSearch, 0, 0); localSearchRow.Controls.Add(_btnLocalSearchClear, 1, 0); localSearchRow.Controls.Add(_btnLocalSelectAll, 2, 0); localSearchRow.Controls.Add(_btnLocalClearSelection, 3, 0);
        localToolbar.Controls.Add(localPathRow, 0, 0); localToolbar.Controls.Add(localSearchRow, 0, 1);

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

        _lvLocal.Columns.Add("", 260);
        _lvLocal.Columns.Add("", 95, HorizontalAlignment.Right);
        _lvLocal.Columns.Add("", 140);
        _lvLocal.Columns.Add("", 80);

        localPane.Controls.Add(_lvLocal);
        localPane.Controls.Add(localFooter);
        localPane.Controls.Add(localToolbar);
        localPane.Controls.Add(localBanner);

        // 右ペイン: ホスト (リモート)
        var remotePane = new Panel { Dock = DockStyle.Fill, Padding = new Padding(3, 4, 6, 4), AllowDrop = true };
        _remotePane = remotePane;
        _themedPanels.Add(remotePane);

        var remoteBannerHost = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink
        };
        _remoteAccentStripe = new Panel { Dock = DockStyle.Left, Width = 6, Visible = false };
        var remoteBanner = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(6, 4, 6, 4),
            WrapContents = true
        };
        _remoteBannerPanel = remoteBanner;
        _themedBannerPanels.Add(remoteBanner);
        _themedPrimaryLabels.Add(_lblRemoteTitle);
        _lblRemoteSub = CreateLabel("", new Padding(4, 2, 0, 2));
        remoteBanner.Controls.AddRange(new Control[] { _lblRemoteTitle, _lblRemoteSub });
        remoteBannerHost.Controls.Add(remoteBanner);
        remoteBannerHost.Controls.Add(_remoteAccentStripe);

        var remoteToolbar = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, RowCount = 2, Padding = new Padding(0, 3, 0, 3) };
        remoteToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        remoteToolbar.RowStyles.Add(new RowStyle(SizeType.AutoSize)); remoteToolbar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var remotePathRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 4, RowCount = 1, Margin = new Padding(0, 0, 0, 2) };
        remotePathRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        remotePathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); remotePathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); remotePathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); remotePathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        remotePathRow.Controls.Add(_btnRemoteUp, 0, 0); remotePathRow.Controls.Add(_txtRemotePath, 1, 0); remotePathRow.Controls.Add(_btnRemoteNewDir, 2, 0); remotePathRow.Controls.Add(_btnRemoteRefresh, 3, 0);
        var remoteSearchRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 4, RowCount = 1, Margin = new Padding(0) };
        remoteSearchRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        remoteSearchRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); remoteSearchRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); remoteSearchRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); remoteSearchRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _txtRemoteSearch.Dock = DockStyle.Fill;
        remoteSearchRow.Controls.Add(_txtRemoteSearch, 0, 0); remoteSearchRow.Controls.Add(_btnRemoteSearchClear, 1, 0); remoteSearchRow.Controls.Add(_btnRemoteSelectAll, 2, 0); remoteSearchRow.Controls.Add(_btnRemoteClearSelection, 3, 0);
        remoteToolbar.Controls.Add(remotePathRow, 0, 0); remoteToolbar.Controls.Add(remoteSearchRow, 0, 1);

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

        _lvRemote.Columns.Add("", 260);
        _lvRemote.Columns.Add("", 95, HorizontalAlignment.Right);
        _lvRemote.Columns.Add("", 140);
        _lvRemote.Columns.Add("", 80);
        _lvRemote.Columns.Add("", 120);

        remotePane.Controls.Add(_lvRemote);
        remotePane.Controls.Add(remoteFooter);
        remotePane.Controls.Add(remoteToolbar);
        remotePane.Controls.Add(remoteBannerHost);

        _paneSplit = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            SplitterWidth = 5
        };
        _paneSplit.Panel1.Controls.Add(localPane);
        _paneSplit.Panel2.Controls.Add(remotePane);

        _statusRow = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 3, RowCount = 1, Padding = new Padding(4, 2, 4, 2) };
        _statusRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _statusRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); _statusRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); _statusRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _themedPanels.Add(_statusRow); _themedPrimaryLabels.Add(_lblStatus);
        _lblStatus.Margin = new Padding(2, 5, 6, 3);
        _statusRow.Controls.Add(_lblStatus, 0, 0); _statusRow.Controls.Add(_btnFailedAlertBadge, 1, 0); _statusRow.Controls.Add(_btnToggleBottomLog, 2, 0);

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
        _lvFailed.Columns.Add("", 60);
        _lvFailed.Columns.Add("", 440);
        _lvFailed.Columns.Add("", 440);
        _lvFailed.Columns.Add("", 90);
        _tabFailed.Controls.Add(_lvFailed);
        _tabFailed.Controls.Add(failToolbar);

        _bottomTabs.TabPages.Add(_tabLog);
        _bottomTabs.TabPages.Add(_tabFailed);

        var bottomContainer = new Panel { Dock = DockStyle.Fill };
        _themedPanels.Add(bottomContainer);
        bottomContainer.Controls.Add(_bottomTabs);
        bottomContainer.Controls.Add(_statusRow);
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

        Controls.Add(_mainSplit);
        Controls.Add(_diffLegendBar);
        Controls.Add(viewCompareBar);
        Controls.Add(_transferSettingsPanel);
        Controls.Add(actionBar);
        Controls.Add(_sessionStripHost);
        Controls.Add(_protocolBar);
        Controls.Add(connBar);
        Controls.Add(bookmarkBar);
        Controls.Add(_menuStrip);
        Controls.Add(_statusStrip);

        _neutralButtons.AddRange(new[]
        {
            _btnSaveBookmark, _btnSiteProtection, _btnBookmarkManage, _btnTogglePass, _btnDisconnect,
            _btnTransferSettingsToggle, _btnDiffLegendToggle, _btnToggleBottomLog,
            _btnLocalSearchClear, _btnRemoteSearchClear,
            _btnSftpKeyBrowse, _btnSftpKeyClear, _btnSftpKnownHosts,
            _btnPreview, _btnUploadBackupBrowse, _btnUploadBackupOpen,
            _btnLocalUp, _btnLocalBrowse, _btnLocalRefresh, _btnLocalSelectAll, _btnLocalClearSelection,
            _btnRemoteUp, _btnRemoteRefresh, _btnRemoteNewDir, _btnRemoteSelectAll, _btnRemoteClearSelection, _btnClearLog
        });

        ResumeLayout(performLayout: true);
    }

    private void BuildContextMenus()
    {
        var localMenu = new ContextMenuStrip();
        _ctxLocalUpload = new ToolStripMenuItem("", null, async (_, _) => await StartUploadFromLocalPaneAsync());
        _ctxLocalExtractZip = new ToolStripMenuItem("", null, async (_, _) => await ExtractSelectedLocalZipPromptAsync());
        _ctxLocalClearSelection = new ToolStripMenuItem("", null, (_, _) => ClearLocalPaneSelection());
        _ctxLocalDelete = new ToolStripMenuItem("", null, (_, _) => DeleteSelectedLocalItemsToRecycleBin());
        _ctxLocalExplorer = new ToolStripMenuItem("", null, (_, _) => OpenLocalInExplorer());
        _ctxLocalMkdir = new ToolStripMenuItem("", null, (_, _) => CreateLocalDirectoryPrompt());
        _ctxLocalRefresh = new ToolStripMenuItem("", null, (_, _) => LoadLocalDirectory(_currentLocalPath));
        localMenu.Opening += (_, _) => SyncActionMenuStates();
        localMenu.Items.AddRange(new ToolStripItem[]
        {
            _ctxLocalUpload, _ctxLocalExtractZip, _ctxLocalClearSelection,
            new ToolStripSeparator(),
            _ctxLocalDelete,
            new ToolStripSeparator(),
            _ctxLocalExplorer, _ctxLocalMkdir, _ctxLocalRefresh
        });
        _lvLocal.ContextMenuStrip = localMenu;

        var remoteMenu = new ContextMenuStrip();
        _ctxRemoteDownload = new ToolStripMenuItem("", null, async (_, _) => await StartDownloadAsync());
        _ctxRemoteClearSelection = new ToolStripMenuItem("", null, (_, _) => ClearRemotePaneSelection());
        _ctxRemoteMkdir = new ToolStripMenuItem("", null, async (_, _) => await CreateRemoteDirectoryPromptAsync());
        _ctxRemoteRename = new ToolStripMenuItem("", null, async (_, _) => await RenameSelectedRemoteItemAsync());
        _ctxRemoteChmod = new ToolStripMenuItem("", null, async (_, _) => await ChangeSelectedRemotePermissionsAsync());
        _ctxRemoteDelete = new ToolStripMenuItem("", null, async (_, _) => await DeleteSelectedRemoteItemAsync());
        _ctxRemoteCopyPath = new ToolStripMenuItem("", null, (_, _) =>
        {
            if (_lvRemote.SelectedItems.Count > 0 && _lvRemote.SelectedItems[0].Tag is FtpListItem item)
            {
                try { Clipboard.SetText(item.FullName); } catch { }
            }
        });
        _ctxRemoteRefresh = new ToolStripMenuItem("", null, async (_, _) => await LoadRemoteDirectoryAsync(_currentRemotePath));
        remoteMenu.Opening += (_, _) => SyncActionMenuStates();
        remoteMenu.Items.AddRange(new ToolStripItem[]
        {
            _ctxRemoteDownload, _ctxRemoteClearSelection,
            new ToolStripSeparator(),
            _ctxRemoteMkdir, _ctxRemoteRename, _ctxRemoteChmod, _ctxRemoteDelete,
            new ToolStripSeparator(),
            _ctxRemoteCopyPath, _ctxRemoteRefresh
        });
        _lvRemote.ContextMenuStrip = remoteMenu;
    }

    /// <summary>
    /// 現在の選択言語をフォーム上の全UIテキスト・メニュー・列・ツールチップへ動的反映する。
    /// </summary>
    private void ApplyLanguage(bool initialLoad)
    {
        Text = T("app.title", AppVersion);

        // メニューバー
        _miConn.Text = T("menu.conn");
        _miConnConnect.Text = T("menu.conn.connect");
        _miConnDisconnect.Text = T("menu.conn.disconnect");
        _miConnSearchBm.Text = T("menu.conn.search_bm");
        _miConnSaveBm.Text = T("menu.conn.save_bm");
        _miConnDelBm.Text = T("menu.conn.del_bm");
        _miConnMigrate.Text = T("menu.conn.migrate");
        _miConnImportIni.Text = T("menu.conn.import_ini");
        _miConnExportIni.Text = T("menu.conn.export_ini");
        _miConnSftpHosts.Text = T("menu.conn.sftp_known_hosts");
        _miConnExit.Text = T("menu.conn.exit");

        _miCmd.Text = T("menu.cmd");
        _miCmdUpload.Text = T("menu.cmd.upload");
        _miCmdDownload.Text = T("menu.cmd.download");
        _miCmdPreview.Text = T("menu.cmd.preview");
        _miCmdCancel.Text = T("menu.cmd.cancel");
        _miCmdRetry.Text = T("menu.cmd.retry");
        _miCmdMkdir.Text = T("menu.cmd.mkdir");
        _miCmdConfirmOverwrite.Text = T("menu.cmd.confirm_overwrite");
        _miCmdConfirmOverwrite.Checked = !_settings.AlwaysOverwriteOnUpload;
        _miCmdUploadBackup.Text = T("menu.cmd.upload_backup");
        _miCmdUploadBackup.Checked = _chkUploadBackup.Checked;
        _miCmdSelectBackupDir.Text = T("menu.cmd.select_backup_dir");
        _miCmdOpenBackupDir.Text = T("menu.cmd.open_backup_dir");
        _miCmdRemoteArchiveSettings.Text = T("menu.cmd.remote_archive_settings");
        _miCmdOpenRemoteTrash.Text = T("menu.cmd.remote_archive_open_trash");
        _miCmdPendingRecovery.Text = T("menu.cmd.pending_recovery");
        _miCmdRunAutoRecovery.Text = T("menu.cmd.run_auto_recovery");
        _miCmdResetAutoTurboCap.Text = T("menu.cmd.reset_auto_turbo_cap");
        _miCmdExportPerfReport.Text = T("menu.cmd.export_perf_report");

        _miView.Text = T("menu.view");
        _miViewRefreshAll.Text = T("menu.view.refresh_all");
        _miViewOpenExplorer.Text = T("menu.view.open_explorer");
        _miViewThemeLight.Text = T("menu.view.theme_light");
        _miViewThemeDark.Text = T("menu.view.theme_dark");
        _miViewRunAtStartup.Text = T("menu.view.run_at_startup");
        _miViewRunAtStartup.Checked = StartupManager.IsStartupEnabled();
        _miViewDetailedPerfLog.Text = T("menu.view.detailed_perf_log");
        _miViewDetailedPerfLog.Checked = _settings.EnableDetailedPerformanceLog;
        _miViewClearLog.Text = T("menu.view.clear_log");

        _miHelp.Text = T("menu.help");
        _miHelpGuide.Text = T("menu.help.guide");
        _miHelpAbout.Text = T("menu.help.about", AppVersion);

        _tsbLightTheme.ToolTipText = T("theme.light_tip");
        _tsbDarkTheme.ToolTipText = T("theme.dark_tip");
        RebuildLanguageMenu();

        // 接続＆ブックマークバー
        _lblBookmark.Text = T("bar.bookmark");
        _txtBookmarkSearch.PlaceholderText = T("bar.bookmark_search_ph");
        _btnSaveBookmark.Text = T("bar.save");
        _lblHost.Text = T("bar.host");
        _txtHost.PlaceholderText = T("bar.host_ph");
        _lblPort.Text = T("bar.port");
        _lblUser.Text = T("bar.user");
        _txtUser.PlaceholderText = T("bar.user_ph");
        _lblPass.Text = T("bar.pass");
        _txtPass.PlaceholderText = T("bar.pass_ph");
        _btnTogglePass.Text = _txtPass.UseSystemPasswordChar ? T("bar.pass_show") : T("bar.pass_hide");
        _lblEncryption.Text = T("bar.encryption");

        int prevEncIdx = _cmbEncryption.SelectedIndex < 0 ? 0 : _cmbEncryption.SelectedIndex;
        _suppressEncryptionPortHint = true;
        try
        {
            _cmbEncryption.Items.Clear();
            _cmbEncryption.Items.AddRange(new object[]
            {
                T("bar.enc_auto"),
                T("bar.enc_plain"),
                T("bar.enc_ftpes"),
                T("bar.enc_ftpis"),
                T("bar.enc_sftp"),
                T("bar.enc_webdav_https"),
                T("bar.enc_webdav_http"),
                T("bar.enc_s3")
            });
            _cmbEncryption.SelectedIndex = Math.Clamp(prevEncIdx, 0, 7);
        }
        finally
        {
            _suppressEncryptionPortHint = false;
        }

        _lblSftpKey.Text = T("proto.sftp_key_label");
        _txtSftpKeyPath.PlaceholderText = T("proto.sftp_key_ph");
        _btnSftpKeyBrowse.Text = T("proto.sftp_key_browse");
        _btnSftpKeyClear.Text = T("proto.sftp_key_clear");
        _btnSftpKnownHosts.Text = T("proto.sftp_known_hosts");
        _lblWebDavBase.Text = T("proto.webdav_base_label");
        _txtWebDavBasePath.PlaceholderText = T("proto.webdav_base_ph");
        _lblWebDavHint.Text = T("proto.webdav_hint");
        _lblS3Bucket.Text = T("proto.s3_bucket_label");
        _txtS3Bucket.PlaceholderText = T("proto.s3_bucket_ph");
        _lblS3Region.Text = T("proto.s3_region_label");
        _chkS3ForcePathStyle.Text = T("proto.s3_path_style");
        _chkS3UseHttp.Text = T("proto.s3_use_http");
        _lblS3Token.Text = T("proto.s3_token_label");
        _txtS3SessionToken.PlaceholderText = T("proto.s3_token_ph");

        _btnConnect.Text = T("bar.connect");
        _btnDisconnect.Text = T("bar.disconnect");
        UpdateProtocolOptionsUiState(updateDefaultPort: false);

        // アクションバー
        _btnUpload.Text = T("action.upload");
        _btnCancel.Text = T("action.cancel");
        _chkEnableFilter.Text = T("action.filter_check");
        _txtFilterFolder.PlaceholderText = T("action.filter_ph");
        _lblWorkers.Text = T("action.workers");
        _chkSkipSameSize.Text = T("action.skip_same_size");
        _btnPreview.Text = T("action.preview");
        _chkUploadBackup.Text = T("action.backup_check");
        _txtUploadBackupDir.PlaceholderText = T("action.backup_ph");
        _btnUploadBackupBrowse.Text = T("action.backup_browse");
        _btnUploadBackupOpen.Text = T("action.backup_open");
        _lblRemoteArchive.Text = T("action.remote_archive_label");
        int prevArchIdx = initialLoad
            ? (int)_settings.RemoteOldFileArchiveMode
            : (_cmbRemoteArchiveMode.SelectedIndex < 0 ? (int)_settings.RemoteOldFileArchiveMode : _cmbRemoteArchiveMode.SelectedIndex);
        _suppressBackupEvents = true;
        try
        {
            _cmbRemoteArchiveMode.Items.Clear();
            _cmbRemoteArchiveMode.Items.AddRange(new object[]
            {
                T("remote_archive.mode_off"),
                T("remote_archive.mode_rename"),
                T("remote_archive.mode_trash")
            });
            _cmbRemoteArchiveMode.SelectedIndex = Math.Clamp(prevArchIdx, 0, 2);
        }
        finally
        {
            _suppressBackupEvents = false;
        }
        _txtRemoteArchiveTrashDir.PlaceholderText = T("action.remote_archive_trash_ph");
        _btnRemoteArchiveSettings.Text = T("action.remote_archive_settings");
        _btnOpenRemoteTrash.Text = T("action.remote_archive_open_trash");
        UpdateFilterUiState();
        UpdateUploadBackupUiState();

        // 左右ペイン
        _lblLocalTitle.Text = T("pane.local_title");
        _lblLocalSub.Text = T("pane.local_sub");
        _btnLocalUp.Text = T("pane.up");
        _btnLocalBrowse.Text = T("pane.browse");
        _btnLocalRefresh.Text = T("pane.refresh");
        _btnLocalSelectAll.Text = T("pane.select_all");
        _btnLocalClearSelection.Text = T("pane.clear_selection");

        _lblRemoteTitle.Text = T("pane.remote_title");
        _lblRemoteSub.Text = T("pane.remote_sub");
        _txtLocalSearch.PlaceholderText = T("pane.local_search_ph");
        _txtRemoteSearch.PlaceholderText = T("pane.remote_search_ph");
        _btnLocalSearchClear.Text = T("pane.search_clear");
        _btnRemoteSearchClear.Text = T("pane.search_clear");
        _chkDiffHighlight.Text = T("action.diff_toggle");
        _chkSyncBrowse.Text = T("action.sync_browse");
        _chkShowHidden.Text = T("action.show_hidden");
        UpdateSiteProtectionButtonLabel();
        _btnBookmarkManage.Text = T("ui.bm_manage");
        if (_miBmManageDelete != null) _miBmManageDelete.Text = T("bar.delete");
        if (_miBmManageImport != null) _miBmManageImport.Text = T("bar.import_ini");
        if (_miBmManageExport != null) _miBmManageExport.Text = T("bar.export_ini");
        _btnTransferSettingsToggle.Text = _settings.ExpandTransferSettings ? T("ui.transfer_settings_hide") : T("ui.transfer_settings_show");
        _btnDiffLegendToggle.Text = _settings.ExpandDiffLegendDetails ? T("ui.legend_toggle_hide") : T("ui.legend_toggle_show");
        _btnToggleBottomLog.Text = _isBottomLogCollapsed ? T("ui.log_toggle_show") : T("ui.log_toggle_hide");
        if (_miConnSiteProtection != null) _miConnSiteProtection.Text = T("menu.conn.site_protection");
        if (_miViewDiffToggle != null) _miViewDiffToggle.Text = T("menu.view.diff_toggle");
        if (_miViewSyncBrowse != null) _miViewSyncBrowse.Text = T("menu.view.sync_browse");
        if (_miViewShowHidden != null) _miViewShowHidden.Text = T("menu.view.show_hidden");
        if (_miViewTransferSettings != null) _miViewTransferSettings.Text = T("menu.view.transfer_settings");
        if (_miViewBottomLog != null) _miViewBottomLog.Text = T("menu.view.bottom_log");
        UpdateTransferSettingsSummary();
        UpdateConnectionSecurityFlagsUi();
        int prevDiffIdx = Math.Max(0, _cmbDiffFilter.SelectedIndex);
        _suppressDiffEvents = true;
        try
        {
            _cmbDiffFilter.Items.Clear();
            _cmbDiffFilter.Items.AddRange(new object[]
            {
                T("action.diff_filter_all"),
                T("action.diff_filter_diff"),
                T("action.diff_filter_local"),
                T("action.diff_filter_remote"),
                T("action.diff_filter_updated"),
                T("action.diff_filter_incomparable")
            });
            _cmbDiffFilter.SelectedIndex = Math.Clamp(prevDiffIdx, 0, _cmbDiffFilter.Items.Count - 1);
        }
        finally { _suppressDiffEvents = false; }
        RefreshDiffLegendUi();
        UpdateActiveServerVisualIdentity();
        _btnRemoteUp.Text = T("pane.up");
        _btnRemoteRefresh.Text = T("pane.refresh");
        _btnRemoteNewDir.Text = T("pane.new_folder");
        _btnRemoteSelectAll.Text = T("pane.select_all");
        _btnRemoteClearSelection.Text = T("pane.clear_selection");

        // 列ヘッダ
        _lvLocal.Columns[0].Text = T("col.name");
        _lvLocal.Columns[1].Text = T("col.size");
        _lvLocal.Columns[2].Text = T("col.modified");
        _lvLocal.Columns[3].Text = T("col.type");

        _lvRemote.Columns[0].Text = T("col.name");
        _lvRemote.Columns[1].Text = T("col.size");
        _lvRemote.Columns[2].Text = T("col.modified");
        _lvRemote.Columns[3].Text = T("col.type");
        _lvRemote.Columns[4].Text = T("col.permissions");

        // 下部タブ＆ステータスバー
        _tabLog.Text = T("tab.log");
        _tabFailed.Text = T("tab.failed", _failedItems.Count);
        UpdateFailedAlertBadgeUi();
        _btnClearLog.Text = T("btn.clear_log");
        _btnRetryFailed.Text = T("btn.retry_failed");
        _lvFailed.Columns[0].Text = T("col.fail_dir");
        _lvFailed.Columns[1].Text = T("col.fail_path");
        _lvFailed.Columns[2].Text = T("col.fail_err");
        _lvFailed.Columns[3].Text = T("col.fail_time");
        _sslHint.Text = T("status.hint");

        if (initialLoad || (!_isTransferring && !_isScanning))
        {
            _lblStatus.Text = T("status.ready");
        }

        // コンテキストメニュー
        _ctxLocalUpload.Text = T("ctx.local.upload");
        _ctxLocalClearSelection.Text = T("ctx.clear_selection");
        _ctxLocalExtractZip.Text = T("ctx.local.extract_zip");
        _ctxLocalDelete.Text = T("ctx.local.delete");
        _ctxLocalExplorer.Text = T("ctx.local.explorer");
        _ctxLocalMkdir.Text = T("ctx.local.mkdir");
        _ctxLocalRefresh.Text = T("ctx.refresh");

        _ctxRemoteDownload.Text = T("ctx.remote.download");
        _ctxRemoteClearSelection.Text = T("ctx.clear_selection");
        _ctxRemoteMkdir.Text = T("ctx.remote.mkdir");
        _ctxRemoteRename.Text = T("ctx.remote.rename");
        _ctxRemoteChmod.Text = T("ctx.remote.chmod");
        _ctxRemoteDelete.Text = T("ctx.remote.delete");
        _ctxRemoteCopyPath.Text = T("ctx.remote.copy_path");
        _ctxRemoteRefresh.Text = T("ctx.refresh");

        // ツールチップ
        _toolTip.SetToolTip(_chkEnableFilter, T("tip.filter_check"));
        _toolTip.SetToolTip(_txtFilterFolder, T("tip.filter_text"));
        _chkAutoTurbo.Text = T("action.auto_turbo");
        _toolTip.SetToolTip(_chkAutoTurbo, T("tip.auto_turbo"));
        _chkAutoCompression.Text = T("action.auto_compression");
        _toolTip.SetToolTip(_chkAutoCompression, T("tip.auto_compression"));
        _chkAutoPipeline.Text = T("action.auto_pipeline");
        _toolTip.SetToolTip(_chkAutoPipeline, T("tip.auto_pipeline"));
        _chkAutoCommand2.Text = T("action.auto_command2");
        _toolTip.SetToolTip(_chkAutoCommand2, T("tip.auto_command2"));
        _chkAutoRecoveryStrict.Text = T("action.auto_recovery_strict");
        _toolTip.SetToolTip(_chkAutoRecoveryStrict, T("tip.auto_recovery_strict"));
        _toolTip.SetToolTip(_numWorkers, T("tip.workers_dynamic"));
        _toolTip.SetToolTip(_chkSkipSameSize, T("tip.skip_same"));
        _chkConfirmBeforeUpload.Text = T("action.confirm_before_upload");
        _toolTip.SetToolTip(_chkConfirmBeforeUpload, T("tip.confirm_before_upload"));
        _toolTip.SetToolTip(_btnPreview, T("tip.preview"));
        _toolTip.SetToolTip(_chkUploadBackup, T("tip.backup_check"));
        _toolTip.SetToolTip(_txtUploadBackupDir, T("tip.backup_dir"));
        _toolTip.SetToolTip(_btnUploadBackupBrowse, T("tip.backup_browse"));
        _toolTip.SetToolTip(_btnUploadBackupOpen, T("tip.backup_open"));
        _toolTip.SetToolTip(_btnUpload, T("tip.upload_btn"));
        _toolTip.SetToolTip(_btnDownload, T("tip.download_btn"));
        _toolTip.SetToolTip(_btnTogglePass, T("tip.toggle_pass"));
        _toolTip.SetToolTip(_txtBookmarkSearch, T("tip.bm_search"));
        _toolTip.SetToolTip(_cmbBookmarks, T("tip.bm_combo"));
        _toolTip.SetToolTip(_btnSaveBookmark, T("tip.bm_save"));
        _toolTip.SetToolTip(_cmbEncryption, T("tip.encryption"));
        _toolTip.SetToolTip(_txtLocalPath, T("tip.local_path"));
        _toolTip.SetToolTip(_lblLocalTitle, T("tip.local_list"));

        // 表示済みリストの「種類」列テキストも即時翻訳反映し、カラム幅を再最適化
        RetranslateListViewTypeLabels(_lvLocal);
        RetranslateListViewTypeLabels(_lvRemote);
        AdjustFileListColumns(_lvLocal);
        AdjustFileListColumns(_lvRemote);
        AdjustFailedListColumns();

        UpdateLocalSummary();
        UpdateRemoteSummary();
        UpdateBookmarkCountIndicator(_cmbBookmarks.Items.Count, !string.IsNullOrWhiteSpace(_txtBookmarkSearch.Text));
        UpdateConnectionBadge(_lastConnectionState);
    }

    private static void RetranslateListViewTypeLabels(ListView lv)
    {
        if (lv.Items.Count == 0) return;
        string parentTxt = T("type.parent");
        string folderTxt = T("type.folder");
        string fileTxt = T("type.file");

        lv.BeginUpdate();
        try
        {
            foreach (ListViewItem? item in lv.Items)
            {
                if (item == null || item.SubItems.Count <= 3) continue;
                if (ReferenceEquals(item.Tag, ParentDirectorySentinel.Instance))
                    item.SubItems[3].Text = parentTxt;
                else if (item.ImageIndex == 1 || item.SubItems[3].Tag is true)
                    item.SubItems[3].Text = folderTxt;
                else
                    item.SubItems[3].Text = fileTxt;
            }
        }
        finally
        {
            lv.EndUpdate();
        }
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

    private static void ReplaceToolStripImage(ToolStripItem? item, Image newImage)
    {
        if (item == null)
        {
            newImage.Dispose();
            return;
        }
        var old = item.Image;
        item.Image = newImage;
        old?.Dispose();
    }

    private void ApplyTheme(UiTheme t)
    {
        _theme = t;
        bool isDark = t.Name == "Dark";

        BackColor = t.BgWindow;
        ForeColor = t.TextPrimary;

        var menuRenderer = new ToolStripProfessionalRenderer(new ThemedColorTable(t));
        _menuStrip.Renderer = menuRenderer;
        _menuStrip.BackColor = t.BgPanel;
        _menuStrip.ForeColor = t.TextPrimary;
        ApplyMenuItemColors(_menuStrip.Items, t.TextPrimary);

        // 上部メニューバーの太陽・月・地球アイコンを高DPI対応サイズでテーマ状態に合わせて更新
        int iconSize = Math.Clamp((int)Math.Round(16.0 * DeviceDpi / 96.0), 16, 32);
        ReplaceToolStripImage(_tsbLightTheme, ThemeManager.CreateSunIcon(isDark, !isDark, iconSize));
        ReplaceToolStripImage(_tsbDarkTheme, ThemeManager.CreateMoonIcon(isDark, isDark, iconSize));
        ReplaceToolStripImage(_tsddLang, ThemeManager.CreateGlobeIcon(isDark, iconSize));

        _tsbLightTheme.Checked = !isDark;
        _tsbDarkTheme.Checked = isDark;
        _miViewThemeLight.Checked = !isDark;
        _miViewThemeDark.Checked = isDark;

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

        _statusStrip.Renderer = menuRenderer;
        _statusStrip.BackColor = t.BgSubPanel;
        _statusStrip.ForeColor = t.TextSecondary;
        _sslConn.ForeColor = t.TextPrimary;
        _sslHost.ForeColor = t.TextSecondary;
        _sslHint.ForeColor = t.TextSecondary;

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

        foreach (Control c in new Control[] { _txtBookmarkSearch, _cmbBookmarks, _txtHost, _numPort, _txtUser, _txtPass, _cmbEncryption, _txtSftpKeyPath, _txtWebDavBasePath, _txtS3Bucket, _cmbS3Region, _txtS3SessionToken, _txtFilterFolder, _numWorkers, _txtUploadBackupDir, _cmbRemoteArchiveMode, _txtRemoteArchiveTrashDir, _txtLocalPath, _txtLocalSearch, _txtRemotePath, _txtRemoteSearch, _cmbDiffFilter })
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

        _bmManageMenu.Renderer = menuRenderer;
        _bmManageMenu.BackColor = t.BgPanel;
        _bmManageMenu.ForeColor = t.TextPrimary;
        ApplyMenuItemColors(_bmManageMenu.Items, t.TextPrimary);
        UpdateBookmarkCountIndicator(_cmbBookmarks.Items.Count, !string.IsNullOrWhiteSpace(_txtBookmarkSearch.Text));
        UpdateConnectionBadge(_engine.IsConnected ? "Connected" : _lastConnectionState);
        UpdateConnectionSecurityFlagsUi();
        UpdateTransferSettingsSummary();
        UpdateFailedAlertBadgeUi();
        RefreshDiffLegendUi();
        RenderLocalList();
        RenderRemoteList();
        SyncActionMenuStates();
        AdjustFileListColumns(_lvLocal);
        AdjustFileListColumns(_lvRemote);
        AdjustFailedListColumns();
    }

    private static void ApplyMenuItemColors(ToolStripItemCollection items, Color foreColor)
    {
        foreach (ToolStripItem item in items)
        {
            item.ForeColor = foreColor;
            if (item is ToolStripDropDownItem ddi && ddi.DropDownItems.Count > 0)
            {
                ApplyMenuItemColors(ddi.DropDownItems, foreColor);
            }
        }
    }

    private void UpdateFilterUiState()
    {
        bool enabled = _chkEnableFilter.Checked;
        _txtFilterFolder.Enabled = enabled;
        var parsed = enabled ? FtpTransferEngine.ParseFilterFolderNames(_txtFilterFolder.Text) : null;
        string filterLabel = parsed != null && parsed.Count > 0 ? string.Join("/", parsed) : "";
        if (filterLabel.Length > 20) filterLabel = filterLabel[..19] + "…";
        _btnDownload.Text = enabled && !string.IsNullOrEmpty(filterLabel)
            ? T("action.download_filtered", filterLabel)
            : T("action.download");
        UpdateTransferSettingsSummary();
    }

    private RemoteOldFileArchiveMode GetSelectedRemoteArchiveMode()
    {
        int idx = _cmbRemoteArchiveMode.SelectedIndex;
        if (idx >= 0 && idx <= 2) return (RemoteOldFileArchiveMode)idx;
        return _settings.RemoteOldFileArchiveMode;
    }

    private string GetCurrentRemoteArchiveTrashDirOrDefault()
    {
        string raw = _txtRemoteArchiveTrashDir.Text.Trim();
        return string.IsNullOrWhiteSpace(raw) ? FtpTransferEngine.DefaultRemoteArchiveTrashDir : raw;
    }

    private void UpdateUploadBackupUiState()
    {
        bool enabled = _chkUploadBackup.Checked;
        bool busy = _isTransferring || _isConnecting || _isRecoveryOperationRunning || _isRemoteMutationRunning || _isLocalZipExtracting;
        _txtUploadBackupDir.Enabled = enabled && !busy;
        _btnUploadBackupBrowse.Enabled = !busy;
        string dir = _txtUploadBackupDir.Text.Trim();
        bool hasDir = !string.IsNullOrWhiteSpace(dir);
        _btnUploadBackupOpen.Enabled = hasDir;
        if (_miCmdUploadBackup != null) _miCmdUploadBackup.Checked = enabled;
        if (_miCmdOpenBackupDir != null) _miCmdOpenBackupDir.Enabled = hasDir;
        ThemeManager.StyleButton(_btnUploadBackupBrowse, _theme);
        ThemeManager.StyleButton(_btnUploadBackupOpen, _theme);

        // v1.2.0: サーバー側旧ファイル自動保存 UI 状態同期
        var archMode = GetSelectedRemoteArchiveMode();
        bool isTrashMode = archMode == RemoteOldFileArchiveMode.MoveToTrashDir;
        bool remoteReady = IsRemoteViewBoundToActiveSession();
        _cmbRemoteArchiveMode.Enabled = !busy;
        _txtRemoteArchiveTrashDir.Enabled = isTrashMode && !busy;
        _btnRemoteArchiveSettings.Enabled = !busy;
        _btnOpenRemoteTrash.Enabled = !busy && remoteReady && !string.IsNullOrWhiteSpace(GetCurrentRemoteArchiveTrashDirOrDefault());
        if (_miCmdRemoteArchiveSettings != null) _miCmdRemoteArchiveSettings.Enabled = !busy;
        if (_miCmdOpenRemoteTrash != null) _miCmdOpenRemoteTrash.Enabled = _btnOpenRemoteTrash.Enabled;
        ThemeManager.StyleButton(_btnRemoteArchiveSettings, _theme);
        ThemeManager.StyleButton(_btnOpenRemoteTrash, _theme);
        UpdateTransferSettingsSummary();
    }

    private bool TryPrepareRemoteArchiveConfig(out RemoteOldFileArchiveConfig? remoteArchiveConfig, string? targetRemoteRoot = null)
    {
        remoteArchiveConfig = null;
        var mode = GetSelectedRemoteArchiveMode();
        if (mode == RemoteOldFileArchiveMode.Off)
        {
            return true;
        }

        string trashDir = FtpTransferEngine.DefaultRemoteArchiveTrashDir;
        if (mode == RemoteOldFileArchiveMode.MoveToTrashDir)
        {
            string rawTrash = _txtRemoteArchiveTrashDir.Text.Trim();
            try
            {
                trashDir = FtpTransferEngine.ValidateAndNormalizeRemoteArchiveTrashDir(rawTrash);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, T("remote_archive.trash_invalid", ex.Message), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            if (!string.IsNullOrWhiteSpace(targetRemoteRoot) &&
                (FtpTransferEngine.IsRemotePathUnderDirectory(targetRemoteRoot, trashDir) ||
                 (targetRemoteRoot != "/" && FtpTransferEngine.IsRemotePathUnderDirectory(trashDir, targetRemoteRoot))))
            {
                MessageBox.Show(this, T("remote_archive.cyclic_blocked", targetRemoteRoot, trashDir), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            if (_engine.ActiveConnectionInfo is { } activeS3 &&
                activeS3.Encryption.IsS3() &&
                string.IsNullOrWhiteSpace(activeS3.S3Bucket) &&
                trashDir.Split('/', StringSplitOptions.RemoveEmptyEntries).Length < 2)
            {
                MessageBox.Show(this, T("remote_archive.s3_bucket_required_for_trash", trashDir), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            _suppressBackupEvents = true;
            try { _txtRemoteArchiveTrashDir.Text = trashDir; }
            finally { _suppressBackupEvents = false; }
        }

        if (!EnsureRemoteArchiveSecurityAcknowledged(mode, trashDir, requireActiveConnection: true))
        {
            return false;
        }

        _settings.RemoteOldFileArchiveMode = mode;
        if (mode == RemoteOldFileArchiveMode.MoveToTrashDir)
        {
            _settings.RemoteArchiveTrashDir = trashDir;
        }
        AppSettingsManager.Save(_settings);

        remoteArchiveConfig = new RemoteOldFileArchiveConfig(mode, trashDir);
        return true;
    }

    private EncryptionOption GetSelectedEncryptionOption()
        => (EncryptionOption)Math.Clamp(_cmbEncryption.SelectedIndex < 0 ? 0 : _cmbEncryption.SelectedIndex, 0, 7);

    private string GetEffectiveHostInput(EncryptionOption enc)
    {
        string rawHost = _txtHost.Text.Trim();
        if (string.IsNullOrWhiteSpace(rawHost) && enc.IsS3())
        {
            string reg = string.IsNullOrWhiteSpace(_cmbS3Region.Text) ? "ap-northeast-1" : _cmbS3Region.Text.Trim();
            return $"s3.{reg}.amazonaws.com";
        }
        return rawHost;
    }

    private FtpTransferEngine.ConnectionResolutionResult BuildConnectionResolutionFromUi()
    {
        var enc = GetSelectedEncryptionOption();
        return _connExplicitState.Resolve(
            rawHost: GetEffectiveHostInput(enc),
            port: (int)_numPort.Value,
            user: _txtUser.Text,
            password: _txtPass.Text,
            encryption: enc,
            allowInvalidCert: _chkAllowInvalidCert.Checked,
            sftpPrivateKeyPath: _txtSftpKeyPath.Text,
            webDavBasePath: _txtWebDavBasePath.Text,
            s3Bucket: _txtS3Bucket.Text,
            s3Region: _cmbS3Region.Text,
            s3ForcePathStyle: _chkS3ForcePathStyle.Checked,
            s3UseHttp: _chkS3UseHttp.Checked,
            s3SessionToken: _txtS3SessionToken.Text);
    }

    private FtpConnectionInfo BuildConnectionInfoFromUi()
        => BuildConnectionResolutionFromUi().Info;

    private void UpdateProtocolOptionsUiState(bool updateDefaultPort)
    {
        var enc = GetSelectedEncryptionOption();

        if (updateDefaultPort && !_suppressEncryptionPortHint)
        {
            int curPort = (int)_numPort.Value;
            if (EncryptionOptionExtensions.IsStandardDefaultPort(curPort))
            {
                _suppressExplicitAdvancedEvents = true;
                try
                {
                    _numPort.Value = enc.GetDefaultPort(_chkS3UseHttp.Checked);
                    _connExplicitState.OnPortResetToDefault();
                }
                finally { _suppressExplicitAdvancedEvents = false; }
            }
        }

        bool isSftp = enc.IsSftp();
        bool isWebDav = enc.IsWebDav();
        bool isS3 = enc.IsS3();

        if (isS3)
        {
            _lblHost.Text = T("bar.host_s3");
            _txtHost.PlaceholderText = T("bar.host_s3_ph");
            _lblUser.Text = T("bar.user_s3");
            _txtUser.PlaceholderText = T("bar.user_s3_ph");
            _lblPass.Text = T("bar.pass_s3");
            _txtPass.PlaceholderText = T("bar.pass_s3_ph");
            _chkAllowInvalidCert.Text = T("bar.allow_cert");
        }
        else if (isSftp)
        {
            _lblHost.Text = T("bar.host");
            _txtHost.PlaceholderText = T("bar.host_sftp_ph");
            _lblUser.Text = T("bar.user");
            _txtUser.PlaceholderText = T("bar.user_ph");
            _lblPass.Text = T("bar.pass_sftp");
            _txtPass.PlaceholderText = T("bar.pass_sftp_ph");
            _chkAllowInvalidCert.Text = T("bar.allow_sftp_hostkey");
        }
        else if (isWebDav)
        {
            _lblHost.Text = T("bar.host");
            _txtHost.PlaceholderText = T("bar.host_webdav_ph");
            _lblUser.Text = T("bar.user");
            _txtUser.PlaceholderText = T("bar.user_ph");
            _lblPass.Text = T("bar.pass");
            _txtPass.PlaceholderText = T("bar.pass_ph");
            _chkAllowInvalidCert.Text = T("bar.allow_cert");
        }
        else
        {
            _lblHost.Text = T("bar.host");
            _txtHost.PlaceholderText = T("bar.host_ph");
            _lblUser.Text = T("bar.user");
            _txtUser.PlaceholderText = T("bar.user_ph");
            _lblPass.Text = T("bar.pass");
            _txtPass.PlaceholderText = T("bar.pass_ph");
            _chkAllowInvalidCert.Text = T("bar.allow_cert");
        }

        bool showBar = isSftp || isWebDav || isS3;
        _protocolBar.SuspendLayout();
        try
        {
            _lblSftpKey.Visible = isSftp;
            _txtSftpKeyPath.Visible = isSftp;
            _btnSftpKeyBrowse.Visible = isSftp;
            _btnSftpKeyClear.Visible = isSftp;
            _btnSftpKnownHosts.Visible = isSftp;

            _lblWebDavBase.Visible = isWebDav;
            _txtWebDavBasePath.Visible = isWebDav;
            _lblWebDavHint.Visible = isWebDav;

            _lblS3Bucket.Visible = isS3;
            _txtS3Bucket.Visible = isS3;
            _lblS3Region.Visible = isS3;
            _cmbS3Region.Visible = isS3;
            _chkS3ForcePathStyle.Visible = isS3;
            _chkS3UseHttp.Visible = isS3;
            _lblS3Token.Visible = isS3;
            _txtS3SessionToken.Visible = isS3;

            _protocolBar.Visible = showBar;
        }
        finally
        {
            _protocolBar.ResumeLayout(true);
        }
        SyncWorkersMaxForProtocol(enc);
        UpdateConnectionSecurityFlagsUi();
        UpdateTransferSettingsSummary();
    }

    private void SyncWorkersMaxForProtocol(EncryptionOption enc)
    {
        int newMax = TransferConcurrencyPolicy.GetMaxWorkersForProtocol(enc);
        _suppressWorkersWarn = true;
        try
        {
            if ((int)_numWorkers.Value > newMax) _numWorkers.Value = newMax;
            _numWorkers.Maximum = newMax;
            _lastConfirmedWorkers = Math.Min(_lastConfirmedWorkers, newMax);
            _numWorkers.Enabled = !_chkAutoTurbo.Checked && !_isTransferring;
        }
        finally { _suppressWorkersWarn = false; }
    }

    private void BrowseSftpPrivateKey()
    {
        using var ofd = new OpenFileDialog
        {
            Title = T("proto.sftp_key_browse_title"),
            Filter = T("proto.sftp_key_filter"),
            CheckFileExists = true
        };
        string cur = _txtSftpKeyPath.Text.Trim();
        if (!string.IsNullOrEmpty(cur))
        {
            string? dir = Path.GetDirectoryName(cur);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) ofd.InitialDirectory = dir;
        }
        else
        {
            string sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
            if (Directory.Exists(sshDir)) ofd.InitialDirectory = sshDir;
        }
        if (ofd.ShowDialog(this) == DialogResult.OK)
        {
            _txtSftpKeyPath.Text = ofd.FileName;
        }
    }

    private bool ConfirmSftpHostKeyOnUi(SftpHostKeyPromptInfo info)
    {
        bool Ask()
        {
            var dr = MessageBox.Show(
                this,
                T("sftp.hostkey_confirm_body", info.Host, info.Port, info.Algorithm, info.FingerprintSha256),
                T("sftp.hostkey_confirm_title"),
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);
            return dr == DialogResult.Yes;
        }

        if (InvokeRequired)
        {
            return (bool)Invoke(new Func<bool>(Ask));
        }
        return Ask();
    }

    private Task<bool> ConfirmPlaintextFallbackOnUiAsync(AutoFtpPlaintextFallbackPromptInfo info)
    {
        bool Ask()
        {
            var dr = MessageBox.Show(
                this,
                T("msg.auto_plaintext_fallback_body", info.LastEncryptedMethod, info.Host, info.Port, info.EncryptedFailureReason),
                T("msg.auto_plaintext_fallback_title"),
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);
            return dr == DialogResult.Yes;
        }

        if (InvokeRequired)
        {
            return Task.FromResult((bool)Invoke(new Func<bool>(Ask)));
        }
        return Task.FromResult(Ask());
    }

    private void ShowSftpKnownHostsDialog()
    {
        using var dlg = new Form
        {
            Text = T("sftp.known_hosts_title"),
            AutoScaleMode = AutoScaleMode.Dpi,
            ClientSize = new Size(ScaleDpi(760), ScaleDpi(420)),
            MinimumSize = new Size(ScaleDpi(600), ScaleDpi(320)),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.Sizable,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = _theme.BgWindow,
            ForeColor = _theme.TextPrimary,
            Font = Font
        };

        ApplyResponsiveDialogBounds(dlg, 760, 420, 460, 300);
        var lblDesc = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            MaximumSize = new Size(Math.Max(ScaleDpi(320), dlg.ClientSize.Width - ScaleDpi(24)), 0),
            Padding = new Padding(ScaleDpi(12), ScaleDpi(10), ScaleDpi(12), ScaleDpi(8)),
            Text = T("sftp.known_hosts_desc"),
            ForeColor = _theme.TextSecondary
        };
        dlg.SizeChanged += (_, _) => lblDesc.MaximumSize = new Size(Math.Max(ScaleDpi(240), dlg.ClientSize.Width - ScaleDpi(24)), 0);

        var lv = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            BackColor = _theme.BgList,
            ForeColor = _theme.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle
        };
        lv.Columns.Add(T("sftp.col_host"), 190);
        lv.Columns.Add(T("sftp.col_port"), 65);
        lv.Columns.Add(T("sftp.col_algo"), 120);
        lv.Columns.Add(T("sftp.col_fp"), 340);

        void ReloadList()
        {
            lv.BeginUpdate();
            try
            {
                lv.Items.Clear();
                foreach (var entry in SftpKnownHostsStore.GetAll())
                {
                    var item = new ListViewItem(entry.Host) { Tag = entry };
                    item.SubItems.Add(entry.Port.ToString());
                    item.SubItems.Add(entry.Algorithm);
                    item.SubItems.Add(entry.FingerprintSha256);
                    lv.Items.Add(item);
                }
            }
            finally
            {
                lv.EndUpdate();
            }
        }

        var btnPanel = CreateDialogButtonPanel(new Padding(ScaleDpi(10), ScaleDpi(8), ScaleDpi(12), ScaleDpi(8)), _theme.BgWindow);
        var btnClose = CreateDialogButton(T("common.close"), padH: 14);
        var btnDelete = CreateDialogButton(T("sftp.known_hosts_remove"), padH: 12);
        btnClose.DialogResult = DialogResult.OK;
        ThemeManager.StyleButton(btnClose, _theme);
        ThemeManager.StyleButton(btnDelete, _theme, _theme.AccentDanger);
        btnDelete.Enabled = false;

        lv.SelectedIndexChanged += (_, _) =>
        {
            btnDelete.Enabled = lv.SelectedItems.Count > 0;
            ThemeManager.StyleButton(btnDelete, _theme, _theme.AccentDanger);
        };
        btnDelete.Click += (_, _) =>
        {
            if (lv.SelectedItems.Count == 0 || lv.SelectedItems[0].Tag is not SftpKnownHostEntry sel) return;
            if (MessageBox.Show(this, T("sftp.known_hosts_remove_confirm", sel.Host, sel.Port), T("sftp.known_hosts_title"),
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
            {
                SftpKnownHostsStore.Remove(sel.Host, sel.Port);
                ReloadList();
                btnDelete.Enabled = false;
            }
        };

        btnPanel.Controls.Add(btnClose);
        btnPanel.Controls.Add(btnDelete);

        dlg.Controls.Add(lv);
        dlg.Controls.Add(lblDesc);
        dlg.Controls.Add(btnPanel);
        dlg.CancelButton = btnClose;

        ReloadList();
        dlg.ShowDialog(this);
    }

    private (string ResourceKey, string DisplayLabel) GetCurrentRemoteArchiveAckTarget(bool requireActiveConnection)
    {
        if (_engine.IsConfigured && _engine.ActiveConnectionInfo is { } activeConn)
        {
            string rk = FtpTransferEngine.BuildResourceKey(activeConn);
            string display = FtpTransferEngine.FormatConnectionDisplay(activeConn);
            return (rk, display);
        }
        if (requireActiveConnection)
        {
            return ("", T("remote_archive.risk_target_unset"));
        }

        var uiInfo = BuildConnectionInfoFromUi();
        if (!string.IsNullOrWhiteSpace(uiInfo.Host))
        {
            string rk = FtpTransferEngine.BuildResourceKey(uiInfo);
            string display = FtpTransferEngine.FormatConnectionDisplay(uiInfo);
            return (rk, display);
        }

        return ("", T("remote_archive.risk_target_unset"));
    }

    /// <summary>
    /// P1-01 / P2-02 (v1.2.0): Web公開フォルダにおける旧ファイル（.bak / 公開ルート内ごみ箱）の情報漏洩・意図しない実行リスクを
    /// FTP接続先(ResourceKey)・退避先パス（大文字小文字区別）単位で明示確認し、異なるサーバーへ確認結果を引き継がない。
    /// </summary>
    private bool EnsureRemoteArchiveSecurityAcknowledged(
        RemoteOldFileArchiveMode mode,
        string? trashDir,
        bool requireActiveConnection = false)
    {
        var (resourceKey, displayTarget) = GetCurrentRemoteArchiveAckTarget(requireActiveConnection);
        _settings.AcknowledgedRemoteArchiveScopes ??= new List<string>();

        string? effectiveAckTrash = trashDir;
        if (mode == RemoteOldFileArchiveMode.MoveToTrashDir && !string.IsNullOrWhiteSpace(trashDir))
        {
            var ackInfo = _engine.IsConfigured && _engine.ActiveConnectionInfo != null
                ? _engine.ActiveConnectionInfo
                : BuildConnectionInfoFromUi();
            try
            {
                string normLocalTrash = FtpTransferEngine.ValidateAndNormalizeRemoteArchiveTrashDir(trashDir);
                effectiveAckTrash = FtpTransferEngine.ToCanonicalRemotePath(ackInfo, normLocalTrash);
            }
            catch { }
        }

        if (!FtpTransferEngine.RequiresRemoteArchiveSecurityConfirmation(
                resourceKey, mode, effectiveAckTrash, _settings.AcknowledgedRemoteArchiveScopes))
        {
            return true;
        }

        string message;
        string? normTrash = null;
        if (mode == RemoteOldFileArchiveMode.RenameInPlace)
        {
            message = T("remote_archive.risk_confirm_rename", displayTarget);
        }
        else
        {
            normTrash = FtpTransferEngine.ValidateAndNormalizeRemoteArchiveTrashDir(
                string.IsNullOrWhiteSpace(trashDir) ? FtpTransferEngine.DefaultRemoteArchiveTrashDir : trashDir);
            message = T("remote_archive.risk_confirm_trash", displayTarget, normTrash);
        }

        var dr = MessageBox.Show(
            this,
            message,
            T("remote_archive.risk_confirm_title"),
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (dr != DialogResult.Yes)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(resourceKey))
        {
            string scopeKey = FtpTransferEngine.BuildRemoteArchiveAckScopeKey(resourceKey, mode, effectiveAckTrash ?? normTrash);
            if (!string.IsNullOrEmpty(scopeKey) &&
                !_settings.AcknowledgedRemoteArchiveScopes.Contains(scopeKey, StringComparer.Ordinal))
            {
                _settings.AcknowledgedRemoteArchiveScopes.Add(scopeKey);
            }
            AppSettingsManager.Save(_settings);
        }
        return true;
    }

    private void ShowRemoteArchiveSettingsDialog()
    {
        using var dlg = new Form
        {
            Text = T("remote_archive.dlg_title"),
            AutoScaleMode = AutoScaleMode.Dpi,
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.Sizable,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = _theme.BgWindow,
            ForeColor = _theme.TextPrimary,
            Font = Font,
            Padding = new Padding(ScaleDpi(14))
        };
        if (_appIcon != null) dlg.Icon = _appIcon;
        ApplyResponsiveDialogBounds(dlg, 620, 440, 420, 300);

        var bodyScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = _theme.BgWindow };
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 5
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 5; i++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var lblDesc = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(575, 0),
            Text = T("remote_archive.dlg_desc"),
            ForeColor = _theme.TextSecondary,
            Margin = new Padding(0, 0, 0, 10)
        };

        var modePanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = _theme.BgPanel,
            Padding = new Padding(10, 8, 10, 8),
            Margin = new Padding(0, 0, 0, 8)
        };

        var currentMode = GetSelectedRemoteArchiveMode();
        var rbOff = new RadioButton
        {
            AutoSize = true,
            Text = T("remote_archive.radio_off"),
            ForeColor = _theme.TextPrimary,
            Checked = currentMode == RemoteOldFileArchiveMode.Off,
            Margin = new Padding(2, 3, 2, 3)
        };
        var rbRename = new RadioButton
        {
            AutoSize = true,
            Text = T("remote_archive.radio_rename"),
            ForeColor = _theme.TextPrimary,
            Checked = currentMode == RemoteOldFileArchiveMode.RenameInPlace,
            Margin = new Padding(2, 3, 2, 3)
        };
        var rbTrash = new RadioButton
        {
            AutoSize = true,
            Text = T("remote_archive.radio_trash"),
            ForeColor = _theme.TextPrimary,
            Checked = currentMode == RemoteOldFileArchiveMode.MoveToTrashDir,
            Margin = new Padding(2, 3, 2, 3)
        };
        modePanel.Controls.AddRange(new Control[] { rbOff, rbRename, rbTrash });

        var trashRow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            AutoSize = true,
            Margin = new Padding(0, 2, 0, 8)
        };
        trashRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        trashRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        trashRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var lblTrash = new Label
        {
            Text = T("remote_archive.trash_dir_label"),
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 5, 8, 0)
        };
        var txtTrash = new TextBox
        {
            Text = GetCurrentRemoteArchiveTrashDirOrDefault(),
            Dock = DockStyle.Fill,
            BackColor = _theme.BgInput,
            ForeColor = _theme.TextPrimary
        };
        var btnDefault = CreateButton(T("remote_archive.reset_default"), padH: 8);
        ThemeManager.StyleButton(btnDefault, _theme);
        btnDefault.Click += (_, _) => txtTrash.Text = FtpTransferEngine.DefaultRemoteArchiveTrashDir;
        trashRow.Controls.Add(lblTrash, 0, 0);
        trashRow.Controls.Add(txtTrash, 1, 0);
        trashRow.Controls.Add(btnDefault, 2, 0);

        var previewPanel = new Panel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            BackColor = _theme.BgSubPanel,
            Padding = new Padding(10, 8, 10, 8),
            Margin = new Padding(0, 0, 0, 8)
        };
        var lblPreview = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(555, 0),
            ForeColor = _theme.TextPrimary
        };
        previewPanel.Controls.Add(lblPreview);

        var lblTip = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(575, 0),
            Text = T("remote_archive.security_tip"),
            ForeColor = _theme.TextSecondary,
            Margin = new Padding(0, 0, 0, 10)
        };

        var btnPanel = CreateDialogButtonPanel(new Padding(0, ScaleDpi(10), 0, ScaleDpi(2)), _theme.BgWindow);
        var btnCancel = CreateDialogButton(T("common.cancel"), padH: 14);
        var btnOk = CreateDialogButton(T("common.ok"), bold: true, padH: 14);
        btnCancel.DialogResult = DialogResult.Cancel;
        btnOk.DialogResult = DialogResult.OK;
        ThemeManager.StyleButton(btnCancel, _theme);
        ThemeManager.StyleButton(btnOk, _theme, _theme.AccentPrimary);
        btnPanel.Controls.Add(btnCancel);
        btnPanel.Controls.Add(btnOk);

        string sampleRemoteDir = IsRemoteViewBoundToActiveSession() && !string.IsNullOrWhiteSpace(_remoteLoadedPath)
            ? _remoteLoadedPath.TrimEnd('/')
            : "/public_html";
        string sampleRemoteFile = string.IsNullOrEmpty(sampleRemoteDir) || sampleRemoteDir == "/"
            ? "/index.php"
            : $"{sampleRemoteDir}/index.php";

        void RefreshPreview()
        {
            var m = rbRename.Checked
                ? RemoteOldFileArchiveMode.RenameInPlace
                : (rbTrash.Checked ? RemoteOldFileArchiveMode.MoveToTrashDir : RemoteOldFileArchiveMode.Off);
            txtTrash.Enabled = m == RemoteOldFileArchiveMode.MoveToTrashDir;
            btnDefault.Enabled = m == RemoteOldFileArchiveMode.MoveToTrashDir;

            if (m == RemoteOldFileArchiveMode.Off)
            {
                lblPreview.ForeColor = _theme.TextSecondary;
                lblPreview.Text = T("remote_archive.preview_off");
                btnOk.Enabled = true;
            }
            else if (m == RemoteOldFileArchiveMode.RenameInPlace)
            {
                string dest = FtpTransferEngine.BuildRemoteArchiveCandidatePath(
                    sampleRemoteFile, new RemoteOldFileArchiveConfig(m), "20261208_195730");
                lblPreview.ForeColor = _theme.TextPrimary;
                lblPreview.Text = T("remote_archive.preview_example", sampleRemoteFile, dest);
                btnOk.Enabled = true;
            }
            else
            {
                try
                {
                    string normTrash = FtpTransferEngine.ValidateAndNormalizeRemoteArchiveTrashDir(txtTrash.Text);
                    // v1.2.0: ごみ箱フォルダ自体を閲覧中に設定画面を開いた場合でも誤ってエラー扱いにならないよう、
                    // プレビュー用のサンプルパスのみ退避フォルダ外のパスへ自動フォールバックする
                    string previewSample = sampleRemoteFile;
                    if (FtpTransferEngine.IsRemotePathUnderDirectory(previewSample, normTrash) ||
                        FtpTransferEngine.IsRemotePathUnderDirectory(normTrash, previewSample))
                    {
                        previewSample = FtpTransferEngine.IsRemotePathUnderDirectory("/public_html/index.php", normTrash) ||
                                        FtpTransferEngine.IsRemotePathUnderDirectory(normTrash, "/public_html/index.php")
                            ? "/site/index.php"
                            : "/public_html/index.php";
                    }
                    string dest = FtpTransferEngine.BuildRemoteArchiveCandidatePath(
                        previewSample, new RemoteOldFileArchiveConfig(m, normTrash), "20261208_195730");
                    lblPreview.ForeColor = _theme.TextPrimary;
                    lblPreview.Text = T("remote_archive.preview_example", previewSample, dest);
                    btnOk.Enabled = true;
                }
                catch (Exception ex)
                {
                    lblPreview.ForeColor = _theme.AccentDanger;
                    lblPreview.Text = T("remote_archive.preview_error", ex.Message);
                    btnOk.Enabled = false;
                }
            }
            ThemeManager.StyleButton(btnOk, _theme, _theme.AccentPrimary);
        }

        rbOff.CheckedChanged += (_, _) => RefreshPreview();
        rbRename.CheckedChanged += (_, _) => RefreshPreview();
        rbTrash.CheckedChanged += (_, _) => RefreshPreview();
        txtTrash.TextChanged += (_, _) => RefreshPreview();
        RefreshPreview();

        root.Controls.Add(lblDesc, 0, 0);
        root.Controls.Add(modePanel, 0, 1);
        root.Controls.Add(trashRow, 0, 2);
        root.Controls.Add(previewPanel, 0, 3);
        root.Controls.Add(lblTip, 0, 4);
        bodyScroll.Controls.Add(root);

        dlg.Controls.Add(bodyScroll);
        dlg.Controls.Add(btnPanel);
        AttachDialogWrapTracking(dlg, bodyScroll, lblDesc, rbOff, rbRename, rbTrash, lblPreview, lblTip);
        dlg.AcceptButton = btnOk;
        dlg.CancelButton = btnCancel;

        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        var chosenMode = rbRename.Checked
            ? RemoteOldFileArchiveMode.RenameInPlace
            : (rbTrash.Checked ? RemoteOldFileArchiveMode.MoveToTrashDir : RemoteOldFileArchiveMode.Off);
        string chosenTrash = chosenMode == RemoteOldFileArchiveMode.MoveToTrashDir
            ? FtpTransferEngine.ValidateAndNormalizeRemoteArchiveTrashDir(txtTrash.Text)
            : GetCurrentRemoteArchiveTrashDirOrDefault();

        if (!EnsureRemoteArchiveSecurityAcknowledged(chosenMode, chosenTrash))
        {
            return;
        }

        _suppressBackupEvents = true;
        try
        {
            _cmbRemoteArchiveMode.SelectedIndex = (int)chosenMode;
            _txtRemoteArchiveTrashDir.Text = chosenTrash;
        }
        finally
        {
            _suppressBackupEvents = false;
        }

        _settings.RemoteOldFileArchiveMode = chosenMode;
        _settings.RemoteArchiveTrashDir = chosenTrash;
        AppSettingsManager.Save(_settings);
        UpdateUploadBackupUiState();
    }

    private async Task OpenRemoteArchiveTrashDirAsync()
    {
        if (!IsRemoteViewBoundToActiveSession() || _isTransferring || _isConnecting || _isRecoveryOperationRunning || _isRemoteMutationRunning || _isLocalZipExtracting)
        {
            return;
        }

        string trashDir;
        try
        {
            trashDir = FtpTransferEngine.ValidateAndNormalizeRemoteArchiveTrashDir(GetCurrentRemoteArchiveTrashDirOrDefault());
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, T("remote_archive.trash_invalid", ex.Message), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            bool exists = await _engine.RemoteDirectoryExistsAsync(trashDir, CancellationToken.None);
            if (!exists)
            {
                MessageBox.Show(this, T("remote_archive.trash_not_created_yet", trashDir), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            await LoadRemoteDirectoryAsync(trashDir);
        }
        catch (Exception ex)
        {
            EnqueueLog($"[Remote Trash Open Error] {ex.Message}");
            MessageBox.Show(this, T("remote_archive.trash_open_err", trashDir, ex.Message), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private string GetCurrentBackupSiteLabel()
    {
        if (_engine.IsConfigured)
        {
            if (!string.IsNullOrWhiteSpace(_connectedBookmarkName)) return _connectedBookmarkName;
            string activeHost = _engine.ActiveConnectionInfo?.Host ?? "";
            if (!string.IsNullOrWhiteSpace(activeHost)) return activeHost;
        }
        if (_cmbBookmarks.SelectedItem is FtpBookmark bm && !string.IsNullOrWhiteSpace(bm.Name))
        {
            return bm.Name.Trim();
        }
        string host = _txtHost.Text.Trim();
        return string.IsNullOrWhiteSpace(host) ? "site" : host;
    }

    private bool BrowseUploadBackupDirectory()
    {
        string current = _txtUploadBackupDir.Text.Trim();
        string initial = Directory.Exists(current)
            ? current
            : (Directory.Exists(_currentLocalPath)
                ? _currentLocalPath
                : Environment.GetFolderPath(Environment.SpecialFolder.Desktop));

        using var dlg = new FolderBrowserDialog
        {
            Description = T("backup.browse_desc"),
            SelectedPath = initial
        };
        if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            _txtUploadBackupDir.Text = dlg.SelectedPath;
            _settings.UploadBackupDir = dlg.SelectedPath;
            AppSettingsManager.Save(_settings);
            UpdateUploadBackupUiState();
            return true;
        }
        return false;
    }

    private void OpenUploadBackupDirectory()
    {
        string dir = _txtUploadBackupDir.Text.Trim();
        if (string.IsNullOrWhiteSpace(dir)) return;
        try
        {
            string full = Path.GetFullPath(dir);
            if (!Directory.Exists(full)) Directory.CreateDirectory(full);
            OpenFolderInExplorerSafe(full);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, T("backup.dir_invalid", ex.Message), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>
    /// アップロード前バックアップが有効な場合、保存先の妥当性と空き容量を事前検証して設定を生成する。
    /// 検証NGまたはキャンセル時は false を返し、アップロードを安全に開始させない。
    /// </summary>
    private bool TryPrepareUploadBackupConfig(out UploadBackupConfig? backupConfig)
    {
        backupConfig = null;
        if (!_chkUploadBackup.Checked)
        {
            return true;
        }

        string rawDir = _txtUploadBackupDir.Text.Trim();
        if (string.IsNullOrWhiteSpace(rawDir))
        {
            var dr = MessageBox.Show(
                this,
                T("backup.dir_required"),
                "FTPDX",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Warning);
            if (dr != DialogResult.OK || !BrowseUploadBackupDirectory())
            {
                return false;
            }
            rawDir = _txtUploadBackupDir.Text.Trim();
            if (string.IsNullOrWhiteSpace(rawDir)) return false;
        }

        try
        {
            if (rawDir.Contains('"') || rawDir.Any(char.IsControl))
            {
                throw new InvalidOperationException("Disallowed characters in path.");
            }
            string full = Path.GetFullPath(rawDir);
            if (File.Exists(full))
            {
                throw new IOException($"File already exists at path: {full}");
            }

            // ローカル／マップドドライブのみ空き容量をチェック（UNCネットワーク共有パス \\server\share も安全に許可）
            string? driveRoot = Path.GetPathRoot(full);
            if (!string.IsNullOrWhiteSpace(driveRoot) &&
                driveRoot.Length >= 2 &&
                char.IsLetter(driveRoot[0]) &&
                driveRoot[1] == ':')
            {
                var di = new DriveInfo(driveRoot);
                if (di.IsReady && di.AvailableFreeSpace < 20L * 1024 * 1024)
                {
                    MessageBox.Show(this, T("backup.low_space", FormatBytes(di.AvailableFreeSpace)), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return false;
                }
            }

            _settings.EnableUploadBackup = true;
            _settings.UploadBackupDir = full;
            AppSettingsManager.Save(_settings);

            backupConfig = new UploadBackupConfig(
                RootDirectory: full,
                SiteLabel: GetCurrentBackupSiteLabel(),
                AbortOnBackupFailure: true);
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, T("backup.dir_invalid", ex.Message), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
    }

    private void UpdateConnectionBadge(string state)
    {
        _lastConnectionState = state;
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            if (!IsHandleCreated) return;
            try { BeginInvoke(() => UpdateConnectionBadge(state)); } catch { }
            return;
        }
        switch (state)
        {
            case "Connected":
                _lblConnBadge.Text = T("conn.connected");
                _lblConnBadge.ForeColor = _theme.AccentSuccess;
                _btnDisconnect.Enabled = !_isTransferring;
                _sslConn.Text = T("conn.ssl_connected");
                _sslHost.Text = string.IsNullOrEmpty(_connectedHostLabel) ? "" : T("conn.ssl_host", _connectedHostLabel);
                break;
            case "Connecting":
            case "Reconnecting":
                _lblConnBadge.Text = T("conn.connecting");
                _lblConnBadge.ForeColor = _theme.AccentWarning;
                _sslConn.Text = T("conn.ssl_connecting");
                break;
            default:
                _lblConnBadge.Text = T("conn.disconnected");
                _lblConnBadge.ForeColor = _theme.TextSecondary;
                _btnDisconnect.Enabled = false;
                _sslConn.Text = T("conn.ssl_disconnected");
                _sslHost.Text = "";
                _sslHint.Text = T("status.hint");
                break;
        }
        UpdateActiveServerVisualIdentity();
        SyncActionMenuStates();
    }

    private static int CountCheckedSelectable(ListView? lv)
    {
        if (lv == null || lv.IsDisposed) return 0;
        int count = 0;
        foreach (ListViewItem? item in lv.Items)
        {
            if (item != null && item.Checked && !ReferenceEquals(item.Tag, ParentDirectorySentinel.Instance))
                count++;
        }
        return count;
    }

    private void ClearAllChecks(ListView? lv)
    {
        if (ReferenceEquals(lv, _lvLocal)) { _checkedLocalPaths.Clear(); _autoCheckedLocalPaths.Clear(); _autoCheckedLocalPaths.Clear(); }
        else if (ReferenceEquals(lv, _lvRemote)) { _checkedRemotePaths.Clear(); _autoCheckedRemotePaths.Clear(); _autoCheckedRemotePaths.Clear(); }
        if (lv == null || lv.IsDisposed || CountCheckedSelectable(lv) == 0) return;
        _suppressCheckSummary = true;
        lv.BeginUpdate();
        try
        {
            foreach (ListViewItem? item in lv.Items)
            {
                if (item != null && item.Checked) item.Checked = false;
            }
        }
        finally
        {
            lv.EndUpdate();
            _suppressCheckSummary = false;
        }
    }

    private void SyncActionMenuStates()
    {
        bool connected = _engine.IsConnected;
        bool configured = _engine.IsConfigured;
        int localChecked = Math.Max(CountCheckedSelectable(_lvLocal), _checkedLocalPaths.Count);
        int remoteChecked = Math.Max(CountCheckedSelectable(_lvRemote), _checkedRemotePaths.Count);

        bool busy = _isTransferring || _isConnecting || _isRecoveryOperationRunning || _isRemoteMutationRunning || _isLocalZipExtracting;
        bool readOnly = _engine.IsReadOnlySession;

        bool remoteViewReady = IsRemoteViewBoundToActiveSession();
        bool canUpload = !busy && !readOnly && remoteViewReady && localChecked > 0 && remoteChecked == 0;
        bool canDownload = !busy && remoteViewReady && remoteChecked > 0 && localChecked == 0;
        bool canPreview = !busy && (
            (!readOnly && localChecked > 0 && remoteChecked == 0 && (!configured || remoteViewReady)) ||
            (remoteViewReady && remoteChecked > 0 && localChecked == 0));

        _btnUpload.Enabled = canUpload;
        _btnDownload.Enabled = canDownload;
        _btnPreview.Enabled = canPreview;
        // P1-02: 接続中・転送中は接続先取り違えを防ぐため、接続先設定とブックマーク切替をロック（切断後に変更可能）
        bool canEditConnection = !busy && !configured;
        _txtBookmarkSearch.Enabled = canEditConnection;
        _cmbBookmarks.Enabled = canEditConnection;
        _txtHost.Enabled = canEditConnection;
        _numPort.Enabled = canEditConnection;
        _txtUser.Enabled = canEditConnection;
        _txtPass.Enabled = canEditConnection;
        _cmbEncryption.Enabled = canEditConnection;
        _chkAllowInvalidCert.Enabled = canEditConnection;

        _btnConnect.Enabled = !busy && !configured;
        _btnDisconnect.Enabled = !busy && (connected || configured);
        bool hasMatchingFailed = configured && _failedItems.Count > 0 &&
            _failedItems.Any(f => f.Job.Kind is not (TransferJobKind.UnsupportedRemoteEntry or TransferJobKind.UploadConflict)) &&
            _failedItems.All(f => !string.IsNullOrEmpty(f.SiteKey) && string.Equals(f.SiteKey, _engine.ActiveSiteKey, StringComparison.Ordinal));
        _btnRetryFailed.Enabled = !busy && hasMatchingFailed;
        _btnCancel.Enabled = _isTransferring || _remoteMutationCts != null;

        _miConnConnect.Enabled = !busy && !configured;
        _miConnDisconnect.Enabled = !busy && (connected || configured);
        _miConnImportIni.Enabled = !busy && !configured;
        _miCmdUpload.Enabled = canUpload;
        _miCmdDownload.Enabled = canDownload;
        _miCmdPreview.Enabled = canPreview;
        _miCmdCancel.Enabled = _isTransferring || _remoteMutationCts != null;
        _miCmdRetry.Enabled = !busy && hasMatchingFailed;
        _miCmdMkdir.Enabled = !busy && !readOnly && remoteViewReady;
        _btnRemoteNewDir.Enabled = !busy && !readOnly && remoteViewReady;
        _btnSiteProtection.Enabled = !busy && !configured;
        if (_miConnSiteProtection != null) _miConnSiteProtection.Enabled = !busy && !configured;
        _cmbDiffFilter.Enabled = _chkDiffHighlight.Checked;
        if (_miCmdPendingRecovery != null) _miCmdPendingRecovery.Enabled = !busy && configured;
        if (_miCmdRunAutoRecovery != null) _miCmdRunAutoRecovery.Enabled = !busy && configured;
        if (_btnSessionPendingRecovery != null) _btnSessionPendingRecovery.Enabled = !busy && configured;

        bool hasLocalAnySelection = localChecked > 0 || HasSelectableHighlight(_lvLocal);
        bool hasRemoteAnySelection = remoteChecked > 0 || HasSelectableHighlight(_lvRemote);
        _btnLocalClearSelection.Enabled = localChecked > 0 || _lvLocal.SelectedItems.Count > 0;
        _btnRemoteClearSelection.Enabled = remoteChecked > 0 || _lvRemote.SelectedItems.Count > 0;

        if (_ctxLocalUpload != null) _ctxLocalUpload.Enabled = canUpload;
        if (_ctxLocalClearSelection != null) _ctxLocalClearSelection.Enabled = _btnLocalClearSelection.Enabled;
        if (_ctxLocalExtractZip != null) _ctxLocalExtractZip.Enabled = !busy && TryGetSingleSelectedLocalZipPath(out _);
        if (_ctxLocalDelete != null) _ctxLocalDelete.Enabled = !busy && hasLocalAnySelection;
        if (_ctxRemoteDownload != null) _ctxRemoteDownload.Enabled = canDownload;
        if (_ctxRemoteClearSelection != null) _ctxRemoteClearSelection.Enabled = _btnRemoteClearSelection.Enabled;
        if (_ctxRemoteMkdir != null) _ctxRemoteMkdir.Enabled = !busy && !readOnly && remoteViewReady;
        if (_ctxRemoteRename != null) _ctxRemoteRename.Enabled = !busy && !readOnly && remoteViewReady && hasRemoteAnySelection;
        if (_ctxRemoteDelete != null) _ctxRemoteDelete.Enabled = !busy && !readOnly && remoteViewReady && hasRemoteAnySelection;
        if (_ctxRemoteChmod != null) _ctxRemoteChmod.Enabled = !busy && !readOnly && remoteViewReady && _engine.SupportsRemoteChmod && hasRemoteAnySelection;

        _txtSftpKeyPath.Enabled = canEditConnection;
        _btnSftpKeyBrowse.Enabled = canEditConnection;
        _btnSftpKeyClear.Enabled = canEditConnection;
        _btnSftpKnownHosts.Enabled = !busy;
        _txtWebDavBasePath.Enabled = canEditConnection;
        _txtS3Bucket.Enabled = canEditConnection;
        _cmbS3Region.Enabled = canEditConnection;
        _chkS3ForcePathStyle.Enabled = canEditConnection;
        _chkS3UseHttp.Enabled = canEditConnection;
        _txtS3SessionToken.Enabled = canEditConnection;
        if (_miConnSftpHosts != null) _miConnSftpHosts.Enabled = !busy;
        ThemeManager.StyleButton(_btnSftpKeyBrowse, _theme);
        ThemeManager.StyleButton(_btnSftpKeyClear, _theme);
        ThemeManager.StyleButton(_btnSftpKnownHosts, _theme);

        _chkUploadBackup.Enabled = !busy;
        if (_miCmdUploadBackup != null) _miCmdUploadBackup.Enabled = !busy;
        if (_miCmdSelectBackupDir != null) _miCmdSelectBackupDir.Enabled = !busy;
        UpdateUploadBackupUiState();
        RefreshActionButtonStyles();
    }

    private void RefreshActionButtonStyles()
    {
        ThemeManager.StyleButton(_btnConnect, _theme, _theme.AccentPrimary);
        ThemeManager.StyleButton(_btnDisconnect, _theme);
        ThemeManager.StyleButton(_btnBookmarkManage, _theme);
        ThemeManager.StyleButton(_btnSiteProtection, _theme);
        ThemeManager.StyleButton(_btnUpload, _theme, _theme.AccentSuccess);
        ThemeManager.StyleButton(_btnDownload, _theme, _theme.AccentPrimary);
        ThemeManager.StyleButton(_btnCancel, _theme, _theme.AccentDanger);
        ThemeManager.StyleButton(_btnPreview, _theme);
        ThemeManager.StyleButton(_btnRetryFailed, _theme, _theme.AccentPrimary);
    }

    private void BindEvents()
    {
        Load += (_, _) =>
        {
            LoadLocalDirectory(_currentLocalPath);
            if (OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess)
            {
                EnqueueLog(T("log.elevated_dnd_hint"));
            }
        };

        Shown += (_, _) =>
        {
            if (_isBottomLogCollapsed) SetBottomLogCollapsed(true, persist: false);
            else ApplySavedBottomPanelHeight();
            ConfigureSplitContainerSafe(_paneSplit, 240, 240, 0.50);
            AdjustFileListColumns(_lvLocal);
            AdjustFileListColumns(_lvRemote);
            AdjustFailedListColumns();
        };

        _mainSplit.SplitterMoved += (_, _) =>
        {
            if (!_suppressBottomSplitterTracking && !_isBottomLogCollapsed && _mainSplit.Height > 120)
            {
                _savedBottomPanelHeight = AppSettings.NormalizeBottomPanelHeight(_mainSplit.Height - _mainSplit.SplitterDistance - _mainSplit.SplitterWidth);
            }
        };

        _paneSplit.SplitterMoved += (_, _) =>
        {
            AdjustFileListColumns(_lvLocal);
            AdjustFileListColumns(_lvRemote);
        };
        // v1.2.0: ユーザーがヘッダー境界をドラッグして横スクロールが発生した際は ClientSize.Height のみ変化するため、
        // ClientSize.Width が変化したとき（ウィンドウ／スプリッタのリサイズや縦スクロールバー出現時）だけ自動再調整する
        _lvLocal.SizeChanged += (_, _) =>
        {
            if (_lvLocal.ClientSize.Width != _lastLocalClientWidth) AdjustFileListColumns(_lvLocal);
        };
        _lvRemote.SizeChanged += (_, _) =>
        {
            if (_lvRemote.ClientSize.Width != _lastRemoteClientWidth) AdjustFileListColumns(_lvRemote);
        };
        _lvFailed.SizeChanged += (_, _) =>
        {
            if (_lvFailed.ClientSize.Width != _lastFailedClientWidth) AdjustFailedListColumns();
        };
        _bottomTabs.SelectedIndexChanged += (_, _) =>
        {
            if (_bottomTabs.SelectedTab == _tabFailed) AdjustFailedListColumns();
        };
        _lvFailed.ColumnWidthChanged += (_, _) => { if (!_isAdjustingColumns) _failedColumnsManuallyResized = true; };
        _lvFailed.DoubleClick += (_, _) => ShowSelectedFailedItemDetailDialog();

        DpiChanged += (_, _) =>
        {
            ApplyTheme(_theme);
            AdjustFileListColumns(_lvLocal);
            AdjustFileListColumns(_lvRemote);
        };

        // キーボードショートカット (Ctrl+B: ブックマーク検索 / F5: 更新 / BackSpace: 親フォルダ / Delete: リモート削除)
        KeyDown += async (_, e) =>
        {
            if (e.Control && e.KeyCode == Keys.B)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                FocusBookmarkSearch();
            }
            else if (e.KeyCode == Keys.F5)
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
            else if (e.KeyCode == Keys.Escape)
            {
                if (_lvLocal.Focused)
                {
                    e.Handled = true;
                    ClearLocalPaneSelection();
                }
                else if (_lvRemote.Focused)
                {
                    e.Handled = true;
                    ClearRemotePaneSelection();
                }
            }
            else if (e.KeyCode == Keys.Delete && _lvLocal.Focused)
            {
                e.Handled = true;
                DeleteSelectedLocalItemsToRecycleBin();
            }
            else if (e.KeyCode == Keys.Delete && _lvRemote.Focused && _lvRemote.SelectedItems.Count > 0)
            {
                e.Handled = true;
                await DeleteSelectedRemoteItemAsync();
            }
        };

        _engine.ConnectionStateChanged += UpdateConnectionBadge;

        _btnTogglePass.Click += (_, _) =>
        {
            _txtPass.UseSystemPasswordChar = !_txtPass.UseSystemPasswordChar;
            _btnTogglePass.Text = _txtPass.UseSystemPasswordChar ? T("bar.pass_show") : T("bar.pass_hide");
        };
        _txtBookmarkSearch.TextChanged += (_, _) =>
        {
            if (_suppressBookmarkEvents) return;
            RefreshBookmarkCombo();
        };
        _txtBookmarkSearch.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                SelectBestMatchingBookmarkFromSearch();
            }
            else if (e.KeyCode == Keys.Down)
            {
                if (_cmbBookmarks.Items.Count > 0)
                {
                    e.Handled = true;
                    _cmbBookmarks.Focus();
                    _cmbBookmarks.DroppedDown = true;
                }
            }
            else if (e.KeyCode == Keys.Escape)
            {
                e.SuppressKeyPress = true;
                if (_txtBookmarkSearch.TextLength > 0) _txtBookmarkSearch.Clear();
            }
        };
        _cmbBookmarks.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressBookmarkEvents) return;
            ApplySelectedBookmark();
        };
        _cmbBookmarks.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                SelectBookmarkByTypedText();
            }
        };
        _btnSaveBookmark.Click += (_, _) => SaveCurrentBookmark();
        _btnConnect.Click += async (_, _) => await ConnectAsync();
        _btnDisconnect.Click += async (_, _) => await DisconnectAsync();

        _chkEnableFilter.CheckedChanged += (_, _) => UpdateFilterUiState();
        _txtFilterFolder.TextChanged += (_, _) => UpdateFilterUiState();
        _chkUploadBackup.CheckedChanged += (_, _) =>
        {
            if (_suppressBackupEvents) return;
            _settings.EnableUploadBackup = _chkUploadBackup.Checked;
            if (_chkUploadBackup.Checked && string.IsNullOrWhiteSpace(_txtUploadBackupDir.Text))
            {
                BrowseUploadBackupDirectory();
            }
            UpdateUploadBackupUiState();
            AppSettingsManager.Save(_settings);
        };
        _txtUploadBackupDir.TextChanged += (_, _) =>
        {
            _settings.UploadBackupDir = _txtUploadBackupDir.Text.Trim();
            UpdateUploadBackupUiState();
        };
        _btnUploadBackupBrowse.Click += (_, _) => BrowseUploadBackupDirectory();
        _btnUploadBackupOpen.Click += (_, _) => OpenUploadBackupDirectory();
        _cmbRemoteArchiveMode.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressBackupEvents) return;
            var prevMode = _settings.RemoteOldFileArchiveMode;
            var newMode = GetSelectedRemoteArchiveMode();
            if (newMode != RemoteOldFileArchiveMode.Off)
            {
                string? trashToCheck = null;
                if (newMode == RemoteOldFileArchiveMode.MoveToTrashDir)
                {
                    try
                    {
                        trashToCheck = FtpTransferEngine.ValidateAndNormalizeRemoteArchiveTrashDir(GetCurrentRemoteArchiveTrashDirOrDefault());
                    }
                    catch
                    {
                        trashToCheck = FtpTransferEngine.DefaultRemoteArchiveTrashDir;
                    }
                }
                if (!EnsureRemoteArchiveSecurityAcknowledged(newMode, trashToCheck))
                {
                    _suppressBackupEvents = true;
                    try
                    {
                        int prevIdx = (int)prevMode;
                        if (prevIdx >= 0 && prevIdx < _cmbRemoteArchiveMode.Items.Count)
                        {
                            _cmbRemoteArchiveMode.SelectedIndex = prevIdx;
                        }
                    }
                    finally
                    {
                        _suppressBackupEvents = false;
                    }
                    UpdateUploadBackupUiState();
                    return;
                }
            }
            _settings.RemoteOldFileArchiveMode = newMode;
            UpdateUploadBackupUiState();
            AppSettingsManager.Save(_settings);
        };
        _txtRemoteArchiveTrashDir.TextChanged += (_, _) =>
        {
            if (_suppressBackupEvents) return;
            _settings.RemoteArchiveTrashDir = _txtRemoteArchiveTrashDir.Text.Trim();
            UpdateUploadBackupUiState();
        };
        _txtRemoteArchiveTrashDir.Leave += (_, _) =>
        {
            if (_suppressBackupEvents) return;
            if (string.IsNullOrWhiteSpace(_txtRemoteArchiveTrashDir.Text))
            {
                _txtRemoteArchiveTrashDir.Text = FtpTransferEngine.DefaultRemoteArchiveTrashDir;
            }
            _settings.RemoteArchiveTrashDir = _txtRemoteArchiveTrashDir.Text.Trim();
            AppSettingsManager.Save(_settings);
        };
        _btnRemoteArchiveSettings.Click += (_, _) => ShowRemoteArchiveSettingsDialog();
        _btnOpenRemoteTrash.Click += async (_, _) => await OpenRemoteArchiveTrashDirAsync();

        _cmbEncryption.SelectedIndexChanged += (_, _) =>
        {
            UpdateProtocolOptionsUiState(updateDefaultPort: !_suppressEncryptionPortHint);
        };
        // v1.2.0: ドロップダウンを閉じた状態での誤マウスホイールによる暗号化方式の意図しない切替を防止
        _cmbEncryption.MouseWheel += (_, e) =>
        {
            if (!_cmbEncryption.DroppedDown && e is HandledMouseEventArgs hme)
            {
                hme.Handled = true;
            }
        };
        _chkS3UseHttp.CheckedChanged += (_, _) =>
        {
            if (_suppressEncryptionPortHint) return;
            if (GetSelectedEncryptionOption().IsS3())
            {
                int curPort = (int)_numPort.Value;
                if (EncryptionOptionExtensions.IsStandardDefaultPort(curPort))
                {
                    _suppressExplicitAdvancedEvents = true;
                    try
                    {
                        _numPort.Value = _chkS3UseHttp.Checked ? 80 : 443;
                        _connExplicitState.OnPortResetToDefault();
                    }
                    finally { _suppressExplicitAdvancedEvents = false; }
                }
            }
        };
        _btnSftpKeyBrowse.Click += (_, _) => BrowseSftpPrivateKey();
        _btnSftpKeyClear.Click += (_, _) => _txtSftpKeyPath.Clear();
        _btnSftpKnownHosts.Click += (_, _) => ShowSftpKnownHostsDialog();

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
        _txtSftpKeyPath.KeyDown += connectOnEnter;
        _txtWebDavBasePath.KeyDown += connectOnEnter;
        _txtS3Bucket.KeyDown += connectOnEnter;
        _txtS3SessionToken.KeyDown += connectOnEnter;
        _cmbS3Region.TextChanged += (_, _) =>
        {
            if (_suppressEncryptionPortHint || !GetSelectedEncryptionOption().IsS3()) return;
            string curHost = _txtHost.Text.Trim();
            string reg = _cmbS3Region.Text.Trim();
            if (!string.IsNullOrEmpty(reg) &&
                curHost.StartsWith("s3.", StringComparison.OrdinalIgnoreCase) &&
                curHost.EndsWith(".amazonaws.com", StringComparison.OrdinalIgnoreCase))
            {
                _txtHost.Text = $"s3.{reg}.amazonaws.com";
            }
        };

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
            if (CountCheckedSelectable(_lvLocal) > 0)
            {
                ClearAllChecks(_lvRemote);
                UpdateRemoteSummary();
            }
            UpdateLocalSummary();
            SyncActionMenuStates();
        };
        _btnLocalClearSelection.Click += (_, _) => ClearLocalPaneSelection();
        _lvLocal.MouseDown += (_, e) =>
        {
            var hit = _lvLocal.HitTest(e.Location);
            _suppressAutoCheckOnNextSelect = hit.Location == ListViewHitTestLocations.StateImage;
        };
        _lvLocal.MouseUp += (_, _) => _suppressAutoCheckOnNextSelect = false;
        _lvLocal.ItemSelectionChanged += (_, e) =>
        {
            if (_suppressCheckSummary || _suppressAutoCheckOnNextSelect || e.Item == null) return;
            if (ReferenceEquals(e.Item.Tag, ParentDirectorySentinel.Instance)) return;
            if (e.Item.Tag is not string lp) return;

            _isApplyingAutoSelectionCheck = true;
            try
            {
                if (e.IsSelected)
                {
                    if (!e.Item.Checked)
                    {
                        _autoCheckedLocalPaths.Add(lp);
                        e.Item.Checked = true;
                    }
                }
                else if (_autoCheckedLocalPaths.Remove(lp) && e.Item.Checked)
                {
                    e.Item.Checked = false;
                }
            }
            finally
            {
                _isApplyingAutoSelectionCheck = false;
            }
        };
        _lvLocal.SelectedIndexChanged += (_, _) => SyncActionMenuStates();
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
                    EnqueueLog($"[Local] Folder not found: {input}");
                    _txtLocalPath.Text = _currentLocalPath;
                }
            }
        };
        _lvLocal.DoubleClick += (_, _) =>
        {
            if (_lvLocal.SelectedItems.Count == 0) return;
            var tag = _lvLocal.SelectedItems[0].Tag;
            if (ReferenceEquals(tag, ParentDirectorySentinel.Instance))
                NavigateLocalUp();
            else if (tag is string path && Directory.Exists(path))
                LoadLocalDirectory(path);
        };
        _lvLocal.ItemChecked += (_, e) =>
        {
            if (e?.Item == null) return;
            if (ReferenceEquals(e.Item.Tag, ParentDirectorySentinel.Instance) && e.Item.Checked)
            {
                e.Item.Checked = false;
                return;
            }
            if (_suppressCheckSummary) return;
            if (e.Item.Tag is string lp)
            {
                if (e.Item.Checked)
                {
                    _checkedLocalPaths.Add(lp);
                    if (!_isApplyingAutoSelectionCheck) _autoCheckedLocalPaths.Remove(lp);
                }
                else
                {
                    _checkedLocalPaths.Remove(lp);
                    _autoCheckedLocalPaths.Remove(lp);
                }
            }
            if (e.Item.Checked && (CountCheckedSelectable(_lvRemote) > 0 || _checkedRemotePaths.Count > 0))
            {
                ClearAllChecks(_lvRemote);
                UpdateRemoteSummary();
            }
            UpdateLocalSummary();
            SyncActionMenuStates();
        };
        _lvLocal.ColumnClick += (_, e) => SortListView(_lvLocal, _localSorter, e.Column);

        // リモート操作
        _btnRemoteUp.Click += async (_, _) => await NavigateRemoteUpAsync();
        _btnRemoteRefresh.Click += async (_, _) => await LoadRemoteDirectoryAsync(_currentRemotePath);
        _btnRemoteNewDir.Click += async (_, _) => await CreateRemoteDirectoryPromptAsync();
        _btnRemoteSelectAll.Click += (_, _) =>
        {
            ToggleSelectAll(_lvRemote);
            if (CountCheckedSelectable(_lvRemote) > 0)
            {
                ClearAllChecks(_lvLocal);
                UpdateLocalSummary();
            }
            UpdateRemoteSummary();
            SyncActionMenuStates();
        };
        _btnRemoteClearSelection.Click += (_, _) => ClearRemotePaneSelection();
        _lvRemote.MouseDown += (_, e) =>
        {
            var hit = _lvRemote.HitTest(e.Location);
            _suppressAutoCheckOnNextSelect = hit.Location == ListViewHitTestLocations.StateImage;
        };
        _lvRemote.MouseUp += (_, _) => _suppressAutoCheckOnNextSelect = false;
        _lvRemote.ItemSelectionChanged += (_, e) =>
        {
            if (_suppressCheckSummary || _suppressAutoCheckOnNextSelect || e.Item == null) return;
            if (ReferenceEquals(e.Item.Tag, ParentDirectorySentinel.Instance)) return;
            if (e.Item.Tag is not FtpListItem rItem) return;

            _isApplyingAutoSelectionCheck = true;
            try
            {
                if (e.IsSelected)
                {
                    if (!e.Item.Checked)
                    {
                        _autoCheckedRemotePaths.Add(rItem.FullName);
                        e.Item.Checked = true;
                    }
                }
                else if (_autoCheckedRemotePaths.Remove(rItem.FullName) && e.Item.Checked)
                {
                    e.Item.Checked = false;
                }
            }
            finally
            {
                _isApplyingAutoSelectionCheck = false;
            }
        };
        _lvRemote.SelectedIndexChanged += (_, _) => SyncActionMenuStates();
        _txtRemotePath.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                await LoadRemoteDirectoryAsync(_txtRemotePath.Text, fromUserInput: true);
            }
        };
        _txtLocalSearch.TextChanged += (_, _) => RenderLocalList();
        _txtLocalSearch.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; _txtLocalSearch.Clear(); }
        };
        _btnLocalSearchClear.Click += (_, _) => _txtLocalSearch.Clear();
        _btnRemoteSearchClear.Click += (_, _) => _txtRemoteSearch.Clear();
        _txtRemoteSearch.TextChanged += (_, _) => RenderRemoteList();
        _txtRemoteSearch.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; _txtRemoteSearch.Clear(); }
        };
        _btnSiteProtection.Click += (_, _) => ShowSiteProtectionDialog();
        _btnBookmarkManage.Click += (_, _) => _bmManageMenu.Show(_btnBookmarkManage, new Point(0, _btnBookmarkManage.Height));
        _btnTransferSettingsToggle.Click += (_, _) => SetTransferSettingsExpanded(!_transferSettingsPanel.Visible, persist: true);
        _lblTransferSummary.Click += (_, _) => SetTransferSettingsExpanded(!_transferSettingsPanel.Visible, persist: true);
        _btnDiffLegendToggle.Click += (_, _) => SetDiffLegendDetailsExpanded(!_settings.ExpandDiffLegendDetails, persist: true);
        _btnToggleBottomLog.Click += (_, _) => SetBottomLogCollapsed(!_isBottomLogCollapsed, persist: true);
        _btnFailedAlertBadge.Click += (_, _) => { SetBottomLogCollapsed(false, persist: true); _bottomTabs.SelectedTab = _tabFailed; };
        _btnSessionPendingRecovery.Click += async (_, _) => await ShowPendingRecoveryDialogAsync();
        _chkAutoTurbo.CheckedChanged += (_, _) =>
        {
            _settings.EnableAutoTurboConcurrency = _chkAutoTurbo.Checked;
            _settings.UserExplicitlyConfiguredAutoTurbo = true;
            _numWorkers.Enabled = !_chkAutoTurbo.Checked && !_isTransferring;
            AppSettingsManager.Save(_settings);
            UpdateTransferSettingsSummary();
        };
        _chkAutoCompression.CheckedChanged += (_, _) =>
        {
            _settings.EnableAutoCompression = _chkAutoCompression.Checked;
            _settings.UserExplicitlyConfiguredAutoCompression = true;
            _engine.EnableAutoCompression = _chkAutoCompression.Checked;
            AppSettingsManager.Save(_settings);
        };
        _chkAutoPipeline.CheckedChanged += (_, _) =>
        {
            _settings.EnableAutoPipeline = _chkAutoPipeline.Checked;
            _settings.UserExplicitlyConfiguredAutoPipeline = true;
            _engine.EnableAutoPipeline = _chkAutoPipeline.Checked;
            AppSettingsManager.Save(_settings);
        };
        _chkAutoCommand2.CheckedChanged += (_, _) =>
        {
            _settings.EnableAutoCommand2 = _chkAutoCommand2.Checked;
            _settings.UserExplicitlyConfiguredAutoCommand2 = true;
            _engine.EnableAutoCommand2 = _chkAutoCommand2.Checked;
            AppSettingsManager.Save(_settings);
        };
        _chkConfirmBeforeUpload.CheckedChanged += (_, _) =>
        {
            _settings.ConfirmBeforeUpload = _chkConfirmBeforeUpload.Checked;
            AppSettingsManager.Save(_settings);
        };
        _chkAutoRecoveryStrict.CheckedChanged += (_, _) =>
        {
            var mode = _chkAutoRecoveryStrict.Checked ? AutoRecoveryMode.Strict : AutoRecoveryMode.Standard;
            _settings.AutoRecoveryMode = mode;
            _settings.UserExplicitlyConfiguredAutoRecoveryMode = true;
            _engine.AutoRecoveryMode = mode;
            AppSettingsManager.Save(_settings);
        };
        _numWorkers.ValueChanged += (_, _) =>
        {
            if (_suppressWorkersWarn) return;
            int requested = (int)_numWorkers.Value;
            var enc = GetSelectedEncryptionOption();
            if (requested >= TransferConcurrencyPolicy.HighConcurrencyWarningThreshold &&
                _lastConfirmedWorkers < TransferConcurrencyPolicy.HighConcurrencyWarningThreshold)
            {
                string warnKey = TransferConcurrencyPolicy.IsHttpHighConcurrencyProtocol(enc)
                    ? "warn.high_workers_http"
                    : "warn.high_workers_ftp";
                var dr = MessageBox.Show(
                    this,
                    T(warnKey, requested),
                    T("warn.high_workers_title"),
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (dr != DialogResult.Yes)
                {
                    _suppressWorkersWarn = true;
                    try { _numWorkers.Value = Math.Clamp(_lastConfirmedWorkers, (int)_numWorkers.Minimum, (int)_numWorkers.Maximum); }
                    finally { _suppressWorkersWarn = false; }
                    UpdateTransferSettingsSummary();
                    return;
                }
            }
            _lastConfirmedWorkers = requested;
            UpdateTransferSettingsSummary();
        };
        _engine.BackgroundRecoveryProgressChanged += bgProg =>
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(() =>
                {
                    if (IsDisposed) return;
                    if (bgProg.IsCompleted)
                    {
                        string detail = (bgProg.ManualReviewCount > 0 || bgProg.InProgressOtherProcessCount > 0 || bgProg.PreservationProtectedCount > 0)
                            ? $" (再検証={bgProg.AutoReverifiableCount:N0}, 手動={bgProg.ManualReviewCount:N0}, 他プロセス={bgProg.InProgressOtherProcessCount:N0}, 保全={bgProg.PreservationProtectedCount:N0})"
                            : "";
                        _lblStatus.Text = T("status.bg_recovery_done", bgProg.AutoResolvedCount, bgProg.TotalUnresolvedCount) + detail;
                        if (_engine.IsConfigured) _ = RefreshPendingRecoveryBadgeAsync();
                    }
                    else
                    {
                        _lblStatus.Text = T("status.bg_recovery_progress", bgProg.ProcessedCount, bgProg.TotalCount, bgProg.AutoResolvedCount);
                    }
                });
            }
            catch { }
        };
        _engine.OnTransferBatchResetUiLogLag = BeginTransferUiLogLagTracking;
        _engine.UiLogMaxFlushLagProvider = CaptureTransferUiLogMaxFlushLag;
        _engine.AutoTurboStatusChanged += statusText =>
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke(() =>
                {
                    if (IsDisposed) return;
                    if (!string.IsNullOrEmpty(statusText)) _sslHint.Text = statusText;
                    else _sslHint.Text = T("status.hint");
                });
            }
            catch { }
        };
        _engine.LivePerformanceMetricsUpdated += snap =>
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke(() =>
                {
                    if (IsDisposed || !_isTransferring) return;
                    _sslHint.Text = $"⚡ {snap.TurboState} | {snap.ActiveWorkers}/{snap.TargetWorkers}x | {snap.MovingAverageMBps:0.00} MB/s | {snap.InstantFilesPerSec:0.0} files/s";
                });
            }
            catch { }
        };
        _chkSkipSameSize.CheckedChanged += (_, _) => UpdateTransferSettingsSummary();
        _chkAllowInvalidCert.CheckedChanged += (_, _) => UpdateConnectionSecurityFlagsUi();
        _chkS3UseHttp.CheckedChanged += (_, _) =>
        {
            if (!_suppressExplicitAdvancedEvents) _connExplicitState.OnS3UseHttpExplicitlySet();
            UpdateConnectionSecurityFlagsUi();
        };
        _txtWebDavBasePath.TextChanged += (_, _) =>
        {
            if (!_suppressExplicitAdvancedEvents) _connExplicitState.OnWebDavBasePathExplicitlySet();
            UpdateConnectionSecurityFlagsUi();
        };
        _numPort.ValueChanged += (_, _) =>
        {
            if (!_suppressExplicitAdvancedEvents && !_suppressEncryptionPortHint) _connExplicitState.OnPortEditedByUser();
            UpdateConnectionSecurityFlagsUi();
        };
        _txtSftpKeyPath.TextChanged += (_, _) => UpdateConnectionSecurityFlagsUi();
        _txtHost.TextChanged += (_, _) => UpdateConnectionSecurityFlagsUi();
        _chkDiffHighlight.CheckedChanged += async (_, _) =>
        {
            if (_suppressDiffEvents) return;
            _settings.EnableDiffHighlight = _chkDiffHighlight.Checked;
            if (_miViewDiffToggle != null) _miViewDiffToggle.Checked = _chkDiffHighlight.Checked;
            _cmbDiffFilter.Visible = _chkDiffHighlight.Checked;
            _cmbDiffFilter.Enabled = _chkDiffHighlight.Checked;
            _btnDiffLegendToggle.Visible = _chkDiffHighlight.Checked;
            _diffLegendBar.Visible = _chkDiffHighlight.Checked && _settings.ExpandDiffLegendDetails;
            AppSettingsManager.Save(_settings);
            await RefreshDiffComparisonAsync();
        };
        _cmbDiffFilter.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressDiffEvents) return;
            RenderLocalList();
            RenderRemoteList();
        };
        _chkSyncBrowse.CheckedChanged += (_, _) =>
        {
            if (_miViewSyncBrowse != null) _miViewSyncBrowse.Checked = _chkSyncBrowse.Checked;
            if (_suppressSyncToggleEvent) return;
            OnSyncBrowseToggled(_chkSyncBrowse.Checked);
        };
        _chkShowHidden.CheckedChanged += async (_, _) =>
        {
            _settings.ShowHiddenFiles = _chkShowHidden.Checked;
            if (_miViewShowHidden != null) _miViewShowHidden.Checked = _chkShowHidden.Checked;
            AppSettingsManager.Save(_settings);
            RenderLocalList();
            RenderRemoteList();
            await RefreshDiffComparisonAsync();
        };
        _lvRemote.DoubleClick += async (_, _) =>
        {
            if (_lvRemote.SelectedItems.Count == 0) return;
            var tag = _lvRemote.SelectedItems[0].Tag;
            if (ReferenceEquals(tag, ParentDirectorySentinel.Instance))
                await NavigateRemoteUpAsync();
            else if (tag is FtpListItem item && item.Type == FtpObjectType.Directory)
                await LoadRemoteDirectoryAsync(item.FullName);
        };
        _lvRemote.ItemChecked += (_, e) =>
        {
            if (e?.Item == null) return;
            if (ReferenceEquals(e.Item.Tag, ParentDirectorySentinel.Instance) && e.Item.Checked)
            {
                e.Item.Checked = false;
                return;
            }
            if (_suppressCheckSummary) return;
            if (e.Item.Tag is FtpListItem rItem)
            {
                if (e.Item.Checked)
                {
                    _checkedRemotePaths.Add(rItem.FullName);
                    if (!_isApplyingAutoSelectionCheck) _autoCheckedRemotePaths.Remove(rItem.FullName);
                }
                else
                {
                    _checkedRemotePaths.Remove(rItem.FullName);
                    _autoCheckedRemotePaths.Remove(rItem.FullName);
                }
            }
            if (e.Item.Checked && (CountCheckedSelectable(_lvLocal) > 0 || _checkedLocalPaths.Count > 0))
            {
                ClearAllChecks(_lvLocal);
                UpdateLocalSummary();
            }
            UpdateRemoteSummary();
            SyncActionMenuStates();
        };
        _lvRemote.ColumnClick += (_, e) => SortListView(_lvRemote, _remoteSorter, e.Column);

        // 転送操作
        _btnDownload.Click += async (_, _) => await StartDownloadAsync();
        _btnUpload.Click += async (_, _) => await StartUploadFromLocalPaneAsync();
        _btnPreview.Click += async (_, _) => await StartPreviewAsync();
        _btnCancel.Click += (_, _) => CancelTransfer();
        _btnRetryFailed.Click += async (_, _) => await RetryFailedAsync();
        _btnClearLog.Click += (_, _) => _txtLog.Clear();

        // 左ペイン全体へのD&D（エクスプローラーからフォルダ指定）
        AttachLocalFolderDropTargetRecursive(_localPane);

        // v1.2.0: 左ペインから右ペインへのアプリ内ドラッグ＆ドロップアップロード対応（FFFTP 互換）
        _lvLocal.ItemDrag += (_, e) =>
        {
            if (_isTransferring || _isConnecting || _isRecoveryOperationRunning || _isRemoteMutationRunning || _isLocalZipExtracting) return;
            var dragPaths = new List<string>();
            var draggedItem = e.Item as ListViewItem;
            if (draggedItem != null && draggedItem.Checked)
            {
                foreach (ListViewItem item in _lvLocal.CheckedItems)
                {
                    if (item.Tag is string p && !string.IsNullOrWhiteSpace(p)) dragPaths.Add(p);
                }
            }
            else if (draggedItem != null && draggedItem.Selected && _lvLocal.SelectedItems.Count > 1)
            {
                foreach (ListViewItem item in _lvLocal.SelectedItems)
                {
                    if (item.Tag is string p && !string.IsNullOrWhiteSpace(p)) dragPaths.Add(p);
                }
            }
            else if (draggedItem != null && draggedItem.Tag is string dp && !string.IsNullOrWhiteSpace(dp))
            {
                dragPaths.Add(dp);
            }
            else
            {
                foreach (ListViewItem item in _lvLocal.CheckedItems)
                {
                    if (item.Tag is string p && !string.IsNullOrWhiteSpace(p)) dragPaths.Add(p);
                }
            }
            if (dragPaths.Count == 0) return;

            var dataObj = new DataObject();
            dataObj.SetData(DataFormats.FileDrop, dragPaths.ToArray());
            dataObj.SetData(InternalLocalDragFormat, true);
            _lvLocal.DoDragDrop(dataObj, DragDropEffects.Copy);
        };

        // v1.2.0: 右ペイン全体（リモートファイル一覧・余白・バナー・フッター）への
        // Windows エクスプローラー＆左ペインからの D&D アップロード対応（DragEnter + DragOver + DragDrop）
        AttachRemoteUploadDropTargetRecursive(_remotePane);

        _uiTimer.Tick += (_, _) => FlushUiUpdates();

        FormClosing += (_, e) =>
        {
            // P2-03: 復旧操作の実行中はアプリ終了をブロックし、途中破棄・競合を防止
            if (_isRecoveryOperationRunning || _isRemoteMutationRunning)
            {
                MessageBox.Show(this, T("recovery.busy_close_blocked"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                e.Cancel = true;
                return;
            }
            if (_isTransferring)
            {
                var dr = MessageBox.Show(
                    this,
                    T("msg.close_confirm"),
                    T("msg.close_confirm_title"),
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2);
                if (dr != DialogResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
            }

            _engine.ConnectionStateChanged -= UpdateConnectionBadge;
            SaveAppSettings();
            try { _transferCts?.Cancel(); } catch { }
            try { _onDemandRecoveryCts?.Cancel(); } catch { }
            try { _remoteMutationCts?.Cancel(); } catch { }
            _uiTimer.Stop();
            try
            {
                Task.Run(async () => await _engine.DisposeAsync()).Wait(1500);
            }
            catch { }

            _tsbLightTheme.Image?.Dispose();
            _tsbDarkTheme.Image?.Dispose();
            _tsddLang.Image?.Dispose();
            _fileIcons.Dispose();
            _appIcon?.Dispose();
        };
    }

    private void CancelTransfer()
    {
        if (!_isTransferring && _remoteMutationCts == null) return;
        _btnCancel.Enabled = false;
        _miCmdCancel.Enabled = false;
        ThemeManager.StyleButton(_btnCancel, _theme, _theme.AccentDanger);
        _lblStatus.Text = T("status.canceling");
        try { _transferCts?.Cancel(); } catch { }
        try { _remoteMutationCts?.Cancel(); } catch { }
    }

    private void OpenLocalInExplorer()
    {
        OpenFolderInExplorerSafe(_currentLocalPath);
    }

    private static Icon? LoadEmbeddedAppIcon()
    {
        try
        {
            using var s = typeof(MainForm).Assembly.GetManifestResourceStream("FTPDX.assets.favicon.ico");
            if (s != null) return new Icon(s);
        }
        catch { }
        try
        {
            return Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        }
        catch { return null; }
    }

    private static Bitmap? LoadEmbeddedBrandLogo(bool isDark)
    {
        string resName = isDark ? "FTPDX.assets.logo_darkmode.png" : "FTPDX.assets.logo_lightmode.png";
        try
        {
            using var s = typeof(MainForm).Assembly.GetManifestResourceStream(resName);
            if (s != null)
            {
                using var img = Image.FromStream(s);
                return new Bitmap(img);
            }
        }
        catch { }
        return null;
    }

    private void ShowBrandedHelpDialog(string title, string bodyText, int width, int height)
    {
        using var logoBmp = LoadEmbeddedBrandLogo(string.Equals(_theme.Name, "Dark", StringComparison.OrdinalIgnoreCase));
        using var dlg = new Form
        {
            Text = title,
            Width = width,
            Height = height,
            MinimumSize = new Size(460, 280),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.Sizable,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowIcon = true,
            BackColor = _theme.BgWindow,
            ForeColor = _theme.TextPrimary,
            Font = Font
        };
        if (_appIcon != null) dlg.Icon = _appIcon;
        ApplyResponsiveDialogBounds(dlg, width, height, 400, 260);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(16, 14, 16, 12),
            BackColor = _theme.BgWindow
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        if (logoBmp != null)
        {
            var logoPanel = new Panel
            {
                Dock = DockStyle.Top,
                Height = 62,
                Padding = new Padding(0, 0, 0, 10),
                BackColor = _theme.BgWindow
            };
            var pic = new PictureBox
            {
                Image = logoBmp,
                SizeMode = PictureBoxSizeMode.Zoom,
                Width = 196,
                Height = 52,
                Location = new Point(0, 0),
                BackColor = Color.Transparent
            };
            logoPanel.Controls.Add(pic);
            root.Controls.Add(logoPanel, 0, 0);
        }

        var txtBody = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            BorderStyle = BorderStyle.None,
            ScrollBars = ScrollBars.Vertical,
            BackColor = _theme.BgWindow,
            ForeColor = _theme.TextPrimary,
            Text = bodyText.Replace("\r\n", "\n").Replace("\n", Environment.NewLine),
            TabStop = false
        };
        root.Controls.Add(txtBody, 0, 1);

        var btnPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            Margin = new Padding(0, 10, 0, 0),
            BackColor = _theme.BgWindow
        };
        var btnOk = CreateButton(T("common.ok"), bold: true, padH: 18);
        btnOk.DialogResult = DialogResult.OK;
        ThemeManager.StyleButton(btnOk, _theme, _theme.AccentPrimary);
        btnPanel.Controls.Add(btnOk);
        root.Controls.Add(btnPanel, 0, 2);

        dlg.Controls.Add(root);
        dlg.AcceptButton = btnOk;
        dlg.CancelButton = btnOk;
        dlg.ShowDialog(this);
    }

    private void ShowAboutDialog()
        => ShowBrandedHelpDialog(T("app.about_title"), T("app.about_body", AppVersion), width: 540, height: 340);

    private void ShowQuickHelp()
        => ShowBrandedHelpDialog(T("help.title"), T("help.body"), width: 620, height: 470);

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

    private void AttachRemoteUploadDropTargetRecursive(Control root)
    {
        // パス入力欄・検索欄のテキスト編集ドラッグは妨げない
        if (root is not TextBox)
        {
            root.AllowDrop = true;
            root.DragEnter += HandleRemoteUploadDragEnterOrOver;
            root.DragOver += HandleRemoteUploadDragEnterOrOver;
            root.DragDrop += HandleRemoteUploadDragDrop;
        }
        foreach (Control child in root.Controls)
        {
            AttachRemoteUploadDropTargetRecursive(child);
        }
    }

    private bool CanAcceptRemoteUploadDrop()
        => IsRemoteViewBoundToActiveSession() &&
           !_engine.IsReadOnlySession &&
           !_isTransferring && !_isConnecting && !_isRecoveryOperationRunning && !_isRemoteMutationRunning;

    private static string[]? ExtractDroppedFilePaths(IDataObject? data)
    {
        if (data == null) return null;
        if (data.GetDataPresent(DataFormats.FileDrop))
        {
            if (data.GetData(DataFormats.FileDrop) is string[] arr && arr.Length > 0) return arr;
            if (data.GetData(DataFormats.FileDrop, autoConvert: true) is string[] arr2 && arr2.Length > 0) return arr2;
        }
        return null;
    }

    private void HandleRemoteUploadDragEnterOrOver(object? sender, DragEventArgs e)
    {
        if (CanAcceptRemoteUploadDrop() && e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
        {
            if ((e.AllowedEffect & DragDropEffects.Copy) != 0) e.Effect = DragDropEffects.Copy;
            else if ((e.AllowedEffect & DragDropEffects.Move) != 0) e.Effect = DragDropEffects.Move;
            else if ((e.AllowedEffect & DragDropEffects.Link) != 0) e.Effect = DragDropEffects.Link;
            else e.Effect = DragDropEffects.Copy;

            if (!string.IsNullOrWhiteSpace(_remoteLoadedPath))
            {
                _lblStatus.Text = T("status.remote_dnd_ready", _remoteLoadedPath);
            }
        }
        else
        {
            e.Effect = DragDropEffects.None;
        }
    }

    private void HandleRemoteUploadDragDrop(object? sender, DragEventArgs e)
    {
        if (!CanAcceptRemoteUploadDrop()) return;
        string[]? paths = ExtractDroppedFilePaths(e.Data);
        if (paths == null || paths.Length == 0) return;

        // P1-03: ドロップ時点で各パスのファイル／フォルダ種別を固定し、ドロップ先フォルダ・セッションIDも確定する
        var droppedTargets = FtpTransferEngine.CaptureDroppedLocalPaths(paths);
        if (droppedTargets.Length == 0) return;

        string dropSessionId = _engine.ActiveSessionId;
        string dropRemotePath = _remoteLoadedPath;
        EnqueueLog($"[D&D Upload] {droppedTargets.Length} item(s) dropped -> {dropRemotePath}");
        BeginInvoke(async () =>
        {
            try { Activate(); } catch { }
            await ExecuteUploadAsync(droppedTargets, dropSessionId, dropRemotePath);
        });
    }

    private static void HandleLocalFolderDragEnter(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetDataPresent(InternalLocalDragFormat) == true)
        {
            e.Effect = DragDropEffects.None;
            return;
        }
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
            if (e.Data?.GetDataPresent(InternalLocalDragFormat) == true)
                return;
            if (e.Data?.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
                return;

            string? targetDir = paths.FirstOrDefault(Directory.Exists);
            HashSet<string>? filesToHighlight = null;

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
                if (CountCheckedSelectable(_lvLocal) > 0)
                {
                    ClearAllChecks(_lvRemote);
                    UpdateRemoteSummary();
                }
                UpdateLocalSummary();
                SyncActionMenuStates();
                EnqueueLog($"Local folder set (D&D, {filesToHighlight.Count} selected): {normalizedDir}");
            }
            else
            {
                EnqueueLog($"Local folder set (D&D): {normalizedDir}");
            }

            if (!_isTransferring)
            {
                _lblStatus.Text = T("status.local_dnd", normalizedDir);
            }
            _lvLocal.Focus();
        }
        catch (Exception ex)
        {
            EnqueueLog($"[Local D&D Error] {ex.Message}");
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
        _settings.LanguageCode = LocalizationManager.CurrentCode;
        if (WindowState == FormWindowState.Normal)
        {
            _settings.WindowWidth = Width;
            _settings.WindowHeight = Height;
        }
        _settings.LastLocalDir = _currentLocalPath;
        _settings.EnableFolderFilter = _chkEnableFilter.Checked;
        _settings.LastFilterFolders = _txtFilterFolder.Text.Trim();
        _settings.DefaultWorkers = (int)_numWorkers.Value;
        _settings.EnableAutoTurboConcurrency = _chkAutoTurbo.Checked;
        _settings.EnableAutoCompression = _chkAutoCompression.Checked;
        _settings.EnableAutoPipeline = _chkAutoPipeline.Checked;
        _settings.EnableAutoCommand2 = _chkAutoCommand2.Checked;
        _settings.AutoRecoveryMode = _chkAutoRecoveryStrict.Checked ? AutoRecoveryMode.Strict : AutoRecoveryMode.Standard;
        _settings.SkipSameSize = _chkSkipSameSize.Checked;
        _settings.ConfirmBeforeUpload = _chkConfirmBeforeUpload.Checked;
        _settings.EnableUploadBackup = _chkUploadBackup.Checked;
        _settings.UploadBackupDir = _txtUploadBackupDir.Text.Trim();
        _settings.RemoteOldFileArchiveMode = GetSelectedRemoteArchiveMode();
        _settings.RemoteArchiveTrashDir = GetCurrentRemoteArchiveTrashDirOrDefault();
        _settings.ShowHiddenFiles = _chkShowHidden.Checked;
        _settings.EnableDiffHighlight = _chkDiffHighlight.Checked;
        _settings.ExpandTransferSettings = _transferSettingsPanel != null && _transferSettingsPanel.Visible;
        _settings.CollapseBottomLogPanel = _isBottomLogCollapsed;
        _settings.BottomPanelHeight = AppSettings.NormalizeBottomPanelHeight(_savedBottomPanelHeight);
        AppSettingsManager.Save(_settings);
    }

    private static bool HasSelectableHighlight(ListView? lv)
    {
        if (lv == null || lv.IsDisposed) return false;
        foreach (ListViewItem? item in lv.SelectedItems)
        {
            if (item != null && !ReferenceEquals(item.Tag, ParentDirectorySentinel.Instance))
                return true;
        }
        return false;
    }

    private void ClearPaneSelection(ListView lv)
    {
        if (ReferenceEquals(lv, _lvLocal)) { _checkedLocalPaths.Clear(); _autoCheckedLocalPaths.Clear(); _autoCheckedLocalPaths.Clear(); }
        else if (ReferenceEquals(lv, _lvRemote)) { _checkedRemotePaths.Clear(); _autoCheckedRemotePaths.Clear(); _autoCheckedRemotePaths.Clear(); }
        if (lv == null || lv.IsDisposed) return;
        _suppressCheckSummary = true;
        lv.BeginUpdate();
        try
        {
            foreach (ListViewItem? item in lv.Items)
            {
                if (item != null && item.Checked) item.Checked = false;
            }
            lv.SelectedItems.Clear();
        }
        finally
        {
            lv.EndUpdate();
            _suppressCheckSummary = false;
        }
    }

    private void ClearLocalPaneSelection()
    {
        ClearPaneSelection(_lvLocal);
        UpdateLocalSummary();
        SyncActionMenuStates();
    }

    private void ClearRemotePaneSelection()
    {
        ClearPaneSelection(_lvRemote);
        UpdateRemoteSummary();
        SyncActionMenuStates();
    }

    /// <summary>
    /// v1.2.0: 左右ファイル一覧の各列をヘッダー・表示項目の実文字幅から自動計測し、
    /// 補助列（サイズ・更新日時・種類）を文字切れゼロに保ちつつペイン最大幅を使って名前列を表示する。
    /// </summary>
    private void AdjustFileListColumns(ListView? lv)
    {
        if (lv == null || lv.IsDisposed || !lv.IsHandleCreated || lv.Columns.Count < 4) return;
        if (_isAdjustingColumns) return;

        int clientW = lv.ClientSize.Width;
        if (clientW < 120) return;

        _isAdjustingColumns = true;
        try
        {
            float dpiScale = Math.Max(1.0f, lv.DeviceDpi / 96.0f);
            int Scale(int px) => (int)Math.Ceiling(px * dpiScale);

            int padCell = Scale(22);
            int padHeader = Scale(26);
            int namePrefix = Scale(46); // チェックボックス + アイコン + 余白

            int Measure(string text)
            {
                if (string.IsNullOrEmpty(text)) return 0;
                return TextRenderer.MeasureText(text, lv.Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
            }

            bool hasPermCol = lv.Columns.Count >= 5;
            int wName = Measure(lv.Columns[0].Text) + padHeader;
            int wSize = Measure(lv.Columns[1].Text) + padHeader;
            int wMod = Measure(lv.Columns[2].Text) + padHeader;
            int wType = Measure(lv.Columns[3].Text) + padHeader;
            int wPerm = hasPermCol ? Measure(lv.Columns[4].Text) + padHeader : 0;

            int limit = Math.Min(lv.Items.Count, 500);
            for (int i = 0; i < limit; i++)
            {
                var item = lv.Items[i];
                if (item == null) continue;
                int nm = Measure(item.Text) + namePrefix;
                if (nm > wName) wName = nm;
                if (item.SubItems.Count > 1)
                {
                    int sz = Measure(item.SubItems[1].Text) + padCell;
                    if (sz > wSize) wSize = sz;
                }
                if (item.SubItems.Count > 2)
                {
                    int md = Measure(item.SubItems[2].Text) + padCell;
                    if (md > wMod) wMod = md;
                }
                if (item.SubItems.Count > 3)
                {
                    int tp = Measure(item.SubItems[3].Text) + padCell;
                    if (tp > wType) wType = tp;
                }
                if (hasPermCol && item.SubItems.Count > 4)
                {
                    int pm = Measure(item.SubItems[4].Text) + padCell;
                    if (pm > wPerm) wPerm = pm;
                }
            }

            int reserveScroll = Scale(6);
            var widths = PaneColumnLayoutCalculator.Compute(
                availablePaneWidth: Math.Max(120, clientW - reserveScroll),
                measuredNameWidth: wName,
                measuredSizeWidth: wSize,
                measuredModifiedWidth: wMod,
                measuredTypeWidth: wType,
                minNameWidth: Scale(120),
                minSizeWidth: Scale(76),
                minModifiedWidth: Scale(122),
                minTypeWidth: Scale(68),
                maxNameExpansionWidth: Scale(1200),
                measuredPermissionsWidth: wPerm,
                minPermissionsWidth: hasPermCol ? Scale(96) : 0);

            if (ReferenceEquals(lv, _lvLocal)) _lastLocalClientWidth = clientW;
            else if (ReferenceEquals(lv, _lvRemote)) _lastRemoteClientWidth = clientW;

            lv.BeginUpdate();
            try
            {
                if (lv.Columns[0].Width != widths.NameWidth) lv.Columns[0].Width = widths.NameWidth;
                if (lv.Columns[1].Width != widths.SizeWidth) lv.Columns[1].Width = widths.SizeWidth;
                if (lv.Columns[2].Width != widths.ModifiedWidth) lv.Columns[2].Width = widths.ModifiedWidth;
                if (lv.Columns[3].Width != widths.TypeWidth) lv.Columns[3].Width = widths.TypeWidth;
                if (hasPermCol && lv.Columns[4].Width != widths.PermissionsWidth) lv.Columns[4].Width = widths.PermissionsWidth;
            }
            finally
            {
                lv.EndUpdate();
            }
        }
        catch { }
        finally
        {
            _isAdjustingColumns = false;
        }
    }

    private List<LocalSelectionTarget> GetLocalDeleteTargets()
    {
        var checkedTargets = GetCheckedLocalTargets();
        if (checkedTargets.Length > 0) return checkedTargets.ToList();

        var selected = new List<LocalSelectionTarget>();
        foreach (ListViewItem? lvi in _lvLocal.SelectedItems)
        {
            if (lvi != null && lvi.Tag is string path)
            {
                bool isDir = lvi.SubItems.Count > 3 && lvi.SubItems[3].Tag is true;
                selected.Add(new LocalSelectionTarget(path, isDir));
            }
        }
        return selected;
    }

    /// <summary>
    /// v1.2.0: ローカルペインでチェックまたは選択されたファイル・フォルダを確認ダイアログのうえで Windows のゴミ箱へ移動する。
    /// 完全削除は一切行わず、復旧しやすいゴミ箱移動のみを実施する。
    /// </summary>
    private void DeleteSelectedLocalItemsToRecycleBin()
    {
        if (_isTransferring || _isConnecting || _isRecoveryOperationRunning || _isRemoteMutationRunning || _isLocalZipExtracting) return;
        var targets = GetLocalDeleteTargets();
        if (targets.Count == 0) return;

        string confirmText;
        string FormatLocalDeleteLabel(LocalSelectionTarget item)
        {
            string name = Path.GetFileName(item.LocalPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(name)) name = item.LocalPath;
            return item.IsDirectory ? $"[{T("type.folder")}] {name}" : name;
        }

        if (targets.Count == 1)
        {
            string label = FormatLocalDeleteLabel(targets[0]);
            confirmText = T("msg.local_delete_confirm_single", $"{label}\n({targets[0].LocalPath})");
        }
        else
        {
            var sb = new StringBuilder();
            foreach (var item in targets.Take(8))
            {
                sb.AppendLine($"  - {FormatLocalDeleteLabel(item)}");
            }
            if (targets.Count > 8)
            {
                sb.AppendLine(T("msg.upload_confirm_more", targets.Count - 8));
            }
            confirmText = T("msg.local_delete_confirm_multi", targets.Count, sb.ToString().TrimEnd());
        }

        var dr = MessageBox.Show(
            this,
            confirmText,
            T("msg.local_delete_title"),
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (dr != DialogResult.Yes) return;

        int moved = 0;
        var errors = new List<string>();
        foreach (var item in targets)
        {
            try
            {
                PlatformServices.RecycleBin.MoveToRecycleBin(item.LocalPath);
                moved++;
                EnqueueLog($"[Local Recycle Bin] Moved to Recycle Bin: {item.LocalPath}");
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(item.LocalPath)}: {ex.Message}");
                EnqueueLog($"[Local Recycle Bin Error] {item.LocalPath} - {ex.Message}");
            }
        }

        LoadLocalDirectory(_currentLocalPath);

        if (errors.Count > 0)
        {
            string errDetail = string.Join(Environment.NewLine, errors.Take(5));
            if (errors.Count > 5) errDetail += Environment.NewLine + T("msg.upload_confirm_more", errors.Count - 5);
            string errMsg = moved > 0
                ? T("msg.local_delete_partial", moved, errors.Count, errDetail)
                : T("msg.local_delete_failed", errDetail);
            MessageBox.Show(this, errMsg, T("msg.local_delete_title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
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
            if (ReferenceEquals(lv, _lvLocal)) _autoCheckedLocalPaths.Clear();
            else if (ReferenceEquals(lv, _lvRemote)) _autoCheckedRemotePaths.Clear();
            foreach (var item in selectable)
            {
                item.Checked = anyUnchecked;
                if (ReferenceEquals(lv, _lvLocal) && item.Tag is string lp)
                {
                    if (anyUnchecked) _checkedLocalPaths.Add(lp);
                    else _checkedLocalPaths.Remove(lp);
                }
                else if (ReferenceEquals(lv, _lvRemote) && item.Tag is FtpListItem rItem)
                {
                    if (anyUnchecked) _checkedRemotePaths.Add(rItem.FullName);
                    else _checkedRemotePaths.Remove(rItem.FullName);
                }
            }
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
        int dirs = 0, files = 0, visibleChecked = 0;
        foreach (ListViewItem? item in _lvLocal.Items)
        {
            if (item == null || ReferenceEquals(item.Tag, ParentDirectorySentinel.Instance)) continue;
            bool isDir = item.ImageIndex == 1 || (item.SubItems.Count > 3 && item.SubItems[3].Tag is true);
            if (isDir) dirs++; else files++;
            if (item.Checked) visibleChecked++;
        }
        int totalChecked = _checkedLocalPaths.Count;
        int hiddenChecked = Math.Max(0, totalChecked - visibleChecked);
        string baseText = totalChecked > 0 ? T("summary.count_checked", dirs, files, totalChecked) : T("summary.count", dirs, files);
        int visibleTotal = dirs + files;
        if (_cachedLocalItems.Count != visibleTotal) baseText += "  |  " + T("pane.filtered_count", visibleTotal, _cachedLocalItems.Count);
        if (hiddenChecked > 0) baseText += T("pane.hidden_checked_warn", hiddenChecked);
        _lblLocalSummary.Text = baseText;
    }

    private void UpdateRemoteSummary()
    {
        if (!_engine.IsConfigured) { _lblRemoteSummary.Text = T("summary.not_connected"); return; }
        int dirs = 0, files = 0, visibleChecked = 0;
        foreach (ListViewItem? item in _lvRemote.Items)
        {
            if (item == null || ReferenceEquals(item.Tag, ParentDirectorySentinel.Instance)) continue;
            bool isDir = item.ImageIndex == 1 || (item.SubItems.Count > 3 && item.SubItems[3].Tag is true);
            if (isDir) dirs++; else files++;
            if (item.Checked) visibleChecked++;
        }
        int totalRemote = _cachedRemoteItems.Count(x => x.Name is not ("." or ".."));
        int totalChecked = _checkedRemotePaths.Count;
        int hiddenChecked = Math.Max(0, totalChecked - visibleChecked);
        string baseText = totalChecked > 0 ? T("summary.count_checked", dirs, files, totalChecked) : T("summary.count", dirs, files);
        int visibleTotal = dirs + files;
        if (totalRemote != visibleTotal) baseText += "  |  " + T("pane.filtered_count", visibleTotal, totalRemote);
        if (hiddenChecked > 0) baseText += T("pane.hidden_checked_warn", hiddenChecked);
        if (_engine.LastListingHiddenFilesMayBeIncomplete) baseText += "  " + T("pane.hidden_remote_incomplete");
        _lblRemoteSummary.Text = baseText;
    }

    private static ListViewItem CreateParentListItem(bool includePermissionsColumn = false)
    {
        var lvi = new ListViewItem("..", 0) { Tag = ParentDirectorySentinel.Instance };
        lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, "") { Tag = 0L });
        lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, "") { Tag = DateTime.MinValue });
        lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, T("type.parent")) { Tag = false });
        if (includePermissionsColumn) lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, "") { Tag = -1 });
        return lvi;
    }

    private void LoadLocalDirectory(string path, bool triggerSync = true)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            bool dirChanged = !string.Equals(_currentLocalPath, path, StringComparison.OrdinalIgnoreCase);
            _currentLocalPath = path;
            _txtLocalPath.Text = path;
            if (dirChanged)
            {
                _checkedLocalPaths.Clear(); _autoCheckedLocalPaths.Clear();
                if (_settings.ClearSearchOnDirectoryChange && !string.IsNullOrEmpty(_txtLocalSearch.Text)) _txtLocalSearch.Clear();
            }

            var di = new DirectoryInfo(path);
            var cache = new List<LocalEntryCacheItem>();
            var enumOpts = new EnumerationOptions { IgnoreInaccessible = true, ReturnSpecialDirectories = false, AttributesToSkip = 0 };
            foreach (var dir in di.EnumerateDirectories("*", enumOpts))
            {
                try { cache.Add(new LocalEntryCacheItem(dir.Name, dir.FullName, true, 0L, dir.LastWriteTime, dir.LastWriteTimeUtc, DirectoryDiffEngine.IsHiddenLocalItem(dir.Name, dir.Attributes))); } catch { }
            }
            foreach (var file in di.EnumerateFiles("*", enumOpts))
            {
                try { cache.Add(new LocalEntryCacheItem(file.Name, file.FullName, false, file.Length, file.LastWriteTime, file.LastWriteTimeUtc, DirectoryDiffEngine.IsHiddenLocalItem(file.Name, file.Attributes))); } catch { }
            }
            _cachedLocalItems = cache;
            if (!dirChanged && _checkedLocalPaths.Count > 0)
            {
                var liveSet = new HashSet<string>(cache.Select(x => x.FullPath), StringComparer.OrdinalIgnoreCase);
                _checkedLocalPaths.IntersectWith(liveSet);
            }
            _localSorter.SortColumn = 2;
            _localSorter.Order = SortOrder.Descending;
            RenderLocalList();

            if (triggerSync && !_suppressSyncNavigation && _chkSyncBrowse.Checked && _engine.IsConfigured) _ = TrySyncRemoteFromLocalAsync(path);
            else _ = RefreshDiffComparisonAsync();
        }
        catch (Exception ex) { EnqueueLog($"[Local Read Error] {ex.Message}"); }
    }

    private DiffFilterMode GetSelectedDiffFilterMode()
    {
        int idx = _cmbDiffFilter.SelectedIndex;
        return Enum.IsDefined(typeof(DiffFilterMode), idx) ? (DiffFilterMode)idx : DiffFilterMode.All;
    }

    private void ApplyDiffStyleToListViewItem(ListViewItem lvi, string itemName, FileDiffItemResult? diff, string baseTypeLabel)
    {
        if (!_chkDiffHighlight.Checked || _syncOutOfSync || !IsRemoteViewBoundToActiveSession() || diff == null || diff.Status == FileDiffStatus.Uncompared)
        {
            lvi.ForeColor = _theme.TextPrimary;
            lvi.BackColor = _theme.BgList;
            lvi.ToolTipText = itemName;
            return;
        }
        var style = DirectoryDiffEngine.GetVisualStyle(diff.Status, string.Equals(_theme.Name, "Dark", StringComparison.OrdinalIgnoreCase));
        lvi.ForeColor = string.IsNullOrEmpty(style.ForegroundHex) ? _theme.TextPrimary : ColorTranslator.FromHtml(style.ForegroundHex);
        lvi.BackColor = string.IsNullOrEmpty(style.BackgroundHex) ? _theme.BgList : ColorTranslator.FromHtml(style.BackgroundHex);
        lvi.ToolTipText = DirectoryDiffEngine.FormatDiffTooltip(itemName, diff, T);
        if (!string.IsNullOrEmpty(style.BadgeText) && lvi.SubItems.Count > 3) lvi.SubItems[3].Text = $"{style.BadgeText} {baseTypeLabel}";
    }

    private void RenderLocalList()
    {
        string keyword = _txtLocalSearch.Text.Trim();
        bool showHidden = _chkShowHidden.Checked;
        bool diffActive = _chkDiffHighlight.Checked && !_syncOutOfSync && IsRemoteViewBoundToActiveSession();
        var diffFilter = GetSelectedDiffFilterMode();

        var listItems = new List<ListViewItem>();
        string folderLabel = T("type.folder");
        string fileLabel = T("type.file");
        try { if (!string.IsNullOrWhiteSpace(_currentLocalPath) && Directory.GetParent(_currentLocalPath) != null) listItems.Add(CreateParentListItem()); } catch { }

        foreach (var item in _cachedLocalItems)
        {
            if (!showHidden && item.IsHidden) continue;
            if (!DirectoryDiffEngine.MatchesNameFilter(item.Name, keyword)) continue;
            FileDiffItemResult? diff = null;
            if (diffActive)
            {
                _currentDiffResult.LocalByFullPath.TryGetValue(item.FullPath, out diff);
                if (diff != null && !DirectoryDiffEngine.MatchesDiffFilter(diff.Status, diffFilter)) continue;
            }
            string baseType = item.IsDirectory ? folderLabel : fileLabel;
            var lvi = new ListViewItem(item.Name, item.IsDirectory ? 1 : 2) { Tag = item.FullPath, ToolTipText = item.Name, Checked = _checkedLocalPaths.Contains(item.FullPath) };
            lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, item.IsDirectory ? "" : FormatBytes(item.Size)) { Tag = item.IsDirectory ? 0L : item.Size });
            lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, item.ModifiedLocal.ToString("yyyy-MM-dd HH:mm")) { Tag = item.ModifiedLocal });
            lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, baseType) { Tag = item.IsDirectory });
            ApplyDiffStyleToListViewItem(lvi, item.Name, diff, baseType);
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
            _lvLocal.Sort();
        }
        finally { _lvLocal.EndUpdate(); _suppressCheckSummary = false; }
        AdjustFileListColumns(_lvLocal);
        UpdateLocalSummary();
        SyncActionMenuStates();
    }

    private async Task ConnectAsync()
    {
        if (_isTransferring || _isConnecting || _isRecoveryOperationRunning || _isRemoteMutationRunning || _isLocalZipExtracting) return;

        var enc = GetSelectedEncryptionOption();
        string host = GetEffectiveHostInput(enc);
        if (string.IsNullOrEmpty(host))
        {
            MessageBox.Show(this, T("msg.host_required"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (enc.IsS3() && (string.IsNullOrWhiteSpace(_txtUser.Text) || string.IsNullOrWhiteSpace(_txtPass.Text)))
        {
            MessageBox.Show(this, T("msg.s3_creds_required"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (enc.IsS3() && string.IsNullOrWhiteSpace(_txtHost.Text))
        {
            _txtHost.Text = host;
        }

        _isConnecting = true;
        InvalidateRemoteView(resetPathInput: false);
        SyncActionMenuStates();
        try
        {
            var resolved = BuildConnectionResolutionFromUi();
            if (!string.IsNullOrWhiteSpace(resolved.ConflictMessage))
            {
                MessageBox.Show(this, resolved.ConflictMessage, T("msg.conn_settings_conflict_title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            var info = resolved.Info;
            _connectedHostLabel = FtpTransferEngine.FormatConnectionDisplay(info);
            _connectedBookmarkName = _cmbBookmarks.SelectedItem is FtpBookmark activeBm && !string.IsNullOrWhiteSpace(activeBm.Name)
                ? activeBm.Name.Trim()
                : info.Host;
            var activeBookmarkForCtx = BuildCurrentBookmarkDraftForContext();
            await _engine.ConnectAsync(info, EnqueueLog, CancellationToken.None, ConfirmSftpHostKeyOnUi, ConfirmPlaintextFallbackOnUiAsync, activeBookmark: activeBookmarkForCtx);
            var serverCtx = _engine.ActiveServerContext ?? ServerProtectionHelper.BuildActiveServerContext(_engine.ActiveSessionId, info, activeBookmarkForCtx);
            UpdateActiveServerVisualIdentity();

            // P1-01: 接続先サイト固有の失敗リストを復元（別サーバーの失敗ジョブを混在させない）
            string siteKey = _engine.ActiveSiteKey;
            var siteFailures = _failedItemsBySite.TryGetValue(siteKey, out var savedList)
                ? new List<FailedTransferItem>(savedList)
                : new List<FailedTransferItem>();
            RenderFailedList(siteFailures);

            string initPath = string.IsNullOrWhiteSpace(_txtRemotePath.Text) ? "/" : _txtRemotePath.Text.Trim();
            await LoadRemoteDirectoryAsync(initPath, fromUserInput: true, triggerSync: false);

            // v1.3.1: 初期リモート一覧取得完了後に起点フォルダを確定し、イベント暴発なしで左右連動を初期化
            _syncLocalRoot = !string.IsNullOrWhiteSpace(activeBookmarkForCtx.LocalDir) && Directory.Exists(activeBookmarkForCtx.LocalDir)
                ? activeBookmarkForCtx.LocalDir
                : _currentLocalPath;
            _syncRemoteRoot = string.IsNullOrWhiteSpace(_currentRemotePath) ? "/" : FtpTransferEngine.NormalizeRemotePath(_currentRemotePath);
            _syncOutOfSync = false;
            _suppressSyncToggleEvent = true;
            try
            {
                _chkSyncBrowse.Checked = serverCtx.SyncBrowsingDefaultEnabled;
                if (_miViewSyncBrowse != null) _miViewSyncBrowse.Checked = serverCtx.SyncBrowsingDefaultEnabled;
            }
            finally
            {
                _suppressSyncToggleEvent = false;
            }
            if (serverCtx.SyncBrowsingDefaultEnabled)
            {
                EnqueueLog(T("sync.enabled_roots", _syncLocalRoot, _syncRemoteRoot));
            }
            await RefreshDiffComparisonAsync();

            // P2-12 & P2-01 (v1.4.3): 接続後の未解決復旧確認と件数バッジで同一の非同期取得結果を共用し、GUI スレッドでの同期ロック待機を完全排除
            var recState = await RefreshPendingRecoveryBadgeAsync();
            if (recState.Status == PendingRecoveryCheckStatus.Failed)
            {
                EnqueueLog($"[Recovery Check Error] {recState.ErrorMessage}");
            }
            else if (recState.Status == PendingRecoveryCheckStatus.Loaded && recState.Count > 0)
            {
                string recPromptText = _engine.IsReadOnlySession
                    ? T("recovery.connect_readonly_deferred", recState.Count, _engine.ActiveConnectionDisplay)
                    : T("recovery.connect_prompt", recState.Count, _engine.ActiveConnectionDisplay);
                var drRec = MessageBox.Show(
                    this,
                    recPromptText,
                    T("recovery.title"),
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button1);
                if (drRec == DialogResult.Yes)
                {
                    await ShowPendingRecoveryDialogAsync();
                }
            }
        }
        catch (Exception ex)
        {
            _connectedHostLabel = "";
            _connectedBookmarkName = "";
            _checkedRemotePaths.Clear(); _autoCheckedRemotePaths.Clear();
            _currentDiffResult = DirectoryDiffResult.Empty;
            _syncOutOfSync = false;
            _suppressSyncToggleEvent = true;
            try { _chkSyncBrowse.Checked = false; if (_miViewSyncBrowse != null) _miViewSyncBrowse.Checked = false; }
            finally { _suppressSyncToggleEvent = false; }
            InvalidateRemoteView(resetPathInput: true);
            UpdateActiveServerVisualIdentity();
            RenderLocalList();
            RenderFailedList(new List<FailedTransferItem>());
            EnqueueLog($"[Connection Error] {ex.Message}");
            MessageBox.Show(this, T("msg.connect_err", ex.Message), T("msg.connect_err_title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _isConnecting = false;
            SyncActionMenuStates();
        }
    }

    private async Task DisconnectAsync()
    {
        if (_isTransferring || _isRecoveryOperationRunning || _isRemoteMutationRunning) return;
        _connectedHostLabel = "";
        _connectedBookmarkName = "";
        _checkedRemotePaths.Clear(); _autoCheckedRemotePaths.Clear();
        _currentDiffResult = DirectoryDiffResult.Empty;
        Interlocked.Increment(ref _pendingRecoveryCheckSeq);
        _cachedPendingRecoveryState = new PendingRecoveryBadgeState(PendingRecoveryCheckStatus.Unknown, 0);
        _syncOutOfSync = false;
        _suppressSyncToggleEvent = true;
        try { _chkSyncBrowse.Checked = false; if (_miViewSyncBrowse != null) _miViewSyncBrowse.Checked = false; }
        finally { _suppressSyncToggleEvent = false; }
        await _engine.DisconnectAsync();
        InvalidateRemoteView(resetPathInput: true);
        UpdateActiveServerVisualIdentity();
        RenderLocalList();
        // P1-01: 切断時は表示中の失敗リストをクリア（サイト別履歴は _failedItemsBySite に保持）
        RenderFailedList(new List<FailedTransferItem>());
        SyncActionMenuStates();
        EnqueueLog("Disconnected from server.");
    }

    private async Task LoadRemoteDirectoryAsync(string path, bool fromUserInput = false, bool triggerSync = true)
    {
        if (!_engine.IsConfigured) return;
        int seq = Interlocked.Increment(ref _remoteLoadSeq);
        string reqSessionId = _engine.ActiveSessionId;
        // P2-02: 新しいディレクトリ一覧の読み込み開始時点で以前の一覧を操作対象として無効化
        _remoteListValid = false;
        SyncActionMenuStates();
        try
        {
            string target = fromUserInput
                ? FtpTransferEngine.NormalizeRemotePath(path)
                : FtpTransferEngine.ValidateExactRemotePath(path);
            var items = await _engine.ListDirectoryAsync(target, CancellationToken.None);
            if (seq != Volatile.Read(ref _remoteLoadSeq) ||
                !string.Equals(reqSessionId, _engine.ActiveSessionId, StringComparison.Ordinal))
            {
                return;
            }

            bool remoteDirChanged = !string.Equals(_remoteLoadedPath, target, StringComparison.Ordinal);
            if (remoteDirChanged)
            {
                _checkedRemotePaths.Clear(); _autoCheckedRemotePaths.Clear();
                if (_settings.ClearSearchOnDirectoryChange && !string.IsNullOrEmpty(_txtRemoteSearch.Text)) _txtRemoteSearch.Clear();
            }
            _cachedRemoteItems = items;
            if (!remoteDirChanged && _checkedRemotePaths.Count > 0)
            {
                var liveRemote = new HashSet<string>(items.Where(x => x.Name is not ("." or "..")).Select(x => x.FullName), StringComparer.Ordinal);
                _checkedRemotePaths.IntersectWith(liveRemote);
            }
            _currentRemotePath = target;
            _remoteLoadedPath = target;
            _remoteLoadedSessionId = reqSessionId;
            _remoteListValid = true;
            _txtRemotePath.Text = target;
            UpdateActiveServerVisualIdentity();
            RenderRemoteList();
            SyncActionMenuStates();
            if (triggerSync && !_suppressSyncNavigation && _chkSyncBrowse.Checked) TrySyncLocalFromRemote(target);
            // v2.0.0: 転送完了後のボタン復帰を差分計算でブロックしないよう、LoadLocalDirectory と同じ非同期更新へ統一
            _ = RefreshDiffComparisonAsync();

            var unsupported = _engine.LastBrowseUnsupportedEntries;
            if (unsupported.Count > 0)
            {
                string sample = string.Join(", ", unsupported.Take(3).Select(u => u.RawKey));
                if (unsupported.Count > 3) sample += $" (+{unsupported.Count - 3})";
                EnqueueLog(T("s3.unsupported_keys_skipped_log", target, unsupported.Count, sample, unsupported[0].Reason));
                _sslHint.Text = T("s3.unsupported_keys_skipped_status", unsupported.Count, sample);
            }
            else
            {
                _sslHint.Text = T("status.hint");
            }
        }
        catch (Exception ex)
        {
            if (seq == Volatile.Read(ref _remoteLoadSeq))
            {
                _remoteListValid = false;
                _remoteLoadedSessionId = "";
                _remoteLoadedPath = "";
                _cachedRemoteItems = Array.Empty<FtpListItem>();
                _lvRemote.Items.Clear();
                UpdateRemoteSummary();
                SyncActionMenuStates();
                EnqueueLog($"[Listing Error] {ex.Message}");
            }
        }
    }

    private void RenderRemoteList()
    {
        string keyword = _txtRemoteSearch.Text.Trim();
        bool showHidden = _chkShowHidden.Checked;
        bool diffActive = _chkDiffHighlight.Checked && !_syncOutOfSync && IsRemoteViewBoundToActiveSession();
        var diffFilter = GetSelectedDiffFilterMode();

        var filtered = _cachedRemoteItems
            .Where(x => x.Name is not ("." or ".."))
            .Where(x => showHidden || !DirectoryDiffEngine.IsHiddenRemoteItem(x.Name))
            .Where(x => DirectoryDiffEngine.MatchesNameFilter(x.Name, keyword));

        var listItems = new List<ListViewItem>();
        string folderLabel = T("type.folder");
        string fileLabel = T("type.file");
        if (_currentRemotePath != "/") listItems.Add(CreateParentListItem(includePermissionsColumn: true));

        foreach (var item in filtered)
        {
            FileDiffItemResult? diff = null;
            if (diffActive)
            {
                _currentDiffResult.RemoteByFullPath.TryGetValue(item.FullName, out diff);
                if (diff != null && !DirectoryDiffEngine.MatchesDiffFilter(diff.Status, diffFilter)) continue;
            }
            bool isDir = item.Type == FtpObjectType.Directory;
            string baseType = isDir ? folderLabel : fileLabel;
            var lvi = new ListViewItem(item.Name, isDir ? 1 : 2) { Tag = item, ToolTipText = item.Name, Checked = _checkedRemotePaths.Contains(item.FullName) };
            lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, isDir ? "" : FormatBytes(item.Size)) { Tag = isDir ? 0L : item.Size });
            lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, item.Modified > DateTime.MinValue ? item.Modified.ToString("yyyy-MM-dd HH:mm") : "") { Tag = item.Modified });
            lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, baseType) { Tag = isDir });
            lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, RemotePermissionHelper.FormatListItemPermissions(item)) { Tag = RemotePermissionHelper.GetSortKey(item) });
            ApplyDiffStyleToListViewItem(lvi, item.Name, diff, baseType);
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
        finally { _lvRemote.EndUpdate(); _suppressCheckSummary = false; }
        AdjustFileListColumns(_lvRemote);
        UpdateRemoteSummary();
        SyncActionMenuStates();
    }

    private List<RemoteSelectionTarget> GetCheckedRemoteTargets()
    {
        var result = new List<RemoteSelectionTarget>();
        foreach (var item in _cachedRemoteItems)
        {
            if (item.Name is "." or "..") continue;
            if (_checkedRemotePaths.Contains(item.FullName))
                result.Add(new RemoteSelectionTarget(item.FullName, item.Name, item.Type == FtpObjectType.Directory, item.Size));
        }
        return result;
    }

    private LocalSelectionTarget[] GetCheckedLocalTargets()
    {
        var result = new List<LocalSelectionTarget>();
        foreach (var item in _cachedLocalItems)
        {
            if (_checkedLocalPaths.Contains(item.FullPath))
                result.Add(new LocalSelectionTarget(item.FullPath, item.IsDirectory));
        }
        return result.ToArray();
    }

    private bool ConfirmUpload(LocalSelectionTarget[] localTargets, string? explicitRemotePath = null)
    {
        var displayItems = FtpTransferEngine.FormatUploadConfirmDisplayItems(
            localTargets,
            T("msg.upload_type_unknown_tag"),
            out int sameDestConflicts,
            out string[] conflictDetails);
        string conflictWarn = "";
        if (sameDestConflicts > 0)
        {
            // P2-02 (v1.2.4): 5 組以上の競合でも全組の採用側・未送信側を省略せず確認できるよう全件を渡す
            string detailBlock = string.Join(Environment.NewLine, conflictDetails);
            conflictWarn = T("msg.upload_confirm_same_dest_warn", sameDestConflicts, detailBlock);
        }
        return ConfirmUpload(
            displayItems,
            explicitRemotePath,
            preformattedDisplayNames: true,
            extraWarningText: conflictWarn,
            useScrollableDialog: conflictDetails.Length > 8);
    }

    private Task<bool> ConfirmResolvedUnknownTargetsAsync(IReadOnlyList<ResolvedUnknownLocalTargetInfo> resolvedTargets)
    {
        if (resolvedTargets.Count == 0) return Task.FromResult(true);

        bool AskOnUi()
        {
            // P2-03: 11件以上の対象も省略せず全件スクロール確認でき、探索エラー件数も明示する専用ダイアログを使用
            var sb = new StringBuilder();
            int totalFiles = 0;
            long totalBytes = 0;
            int totalScanErrors = 0;
            foreach (var item in resolvedTargets)
            {
                totalFiles += item.FileCount;
                totalBytes += item.TotalBytes;
                totalScanErrors += item.ScanErrorCount;
                string detail = item.IsDirectory
                    ? T("msg.unknown_target_dir_item", item.LocalPath, item.FileCount, FormatBytes(item.TotalBytes))
                    : T("msg.unknown_target_file_item", item.LocalPath, FormatBytes(item.TotalBytes));
                if (item.ScanErrorCount > 0)
                {
                    detail += " " + T("msg.unknown_target_scan_err_suffix", item.ScanErrorCount);
                }
                sb.AppendLine($"- {detail}");
            }

            string summaryLine = T("msg.confirm_unknown_targets_summary", resolvedTargets.Count, totalFiles, FormatBytes(totalBytes));
            if (totalScanErrors > 0)
            {
                summaryLine += Environment.NewLine + T("msg.confirm_unknown_targets_scan_err_warn", totalScanErrors);
            }

            using var dlg = new Form
            {
                Text = T("msg.confirm_unknown_targets_title"),
                AutoScaleMode = AutoScaleMode.Dpi,
                ClientSize = new Size(ScaleDpi(760), ScaleDpi(460)),
                MinimumSize = new Size(ScaleDpi(560), ScaleDpi(340)),
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.Sizable,
                MaximizeBox = false,
                MinimizeBox = false,
                BackColor = _theme.BgWindow,
                ForeColor = _theme.TextPrimary,
                Font = Font
            };
            if (_appIcon != null) dlg.Icon = _appIcon;
            ApplyResponsiveDialogBounds(dlg, 760, 460, 440, 300);

            var lblHeader = new Label
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                MaximumSize = new Size(Math.Max(ScaleDpi(320), dlg.ClientSize.Width - ScaleDpi(24)), 0),
                Padding = new Padding(ScaleDpi(12), ScaleDpi(12), ScaleDpi(12), ScaleDpi(8)),
                Text = T("msg.confirm_unknown_targets_body", resolvedTargets.Count, summaryLine),
                ForeColor = _theme.TextPrimary
            };
            dlg.SizeChanged += (_, _) => lblHeader.MaximumSize = new Size(Math.Max(ScaleDpi(240), dlg.ClientSize.Width - ScaleDpi(24)), 0);

            var txtList = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                BackColor = _theme.BgSubPanel,
                ForeColor = _theme.TextPrimary,
                Font = new Font("Consolas", 9.5f),
                Text = sb.ToString()
            };

            var btnPanel = CreateDialogButtonPanel(new Padding(ScaleDpi(10), ScaleDpi(8), ScaleDpi(12), ScaleDpi(10)), _theme.BgWindow);
            var btnNo = CreateDialogButton(T("common.cancel"), padH: 14);
            var btnYes = CreateDialogButton(T("common.ok"), bold: true, padH: 14);
            btnNo.DialogResult = DialogResult.Cancel;
            btnYes.DialogResult = DialogResult.OK;
            ThemeManager.StyleButton(btnNo, _theme);
            ThemeManager.StyleButton(btnYes, _theme, _theme.AccentWarning);
            btnPanel.Controls.Add(btnNo);
            btnPanel.Controls.Add(btnYes);

            dlg.Controls.Add(txtList);
            dlg.Controls.Add(lblHeader);
            dlg.Controls.Add(btnPanel);
            dlg.CancelButton = btnNo;
            dlg.AcceptButton = btnNo; // 安全側を既定ボタンにする

            return dlg.ShowDialog(this) == DialogResult.OK;
        }

        if (InvokeRequired)
        {
            return Task.FromResult((bool)Invoke(new Func<bool>(AskOnUi)));
        }
        return Task.FromResult(AskOnUi());
    }

    private bool ConfirmUpload(string[] localPaths, string? explicitRemotePath = null, bool preformattedDisplayNames = false, string extraWarningText = "", bool useScrollableDialog = false)
    {
        var names = preformattedDisplayNames
            ? localPaths.ToList()
            : localPaths
                .Select(p =>
                {
                    string n = Path.GetFileName(p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    return string.IsNullOrEmpty(n) ? p : n;
                })
                .ToList();

        var sb = new StringBuilder();
        foreach (var n in names.Take(8))
        {
            sb.AppendLine($"  - {n}");
        }
        if (names.Count > 8)
        {
            sb.AppendLine(T("msg.upload_confirm_more", names.Count - 8));
        }
        if (!string.IsNullOrEmpty(extraWarningText))
        {
            sb.Append(extraWarningText);
        }

        string pcBackupStatus = _chkUploadBackup.Checked
            ? (!string.IsNullOrWhiteSpace(_txtUploadBackupDir.Text)
                ? T("backup.confirm_on", FtpTransferEngine.BuildBackupPreviewFolder(_txtUploadBackupDir.Text.Trim(), GetCurrentBackupSiteLabel()))
                : T("backup.confirm_unset"))
            : T("backup.confirm_off");
        string serverArchiveStatus = GetSelectedRemoteArchiveMode() switch
        {
            RemoteOldFileArchiveMode.RenameInPlace => T("remote_archive.confirm_rename") + Environment.NewLine + T("remote_archive.confirm_rename_warn"),
            RemoteOldFileArchiveMode.MoveToTrashDir => T("remote_archive.confirm_trash", GetCurrentRemoteArchiveTrashDirOrDefault()) + Environment.NewLine + T("remote_archive.confirm_trash_warn"),
            _ => T("remote_archive.confirm_off")
        };
        string backupStatus = $"{pcBackupStatus}{Environment.NewLine}{serverArchiveStatus}";

        string actualTarget = string.IsNullOrWhiteSpace(_engine.ActiveConnectionDisplay)
            ? _connectedHostLabel
            : _engine.ActiveConnectionDisplay;

        if (!_settings.ConfirmBeforeUpload)
        {
            return true;
        }

        string effectiveRemote = string.IsNullOrWhiteSpace(explicitRemotePath) ? _currentRemotePath : explicitRemotePath;
        string bookmarkLabel = GetCurrentBackupSiteLabel();
        bool hasLikelyOverwrite = false;
        if (IsRemoteViewBoundToActiveSession() &&
            string.Equals(FtpTransferEngine.NormalizeRemotePath(effectiveRemote), FtpTransferEngine.NormalizeRemotePath(_remoteLoadedPath), StringComparison.Ordinal))
        {
            var remoteNames = new HashSet<string>(
                _cachedRemoteItems.Where(x => x != null && !string.IsNullOrEmpty(x.Name) && x.Name is not ("." or "..")).Select(x => x.Name),
                StringComparer.OrdinalIgnoreCase);
            foreach (string rawItem in names)
            {
                string leaf = rawItem.Trim();
                int tagIdx = leaf.IndexOf(" [", StringComparison.Ordinal);
                if (tagIdx > 0) leaf = leaf[..tagIdx].Trim();
                leaf = Path.GetFileName(leaf.TrimEnd('/', '\\'));
                if (!string.IsNullOrEmpty(leaf) && remoteNames.Contains(leaf))
                {
                    hasLikelyOverwrite = true;
                    break;
                }
            }
        }

        string headline = hasLikelyOverwrite
            ? T("msg.upload_confirm_bookmark_overwrite", bookmarkLabel)
            : T("msg.upload_confirm_bookmark_normal", bookmarkLabel);

        string envBanner = _engine.ActiveServerContext != null
            ? $"{ServerProtectionHelper.FormatSessionBadgeText(_engine.ActiveServerContext, T)}{Environment.NewLine}"
            : "";
        string fullMessage = envBanner + T("msg.upload_confirm_body", $"{actualTarget}  {effectiveRemote}", localPaths.Length, sb.ToString().TrimEnd(), backupStatus);

        using var dlg = new Form
        {
            Text = T("msg.upload_confirm_title"),
            AutoScaleMode = AutoScaleMode.Dpi,
            ClientSize = useScrollableDialog ? new Size(ScaleDpi(740), ScaleDpi(500)) : new Size(ScaleDpi(620), ScaleDpi(440)),
            MinimumSize = new Size(ScaleDpi(500), ScaleDpi(360)),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.Sizable,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowIcon = true,
            BackColor = _theme.BgWindow,
            ForeColor = _theme.TextPrimary,
            Font = Font,
            Padding = new Padding(ScaleDpi(14))
        };
        if (_appIcon != null) dlg.Icon = _appIcon;
        ApplyResponsiveDialogBounds(dlg, useScrollableDialog ? 740 : 620, useScrollableDialog ? 500 : 440, 420, 300);

        // v2.7.41 (P2-04): 長い見出し・詳細本文・スキップ設定を統合スクロール領域へ収め、
        // フッターの操作ボタン (OK / キャンセル) を常時固定表示する。
        var bodyScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = _theme.BgWindow };
        var bodyTbl = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = _theme.BgWindow,
            Margin = Padding.Empty
        };
        bodyTbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        bodyTbl.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        bodyTbl.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        bodyTbl.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var lblHeadline = new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size + 1.0f, FontStyle.Bold),
            ForeColor = hasLikelyOverwrite ? _theme.AccentWarning : _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, ScaleDpi(8)),
            Text = headline
        };

        string normConfirmMsg = fullMessage.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
        var txt = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = !useScrollableDialog,
            BackColor = _theme.BgSubPanel,
            ForeColor = _theme.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
            Font = useScrollableDialog ? new Font("Consolas", 9.5f) : Font,
            Text = normConfirmMsg,
            Margin = new Padding(0, 0, 0, ScaleDpi(8))
        };

        var chkSkipFuture = new CheckBox
        {
            AutoSize = true,
            Text = T("msg.upload_confirm_skip_future"),
            ForeColor = _theme.TextSecondary,
            Margin = new Padding(0, ScaleDpi(4), 0, ScaleDpi(4)),
            Checked = false
        };

        bodyTbl.Controls.Add(lblHeadline, 0, 0);
        bodyTbl.Controls.Add(txt, 0, 1);
        bodyTbl.Controls.Add(chkSkipFuture, 0, 2);
        bodyScroll.Controls.Add(bodyTbl);

        var btnPanel = CreateDialogButtonPanel(new Padding(0, ScaleDpi(10), 0, ScaleDpi(2)), _theme.BgWindow);
        var btnCancel = CreateDialogButton(T("common.cancel"), padH: 16);
        var btnOk = CreateDialogButton(T("common.ok"), bold: true, padH: 18);
        btnCancel.DialogResult = DialogResult.Cancel;
        btnOk.DialogResult = DialogResult.OK;
        ThemeManager.StyleButton(btnCancel, _theme);
        ThemeManager.StyleButton(btnOk, _theme, hasLikelyOverwrite ? _theme.AccentWarning : _theme.AccentSuccess);
        btnPanel.Controls.Add(btnCancel);
        btnPanel.Controls.Add(btnOk);

        void SyncConfirmWrapWidths()
        {
            if (dlg.IsDisposed) return;
            float curDpi = dlg.IsHandleCreated && dlg.DeviceDpi > 0 ? dlg.DeviceDpi : DeviceDpi;
            int availW = bodyScroll.ClientSize.Width > 0 ? bodyScroll.ClientSize.Width : Math.Max(120, dlg.ClientSize.Width - dlg.Padding.Horizontal);
            int maxW = Math.Max(80, availW - SystemInformation.VerticalScrollBarWidth - ScaleForDpi(10, curDpi));
            lblHeadline.MaximumSize = new Size(maxW, 0);
            ApplyWrappingSizeToCheckableControl(chkSkipFuture, maxW, curDpi);
            var mBody = TextRenderer.MeasureText(normConfirmMsg, txt.Font, new Size(Math.Max(80, maxW - ScaleForDpi(14, curDpi)), int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl);
            int targetH = Math.Max(ScaleForDpi(160, curDpi), Math.Min(ScaleForDpi(520, curDpi), mBody.Height + ScaleForDpi(24, curDpi)));
            txt.MinimumSize = new Size(maxW, targetH);
            txt.Height = targetH;
            ClampFooterButtonsToPanelWidth(btnPanel, curDpi);
        }
        dlg.SizeChanged += (_, _) => SyncConfirmWrapWidths();
        dlg.Shown += (_, _) => SyncConfirmWrapWidths();
        dlg.DpiChanged += (_, _) => SyncConfirmWrapWidths();
        bodyScroll.SizeChanged += (_, _) => SyncConfirmWrapWidths();

        dlg.Controls.Add(bodyScroll);
        dlg.Controls.Add(btnPanel);
        dlg.CancelButton = btnCancel;
        dlg.AcceptButton = btnOk;
        SyncConfirmWrapWidths();

        bool confirmed = dlg.ShowDialog(this) == DialogResult.OK;
        if (confirmed && chkSkipFuture.Checked)
        {
            _settings.ConfirmBeforeUpload = false;
            _chkConfirmBeforeUpload.Checked = false;
            AppSettingsManager.Save(_settings);
        }
        return confirmed;
    }

    private bool TryGetSingleSelectedLocalZipPath(out string zipPath)
    {
        zipPath = "";
        var candidates = new List<string>();
        foreach (string p in _checkedLocalPaths)
        {
            if (LocalZipExtractor.IsZipFilePath(p)) candidates.Add(p);
        }
        if (candidates.Count == 0 && _lvLocal.SelectedItems.Count == 1 && _lvLocal.SelectedItems[0].Tag is string selPath && LocalZipExtractor.IsZipFilePath(selPath))
        {
            candidates.Add(selPath);
        }
        if (candidates.Count == 1)
        {
            zipPath = candidates[0];
            return true;
        }
        return false;
    }

    private async Task ExtractSelectedLocalZipPromptAsync()
    {
        if (_isTransferring || _isConnecting || _isRecoveryOperationRunning || _isRemoteMutationRunning || _isLocalZipExtracting)
        {
            MessageBox.Show(this, T("msg.transfer_busy"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!TryGetSingleSelectedLocalZipPath(out string zipPath))
        {
            MessageBox.Show(this, T("zip.err_select_one"), T("zip.dlg_title"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string parentDir = Path.GetDirectoryName(zipPath) ?? _currentLocalPath;
        string defaultFolder = LocalZipExtractor.BuildDefaultFolderName(zipPath);

        using var dlg = new Form
        {
            Text = T("zip.dlg_title"),
            AutoScaleMode = AutoScaleMode.Dpi,
            ClientSize = new Size(ScaleDpi(620), ScaleDpi(380)),
            MinimumSize = new Size(ScaleDpi(500), ScaleDpi(320)),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.Sizable,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = _theme.BgWindow,
            ForeColor = _theme.TextPrimary,
            Font = Font,
            Padding = new Padding(ScaleDpi(14))
        };
        if (_appIcon != null) dlg.Icon = _appIcon;
        ApplyResponsiveDialogBounds(dlg, 620, 380, 420, 280);

        var contentLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            AutoScroll = true,
            BackColor = _theme.BgWindow,
            Margin = Padding.Empty,
            Padding = new Padding(0, 0, ScaleDpi(4), 0)
        };
        contentLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        for (int r = 0; r < 6; r++) contentLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var lblSrc = new Label
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            Text = T("zip.dlg_source", Path.GetFileName(zipPath)),
            Margin = new Padding(0, 0, 0, ScaleDpi(10)),
            Font = new Font(Font, FontStyle.Bold)
        };
        var lblFolder = new Label
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            Text = T("zip.dlg_folder_label"),
            Margin = new Padding(0, ScaleDpi(2), 0, ScaleDpi(4))
        };
        var txtFolder = new TextBox
        {
            Dock = DockStyle.Fill,
            Text = defaultFolder,
            BackColor = _theme.BgInput,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, ScaleDpi(10))
        };
        var lblPreview = new Label
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            ForeColor = _theme.TextSecondary,
            Margin = new Padding(0, 0, 0, ScaleDpi(8))
        };
        var lblNote = new Label
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            ForeColor = _theme.TextSecondary,
            Margin = new Padding(0, 0, 0, ScaleDpi(10)),
            Text = T("zip.dlg_note")
        };
        var chkOverwrite = new CheckBox
        {
            AutoSize = true,
            Text = T("zip.dlg_overwrite"),
            Checked = false,
            Margin = new Padding(0, ScaleDpi(2), 0, ScaleDpi(6))
        };

        contentLayout.Controls.Add(lblSrc, 0, 0);
        contentLayout.Controls.Add(lblFolder, 0, 1);
        contentLayout.Controls.Add(txtFolder, 0, 2);
        contentLayout.Controls.Add(lblPreview, 0, 3);
        contentLayout.Controls.Add(lblNote, 0, 4);
        contentLayout.Controls.Add(chkOverwrite, 0, 5);
        AttachDialogWrapTracking(dlg, contentLayout, lblSrc, lblFolder, lblPreview, lblNote, chkOverwrite);

        var btnPanel = CreateDialogButtonPanel(new Padding(0, ScaleDpi(10), 0, ScaleDpi(2)), _theme.BgWindow);
        var btnCancel = CreateDialogButton(T("common.cancel"), padH: 16);
        var btnExtract = CreateDialogButton(T("zip.dlg_extract_btn"), bold: true, padH: 18);
        btnCancel.DialogResult = DialogResult.Cancel;
        ThemeManager.StyleButton(btnCancel, _theme);
        ThemeManager.StyleButton(btnExtract, _theme, _theme.AccentPrimary);
        btnExtract.Click += (_, _) =>
        {
            string chosen = txtFolder.Text.Trim();
            if (string.IsNullOrWhiteSpace(chosen))
            {
                MessageBox.Show(dlg, T("zip.err_folder_required"), T("zip.dlg_title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            try
            {
                string resolved = LocalZipExtractor.ResolveSafeDestinationDirectory(parentDir, chosen);
                if (Directory.Exists(resolved))
                {
                    var dr = MessageBox.Show(dlg, T("zip.confirm_existing_dir", chosen), T("zip.dlg_title"), MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                    if (dr != DialogResult.Yes) return;
                }
                dlg.DialogResult = DialogResult.OK;
                dlg.Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show(dlg, ex.Message, T("zip.dlg_title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        btnPanel.Controls.Add(btnCancel);
        btnPanel.Controls.Add(btnExtract);

        void SyncZipDialogWrapWidths(bool autoGrowHeight)
        {
            int wrapW = Math.Max(ScaleDpi(280), contentLayout.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - ScaleDpi(8));
            lblSrc.MaximumSize = new Size(wrapW, 0);
            lblFolder.MaximumSize = new Size(wrapW, 0);
            lblPreview.MaximumSize = new Size(wrapW, 0);
            lblNote.MaximumSize = new Size(wrapW, 0);
            chkOverwrite.MaximumSize = new Size(wrapW, 0);
            if (autoGrowHeight)
            {
                contentLayout.PerformLayout();
                btnPanel.PerformLayout();
                int neededH = contentLayout.GetPreferredSize(new Size(wrapW, 0)).Height
                              + btnPanel.GetPreferredSize(Size.Empty).Height
                              + dlg.Padding.Vertical
                              + ScaleDpi(18);
                int maxH = Math.Max(ScaleDpi(380), (int)(Screen.FromControl(this).WorkingArea.Height * 0.80));
                if (neededH > dlg.ClientSize.Height)
                {
                    dlg.ClientSize = new Size(dlg.ClientSize.Width, Math.Min(neededH, maxH));
                }
            }
        }

        void UpdatePreview()
        {
            string name = txtFolder.Text.Trim();
            lblPreview.Text = T("zip.dlg_dest_preview", string.IsNullOrEmpty(name) ? parentDir : Path.Combine(parentDir, name));
        }
        txtFolder.TextChanged += (_, _) => UpdatePreview();
        UpdatePreview();

        dlg.Controls.Add(contentLayout);
        dlg.Controls.Add(btnPanel);
        dlg.CancelButton = btnCancel;
        dlg.AcceptButton = btnExtract;
        dlg.SizeChanged += (_, _) => SyncZipDialogWrapWidths(autoGrowHeight: false);
        dlg.Shown += (_, _) => SyncZipDialogWrapWidths(autoGrowHeight: true);
        SyncZipDialogWrapWidths(autoGrowHeight: false);

        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        string targetFolderName = txtFolder.Text.Trim();
        bool overwrite = chkOverwrite.Checked;
        _isLocalZipExtracting = true;
        SyncActionMenuStates();
        using var zipCts = new CancellationTokenSource();
        using var progDlg = new Form
        {
            Text = T("zip.progress_title"),
            AutoScaleMode = AutoScaleMode.Dpi,
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.Sizable,
            MaximizeBox = false,
            MinimizeBox = false,
            ControlBox = false,
            BackColor = _theme.BgWindow,
            ForeColor = _theme.TextPrimary,
            Font = Font,
            Padding = new Padding(ScaleDpi(14))
        };
        if (_appIcon != null) progDlg.Icon = _appIcon;
        ApplyResponsiveDialogBounds(progDlg, 540, 240, 380, 210);
        // v2.7.41 / v2.7.41 (P2-04 / P2-06): 進捗サマリーと長い処理中ファイル名を統合スクロール領域へ収め、
        // 極小画面や長文サマリーでもプログレスバーとキャンセルボタンを確実に下部固定表示する。
        var progBodyScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = _theme.BgWindow };
        var progBodyTbl = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = _theme.BgWindow,
            Margin = Padding.Empty
        };
        progBodyTbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        progBodyTbl.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        progBodyTbl.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var lblProg = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = T("zip.progress_preparing"),
            Margin = new Padding(0, 0, 0, ScaleDpi(8))
        };
        var txtProgEntry = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            WordWrap = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = _theme.BgSubPanel,
            ForeColor = _theme.TextSecondary,
            Height = ScaleDpi(64),
            Text = Path.GetFileName(zipPath)
        };
        progBodyTbl.Controls.Add(lblProg, 0, 0);
        progBodyTbl.Controls.Add(txtProgEntry, 0, 1);
        progBodyScroll.Controls.Add(progBodyTbl);

        var barHost = new Panel { Dock = DockStyle.Bottom, Height = ScaleDpi(32), Padding = new Padding(0, ScaleDpi(8), 0, ScaleDpi(2)), BackColor = _theme.BgWindow };
        var barProg = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 30 };
        barHost.Controls.Add(barProg);
        var progBtnPanel = CreateDialogButtonPanel(new Padding(0, ScaleDpi(8), 0, ScaleDpi(2)), _theme.BgWindow);
        var btnProgCancel = CreateDialogButton(T("common.cancel"), padH: 16);
        ThemeManager.StyleButton(btnProgCancel, _theme, _theme.AccentDanger);
        btnProgCancel.Click += (_, _) => { btnProgCancel.Enabled = false; zipCts.Cancel(); };
        progBtnPanel.Controls.Add(btnProgCancel);
        progDlg.Controls.Add(progBodyScroll);
        progDlg.Controls.Add(barHost);
        progDlg.Controls.Add(progBtnPanel);
        AttachDialogWrapTracking(progDlg, progBodyScroll, lblProg);

        var progress = new Progress<LocalZipExtractProgress>(p =>
        {
            if (progDlg.IsDisposed) return;
            if (p.TotalFiles > 0)
            {
                if (barProg.Style != ProgressBarStyle.Continuous) barProg.Style = ProgressBarStyle.Continuous;
                barProg.Maximum = Math.Max(1, p.TotalFiles);
                barProg.Value = Math.Clamp(p.ProcessedFiles, 0, barProg.Maximum);
            }
            lblProg.Text = T("zip.progress_status", p.ProcessedFiles, p.TotalFiles, FormatBytes(p.ExtractedBytes), FormatBytes(p.TotalDeclaredBytes), "").TrimEnd(' ', '-', '—', ':');
            txtProgEntry.Text = string.IsNullOrWhiteSpace(p.CurrentEntryName) ? "" : p.CurrentEntryName;
        });

        Task<LocalZipExtractResult>? extractTask = null;
        progDlg.Shown += async (_, _) =>
        {
            extractTask = LocalZipExtractor.ExtractToSubfolderAsync(zipPath, targetFolderName, overwriteExistingFiles: overwrite, ct: zipCts.Token, progress: progress);
            try { await extractTask; } catch { }
            if (!progDlg.IsDisposed) progDlg.Close();
        };

        try
        {
            progDlg.ShowDialog(this);
            var result = await extractTask!;
            string doneMsg = T("zip.done_status", Path.GetFileName(result.DestinationDirectory), result.ExtractedFileCount, FormatBytes(result.TotalExtractedBytes));
            EnqueueLog($"[ZIP] {doneMsg} -> {result.DestinationDirectory}");
            _lblStatus.Text = doneMsg;
            LoadLocalDirectory(_currentLocalPath, triggerSync: false);
        }
        catch (LocalZipExtractCanceledException zipCancelEx)
        {
            string cancelMsg = zipCancelEx.IsExistingDestination
                ? T("zip.canceled_partial_status", zipCancelEx.AppliedFileCount, zipCancelEx.RemainingFileCount)
                : T("zip.canceled_status");
            EnqueueLog($"[ZIP] {cancelMsg}");
            _lblStatus.Text = cancelMsg;
            if (zipCancelEx.IsExistingDestination && zipCancelEx.AppliedFileCount > 0)
            {
                MessageBox.Show(this, cancelMsg, T("zip.dlg_title"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            LoadLocalDirectory(_currentLocalPath, triggerSync: false);
        }
        catch (OperationCanceledException)
        {
            string cancelMsg = T("zip.canceled_status");
            EnqueueLog($"[ZIP] {cancelMsg}");
            _lblStatus.Text = cancelMsg;
            LoadLocalDirectory(_currentLocalPath, triggerSync: false);
        }
        catch (Exception ex)
        {
            string errMsg = T("zip.err_failed", ex.Message);
            EnqueueLog($"[ZIP Error] {errMsg}");
            MessageBox.Show(this, errMsg, T("zip.dlg_title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            LoadLocalDirectory(_currentLocalPath, triggerSync: false);
        }
        finally
        {
            _isLocalZipExtracting = false;
            SyncActionMenuStates();
        }
    }

    private async Task StartPreviewAsync()
    {
        if (_isTransferring)
        {
            MessageBox.Show(this, T("msg.transfer_busy"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var localTargets = GetCheckedLocalTargets();
        var localPaths = localTargets.Select(t => t.LocalPath).ToArray();
        var remoteTargets = GetCheckedRemoteTargets();

        if (localTargets.Length > 0 && remoteTargets.Count == 0)
        {
            string previewSessionId = _engine.ActiveSessionId;
            string previewRemoteTarget = IsRemoteViewBoundToActiveSession() ? _remoteLoadedPath : _currentRemotePath;
            SetTransferUiState(true, scanning: true, previewScanning: true);
            _transferCts = new CancellationTokenSource();
            TransferPreviewResult? preview = null;
            try
            {
                preview = await FtpTransferEngine.BuildUploadPreviewAsync(localTargets, previewRemoteTarget, UpdateScanCounters, _transferCts.Token, _engine.ActiveConnectionInfo, previewSessionId);
            }
            catch (Exception ex)
            {
                EnqueueLog($"[Preview Error] {ex.Message}");
                MessageBox.Show(this, T("preview.err", ex.Message), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _transferCts?.Dispose();
                _transferCts = null;
                SetTransferUiState(false, scanning: false);
            }

            if (preview == null) return;
            if (preview.WasCanceled)
            {
                _lblStatus.Text = T("preview.canceled");
                return;
            }

            _lblStatus.Text = T("status.ready");
            bool sameSession = IsRemoteViewBoundToActiveSession() && string.Equals(previewSessionId, _engine.ActiveSessionId, StringComparison.Ordinal);
            bool runNow = ShowTransferPreviewDialog(preview, canRunNow: sameSession && preview.TotalFiles > 0);
            if (runNow)
            {
                await ExecutePreparedUploadAsync(localPaths, preview.Jobs, preview.ScanErrors, previewSessionId, preview.DestinationRoot);
            }
            return;
        }

        if (remoteTargets.Count > 0 && localPaths.Length == 0)
        {
            if (!_engine.IsConfigured)
            {
                MessageBox.Show(this, T("msg.connect_first"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string previewSessionId = _engine.ActiveSessionId;
            string activeFilter = _chkEnableFilter.Checked ? _txtFilterFolder.Text.Trim() : "";
            SetTransferUiState(true, scanning: true, previewScanning: true);
            _transferCts = new CancellationTokenSource();
            TransferPreviewResult? preview = null;
            try
            {
                preview = await _engine.BuildDownloadPreviewAsync(
                    remoteTargets,
                    activeFilter,
                    _currentLocalPath,
                    _chkSkipSameSize.Checked,
                    EnqueueLog,
                    UpdateScanCounters,
                    _transferCts.Token);
            }
            catch (Exception ex)
            {
                EnqueueLog($"[Preview Error] {ex.Message}");
                MessageBox.Show(this, T("preview.err", ex.Message), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _transferCts?.Dispose();
                _transferCts = null;
                SetTransferUiState(false, scanning: false);
            }

            if (preview == null) return;
            if (preview.WasCanceled)
            {
                _lblStatus.Text = T("preview.canceled");
                return;
            }

            _lblStatus.Text = T("status.ready");
            bool sameSession = IsRemoteViewBoundToActiveSession() && string.Equals(previewSessionId, _engine.ActiveSessionId, StringComparison.Ordinal);
            bool runNow = ShowTransferPreviewDialog(preview, canRunNow: sameSession && preview.TotalFiles > 0);
            if (runNow)
            {
                await ExecutePreparedDownloadAsync(preview.Jobs, preview.ScanErrors, previewSessionId);
            }
            return;
        }

        MessageBox.Show(this, T("msg.preview_select_first"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private UploadOverwritePolicy CreateUploadOverwritePolicy()
    {
        return new UploadOverwritePolicy(_settings.AlwaysOverwriteOnUpload)
        {
            ConfirmOverwriteAsync = info =>
            {
                if (IsDisposed || !IsHandleCreated)
                    return Task.FromResult(UploadOverwriteDecision.CancelTransfer);

                if (InvokeRequired)
                {
                    var decision = (UploadOverwriteDecision)Invoke(new Func<UploadOverwriteDecision>(() => ShowUploadOverwriteDialog(info)));
                    return Task.FromResult(decision);
                }
                return Task.FromResult(ShowUploadOverwriteDialog(info));
            },
            OnAlwaysOverwriteEnabled = () =>
            {
                void ApplyAlways()
                {
                    _settings.AlwaysOverwriteOnUpload = true;
                    _miCmdConfirmOverwrite.Checked = false;
                    AppSettingsManager.Save(_settings);
                }

                if (!IsDisposed && IsHandleCreated && InvokeRequired)
                {
                    try { BeginInvoke((Action)ApplyAlways); } catch { }
                }
                else if (!IsDisposed)
                {
                    ApplyAlways();
                }
            },
            ConfirmBatchPreservationReuploadAsync = (pendingCount, presDir, normalBkOn, tok) =>
            {
                if (tok.IsCancellationRequested || IsDisposed || !IsHandleCreated) return Task.FromResult(false);
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || tok.IsCancellationRequested) { tcs.TrySetResult(false); return; }
                    string bkLabel = normalBkOn ? "ON" : "OFF (復旧専用保全を実行)";
                    var dr = MessageBox.Show(
                        this,
                        T("recovery.preservation_confirm_body", pendingCount, presDir, bkLabel),
                        T("recovery.preservation_confirm_title"),
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button2);
                    tcs.TrySetResult(dr == DialogResult.Yes);
                }));
                return tcs.Task;
            },
            ConfirmStrictServerMutationAsync = (req, tok) =>
            {
                if (tok.IsCancellationRequested || IsDisposed || !IsHandleCreated) return Task.FromResult(false);
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || tok.IsCancellationRequested) { tcs.TrySetResult(false); return; }
                    var dr = MessageBox.Show(
                        this,
                        T("recovery.strict_confirm_body", req.OperationKind, req.TargetPath, req.Summary),
                        T("recovery.strict_confirm_title"),
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button2);
                    tcs.TrySetResult(dr == DialogResult.Yes);
                }));
                return tcs.Task;
            }
        };
    }

    private UploadOverwriteDecision ShowUploadOverwriteDialog(UploadOverwritePromptInfo info)
    {
        using var form = new Form
        {
            Text = T("overwrite.title"),
            AutoScaleMode = AutoScaleMode.Dpi,
            FormBorderStyle = FormBorderStyle.Sizable,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = _theme.BgPanel,
            ForeColor = _theme.TextPrimary,
            Font = Font,
            Padding = new Padding(ScaleDpi(14))
        };
        if (_appIcon != null) form.Icon = _appIcon;
        ApplyResponsiveDialogBounds(form, 620, 380, 400, 260);

        using var boldFont = new Font(Font, FontStyle.Bold);

        var bodyScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = _theme.BgPanel };
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 4
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int r = 0; r < 4; r++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var lblHeader = new Label
        {
            Text = T("overwrite.header"),
            AutoSize = true,
            MaximumSize = new Size(530, 0),
            Font = boldFont,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 8)
        };

        string unknown = T("overwrite.unknown");
        string localDate = info.LocalModified > DateTime.MinValue ? info.LocalModified.ToString("yyyy-MM-dd HH:mm:ss") : unknown;
        string remoteSize = info.RemoteSize >= 0 ? FormatBytes(info.RemoteSize) : unknown;
        string remoteDate = FtpTransferEngine.FormatRemoteModifiedForLocalDisplay(info.RemoteModified, unknown);

        var detailBox = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            BackColor = _theme.BgPaneBanner,
            Padding = new Padding(10, 8, 10, 8),
            Margin = new Padding(0, 0, 0, 10)
        };
        if (_engine.ActiveServerContext != null)
        {
            var ovCtx = _engine.ActiveServerContext;
            detailBox.Controls.Add(new Label
            {
                Text = ServerProtectionHelper.FormatSessionBadgeText(ovCtx, T),
                AutoSize = true,
                MaximumSize = new Size(510, 0),
                Font = boldFont,
                ForeColor = ServerProtectionHelper.IsValidHexColor(ovCtx.AccentColorHex) ? ColorTranslator.FromHtml(ovCtx.AccentColorHex) : _theme.AccentPrimary,
                Margin = new Padding(0, 0, 0, 4)
            });
        }
        detailBox.Controls.Add(new Label
        {
            Text = T("overwrite.remote_path", info.RemotePath),
            AutoSize = true,
            MaximumSize = new Size(510, 0),
            Font = boldFont,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 4)
        });
        detailBox.Controls.Add(new Label
        {
            Text = T("overwrite.local_info", FormatBytes(info.LocalSize), localDate),
            AutoSize = true,
            MaximumSize = new Size(510, 0),
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 2)
        });
        detailBox.Controls.Add(new Label
        {
            Text = T("overwrite.remote_info", remoteSize, remoteDate),
            AutoSize = true,
            MaximumSize = new Size(510, 0),
            ForeColor = _theme.TextSecondary,
            Margin = new Padding(0, 0, 0, info.MetadataUnavailableWarning ? 4 : 0)
        });
        if (info.MetadataUnavailableWarning)
        {
            detailBox.Controls.Add(new Label
            {
                Text = T("overwrite.no_metadata_warn"),
                AutoSize = true,
                MaximumSize = new Size(510, 0),
                ForeColor = _theme.AccentWarning,
                Margin = new Padding(0, 2, 0, 0)
            });
        }

        var chkAlways = new CheckBox
        {
            Text = T("overwrite.always_check"),
            AutoSize = true,
            Checked = false,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 2, 0, 2)
        };

        var lblHint = new Label
        {
            Text = T("overwrite.always_hint"),
            AutoSize = true,
            MaximumSize = new Size(530, 0),
            ForeColor = _theme.TextSecondary,
            Margin = new Padding(18, 0, 0, 12)
        };

        UploadOverwriteDecision decision = UploadOverwriteDecision.CancelTransfer;

        var btnPanel = CreateDialogButtonPanel(new Padding(0, ScaleDpi(10), 0, ScaleDpi(2)), _theme.BgPanel);

        var btnCancel = CreateDialogButton(T("overwrite.btn_cancel"), padH: 12);
        btnCancel.Click += (_, _) =>
        {
            decision = UploadOverwriteDecision.CancelTransfer;
            form.DialogResult = DialogResult.Cancel;
            form.Close();
        };

        var btnSkipAll = CreateDialogButton(T("overwrite.btn_skip_all"), padH: 12);
        btnSkipAll.Click += (_, _) =>
        {
            decision = UploadOverwriteDecision.SkipAll;
            form.DialogResult = DialogResult.OK;
            form.Close();
        };

        var btnSkip = CreateDialogButton(T("overwrite.btn_skip"), padH: 12);
        btnSkip.Click += (_, _) =>
        {
            decision = UploadOverwriteDecision.SkipOnce;
            form.DialogResult = DialogResult.OK;
            form.Close();
        };

        var btnOverwrite = CreateDialogButton(T("overwrite.btn_overwrite"), bold: true, padH: 14);
        btnOverwrite.Click += (_, _) =>
        {
            decision = chkAlways.Checked
                ? UploadOverwriteDecision.OverwriteAlways
                : UploadOverwriteDecision.OverwriteOnce;
            form.DialogResult = DialogResult.OK;
            form.Close();
        };

        ThemeManager.StyleButton(btnOverwrite, _theme, _theme.AccentPrimary);
        ThemeManager.StyleButton(btnSkip, _theme);
        ThemeManager.StyleButton(btnSkipAll, _theme);
        ThemeManager.StyleButton(btnCancel, _theme, _theme.AccentDanger);

        btnPanel.Controls.Add(btnCancel);
        btnPanel.Controls.Add(btnSkipAll);
        btnPanel.Controls.Add(btnSkip);
        btnPanel.Controls.Add(btnOverwrite);

        root.Controls.Add(lblHeader, 0, 0);
        root.Controls.Add(detailBox, 0, 1);
        root.Controls.Add(chkAlways, 0, 2);
        root.Controls.Add(lblHint, 0, 3);
        bodyScroll.Controls.Add(root);

        form.Controls.Add(bodyScroll);
        form.Controls.Add(btnPanel);
        var ovWrapTargets = new List<Control> { lblHeader, chkAlways, lblHint };
        foreach (Control dc in detailBox.Controls) ovWrapTargets.Add(dc);
        AttachDialogWrapTracking(form, bodyScroll, ovWrapTargets.ToArray());
        form.CancelButton = btnCancel;
        form.ShowDialog(this);
        return decision;
    }

    private async Task ExecutePreparedUploadAsync(
        string[] localPaths,
        List<TransferJob> jobs,
        List<FailedTransferItem>? priorScanErrors = null,
        string? expectedSessionId = null,
        string? preparedRemoteRoot = null)
    {
        if (_isTransferring || !IsRemoteViewBoundToActiveSession() || jobs.Count == 0) return;
        if (!string.IsNullOrEmpty(expectedSessionId) && !string.Equals(expectedSessionId, _engine.ActiveSessionId, StringComparison.Ordinal))
        {
            MessageBox.Show(this, T("msg.session_changed_abort"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        string effectiveRemoteRoot = string.IsNullOrWhiteSpace(preparedRemoteRoot) ? _remoteLoadedPath : preparedRemoteRoot;
        var allJobSources = jobs.Select(j => j.LocalPath).ToList();
        if (!ValidateReadOnlyAndBackupAndWorkspaceForUpload(allJobSources, effectiveRemoteRoot, out var backupConfig, out var planGuard)) return;
        if (!TryPrepareRemoteArchiveConfig(out var remoteArchiveConfig, effectiveRemoteRoot)) return;
        var previewTargets = localPaths.Select(p => new LocalSelectionTarget(p, Directory.Exists(p))).ToArray();
        if (!ConfirmUploadWithProtection(previewTargets, effectiveRemoteRoot, backupConfig, previewJobCount: jobs.Count, previewTotalBytes: jobs.Sum(j => Math.Max(0, j.Size)))) return;

        SetTransferUiState(true, scanning: false);
        _transferCts = new CancellationTokenSource();
        _transferWatch.Restart();
        try
        {
            var res = await _engine.ExecutePreparedJobsAsync(
                jobs,
                (int)_numWorkers.Value,
                skipSameSize: false,
                CreateUploadOverwritePolicy(),
                EnqueueLog,
                UpdateProgressCounters,
                _transferCts.Token,
                backupConfig,
                UpdateBackupCounters,
                localBaseRootDir: _currentLocalPath,
                remoteBaseForManifest: effectiveRemoteRoot,
                priorScanErrors: priorScanErrors,
                remoteArchiveConfig: remoteArchiveConfig,
                planGuard: planGuard,
                enableAutoTurbo: _chkAutoTurbo.Checked);

            FinishTransfer(T("msg.label_upload"), res);
            await LoadRemoteDirectoryAsync(_currentRemotePath);
        }
        catch (Exception ex)
        {
            EnqueueLog($"[Upload Error] {ex.Message}");
            _lblStatus.Text = T("msg.upload_err", ex.Message);
        }
        finally
        {
            _transferWatch.Stop();
            _transferCts?.Dispose();
            _transferCts = null;
            SetTransferUiState(false, scanning: false);
        }
    }

    private async Task ExecutePreparedDownloadAsync(List<TransferJob> jobs, List<FailedTransferItem>? priorScanErrors = null, string? expectedSessionId = null)
    {
        if (_isTransferring || !IsRemoteViewBoundToActiveSession() || jobs.Count == 0) return;
        if (!string.IsNullOrEmpty(expectedSessionId) && !string.Equals(expectedSessionId, _engine.ActiveSessionId, StringComparison.Ordinal))
        {
            MessageBox.Show(this, T("msg.session_changed_abort"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        SetTransferUiState(true, scanning: false);
        _transferCts = new CancellationTokenSource();
        _transferWatch.Restart();
        try
        {
            var res = await _engine.ExecutePreparedJobsAsync(
                jobs,
                (int)_numWorkers.Value,
                _chkSkipSameSize.Checked,
                overwritePolicy: null,
                EnqueueLog,
                UpdateProgressCounters,
                _transferCts.Token,
                localBaseRootDir: _currentLocalPath,
                priorScanErrors: priorScanErrors,
                enableAutoTurbo: _chkAutoTurbo.Checked);

            FinishTransfer(T("msg.label_download"), res);
            LoadLocalDirectory(_currentLocalPath);
        }
        catch (Exception ex)
        {
            EnqueueLog($"[Transfer Error] {ex.Message}");
            _lblStatus.Text = T("msg.transfer_err", ex.Message);
        }
        finally
        {
            _transferWatch.Stop();
            _transferCts?.Dispose();
            _transferCts = null;
            SetTransferUiState(false, scanning: false);
        }
    }

    private bool ShowTransferPreviewDialog(TransferPreviewResult preview, bool canRunNow)
    {
        const int maxDetailDisplay = 2000;

        using var form = new Form
        {
            Text = preview.IsUpload ? T("preview.title_upload") : T("preview.title_download"),
            AutoScaleMode = AutoScaleMode.Dpi,
            FormBorderStyle = FormBorderStyle.Sizable,
            StartPosition = FormStartPosition.CenterParent,
            BackColor = _theme.BgPanel,
            ForeColor = _theme.TextPrimary,
            Font = Font,
            Padding = new Padding(ScaleDpi(12))
        };
        if (_appIcon != null) form.Icon = _appIcon;
        ApplyResponsiveDialogBounds(form, 900, 580, 520, 360);

        string filterLine = string.IsNullOrEmpty(preview.FilterSummary)
            ? ""
            : T("preview.filter_line", preview.FilterSummary);
        int toDownloadCount = Math.Max(0, preview.TotalFiles - preview.SkipCount);
        string uploadBackupLine = preview.IsUpload
            ? (_chkUploadBackup.Checked
                ? (!string.IsNullOrWhiteSpace(_txtUploadBackupDir.Text)
                    ? T("backup.preview_on", FtpTransferEngine.BuildBackupPreviewFolder(_txtUploadBackupDir.Text.Trim(), GetCurrentBackupSiteLabel()))
                    : T("backup.preview_unset"))
                : T("backup.preview_off"))
            : "";
        string connSuffix = !string.IsNullOrWhiteSpace(_engine.ActiveConnectionDisplay)
            ? $" ({_engine.ActiveConnectionDisplay})"
            : "";
        string scanWarnLine = preview.ScanErrorCount > 0
            ? T("preview.scan_errors", preview.ScanErrorCount)
            : "";
        string envBannerLine = _engine.ActiveServerContext != null ? $"[{ServerProtectionHelper.FormatSessionBadgeText(_engine.ActiveServerContext, T)}]\n" : "";
        string hiddenNotice = preview.HiddenFileCount > 0 ? T("preview.hidden_notice", preview.HiddenFileCount) : "";
        string summaryText = envBannerLine + (preview.IsUpload
            ? T("preview.summary_upload", preview.DestinationRoot + connSuffix, preview.TopEntries.Count, preview.TotalFiles, FormatBytes(preview.TotalBytes)) + uploadBackupLine + hiddenNotice + scanWarnLine
            : T("preview.summary_download", preview.DestinationRoot + connSuffix, filterLine, preview.TopEntries.Count, preview.TotalFiles, toDownloadCount, preview.SkipCount, FormatBytes(preview.TotalBytes)) + hiddenNotice + scanWarnLine);

        var summaryPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = _theme.BgPaneBanner,
            Padding = new Padding(10, 8, 10, 8),
            Margin = new Padding(0, 0, 0, 8)
        };
        var lblSummary = new Label
        {
            Text = summaryText,
            AutoSize = true,
            MaximumSize = new Size(840, 0),
            ForeColor = _theme.TextPrimary
        };
        summaryPanel.Controls.Add(lblSummary);
        form.Resize += (_, _) =>
        {
            int maxW = Math.Max(360, form.ClientSize.Width - 48);
            lblSummary.MaximumSize = new Size(maxW, 0);
        };

        var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(12, 5) };

        // タブ1: 最上位階層プレビュー
        var tabTop = new TabPage(T("preview.tab_top", preview.TopEntries.Count))
        {
            BackColor = _theme.BgPanel,
            ForeColor = _theme.TextPrimary
        };
        var lvTop = new BufferedListView
        {
            View = View.Details,
            FullRowSelect = true,
            Dock = DockStyle.Fill,
            BackColor = _theme.BgList,
            ForeColor = _theme.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
            SmallImageList = _fileIcons
        };
        lvTop.Columns.Add(T("preview.col_top_name"), 240);
        lvTop.Columns.Add(T("preview.col_type"), 80);
        lvTop.Columns.Add(T("preview.col_files"), 85, HorizontalAlignment.Right);
        lvTop.Columns.Add(T("preview.col_skip"), 85, HorizontalAlignment.Right);
        lvTop.Columns.Add(T("preview.col_size"), 100, HorizontalAlignment.Right);
        lvTop.Columns.Add(T("preview.col_dest"), 260);

        string folderTxt = T("type.folder");
        string fileTxt = T("type.file");
        var topItems = new List<ListViewItem>(preview.TopEntries.Count);
        foreach (var entry in preview.TopEntries)
        {
            string displayName = entry.MatchedFilterFolders.Count > 0
                ? $"{entry.TopName}  [{string.Join(" / ", entry.MatchedFilterFolders)}]"
                : entry.TopName;
            var lvi = new ListViewItem(displayName, entry.IsDirectory ? 1 : 2);
            lvi.SubItems.Add(entry.IsDirectory ? folderTxt : fileTxt);
            lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, $"{entry.FileCount:N0}") { Tag = entry.FileCount });
            lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, preview.IsUpload ? "-" : $"{entry.SkipCount:N0}") { Tag = entry.SkipCount });
            lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, FormatBytes(entry.TotalBytes)) { Tag = entry.TotalBytes });
            lvi.SubItems.Add(entry.DestPath);
            topItems.Add(lvi);
        }
        var topSorter = new GenericListViewSorter();
        lvTop.ColumnClick += (_, e) =>
        {
            if (topSorter.SortColumn == e.Column)
                topSorter.Order = topSorter.Order == SortOrder.Ascending ? SortOrder.Descending : SortOrder.Ascending;
            else
            {
                topSorter.SortColumn = e.Column;
                topSorter.Order = SortOrder.Ascending;
            }
            lvTop.ListViewItemSorter = topSorter;
            lvTop.Sort();
        };
        lvTop.BeginUpdate();
        if (topItems.Count > 0) lvTop.Items.AddRange(topItems.ToArray());
        lvTop.EndUpdate();
        tabTop.Controls.Add(lvTop);

        // タブ2: 個別ファイル詳細一覧
        var tabFiles = new TabPage(T("preview.tab_files", preview.TotalFiles))
        {
            BackColor = _theme.BgPanel,
            ForeColor = _theme.TextPrimary
        };
        var lvFiles = new BufferedListView
        {
            View = View.Details,
            FullRowSelect = true,
            Dock = DockStyle.Fill,
            BackColor = _theme.BgList,
            ForeColor = _theme.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle
        };
        lvFiles.Columns.Add(T("preview.col_action"), 95);
        lvFiles.Columns.Add(T("preview.col_src"), 310);
        lvFiles.Columns.Add(T("preview.col_dest"), 310);
        lvFiles.Columns.Add(T("col.size"), 95, HorizontalAlignment.Right);

        string actUp = T("preview.act_upload");
        string actDl = T("preview.act_download");
        string actSkip = T("preview.act_skip");
        bool skipSame = _chkSkipSameSize.Checked;
        // P2-04: プレビュー集計・詳細一覧・実転送で完全に同一のスキップ判定(ResourceKey + 所有権マップ)を使用
        string previewResourceKey = !string.IsNullOrWhiteSpace(preview.ResourceKey)
            ? preview.ResourceKey
            : _engine.ActiveResourceKey;
        DownloadOwnershipIndex? previewOwnership = null;
        if (!preview.IsUpload && skipSame)
        {
            try { previewOwnership = DownloadPathOwnershipMap.LoadSnapshotIndexStrict(); } catch { }
        }
        int displayCount = Math.Min(preview.Jobs.Count, maxDetailDisplay);
        var fileItems = new List<ListViewItem>(displayCount);
        for (int i = 0; i < displayCount; i++)
        {
            var j = preview.Jobs[i];
            string? canonicalPreviewRemote = !j.IsUpload && _engine.ActiveConnectionInfo != null
                ? FtpTransferEngine.ToCanonicalRemotePath(_engine.ActiveConnectionInfo, j.RemotePath)
                : null;
            string actionLabel = j.IsUpload
                ? actUp
                : (FtpTransferEngine.IsSameSizeLocalFile(j, skipSame, previewResourceKey, previewOwnership, canonicalPreviewRemote) ? actSkip : actDl);
            string src = j.IsUpload ? j.LocalPath : j.RemotePath;
            string dst = j.IsUpload ? j.RemotePath : j.LocalPath;

            var lvi = new ListViewItem(actionLabel);
            lvi.SubItems.Add(src);
            lvi.SubItems.Add(dst);
            lvi.SubItems.Add(new ListViewItem.ListViewSubItem(lvi, FormatBytes(j.Size)) { Tag = j.Size });
            fileItems.Add(lvi);
        }
        var filesSorter = new GenericListViewSorter();
        lvFiles.ColumnClick += (_, e) =>
        {
            if (filesSorter.SortColumn == e.Column)
                filesSorter.Order = filesSorter.Order == SortOrder.Ascending ? SortOrder.Descending : SortOrder.Ascending;
            else
            {
                filesSorter.SortColumn = e.Column;
                filesSorter.Order = SortOrder.Ascending;
            }
            lvFiles.ListViewItemSorter = filesSorter;
            lvFiles.Sort();
        };
        lvFiles.BeginUpdate();
        if (fileItems.Count > 0) lvFiles.Items.AddRange(fileItems.ToArray());
        lvFiles.EndUpdate();
        tabFiles.Controls.Add(lvFiles);

        if (preview.Jobs.Count > maxDetailDisplay)
        {
            var notePanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = _theme.BgSubPanel,
                Padding = new Padding(6, 4, 6, 4)
            };
            notePanel.Controls.Add(new Label
            {
                Text = T("preview.truncated_note", maxDetailDisplay, preview.Jobs.Count),
                AutoSize = true,
                ForeColor = _theme.TextSecondary
            });
            tabFiles.Controls.Add(notePanel);
        }

        tabs.TabPages.Add(tabTop);
        tabs.TabPages.Add(tabFiles);

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            BackColor = _theme.BgPanel,
            Padding = new Padding(0, 10, 0, 0)
        };
        var btnClose = CreateButton(T("preview.btn_close"), padH: 14);
        btnClose.DialogResult = DialogResult.Cancel;
        ThemeManager.StyleButton(btnClose, _theme);

        var btnRun = CreateButton(
            preview.IsUpload ? T("preview.btn_run_upload") : T("preview.btn_run_download"),
            bold: true,
            padH: 14);
        btnRun.Enabled = canRunNow;
        btnRun.DialogResult = DialogResult.OK;
        ThemeManager.StyleButton(btnRun, _theme, preview.IsUpload ? _theme.AccentSuccess : _theme.AccentPrimary);

        footer.Controls.Add(btnClose);
        footer.Controls.Add(btnRun);

        form.Controls.Add(tabs);
        form.Controls.Add(footer);
        form.Controls.Add(summaryPanel);
        form.CancelButton = btnClose;

        return form.ShowDialog(this) == DialogResult.OK;
    }

    private async Task StartDownloadAsync()
    {
        if (_isTransferring || _isConnecting || _isRecoveryOperationRunning || _isRemoteMutationRunning || _isLocalZipExtracting)
        {
            MessageBox.Show(this, T("msg.transfer_busy"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!IsRemoteViewBoundToActiveSession())
        {
            MessageBox.Show(this, T("msg.remote_dir_unavailable"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var targets = GetCheckedRemoteTargets();
        if (targets.Count == 0)
        {
            MessageBox.Show(this, T("msg.download_select_first"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string activeFilter = _chkEnableFilter.Checked ? _txtFilterFolder.Text.Trim() : "";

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
                _transferCts.Token,
                enableAutoTurbo: _chkAutoTurbo.Checked);

            FinishTransfer(T("msg.label_download"), res);
            LoadLocalDirectory(_currentLocalPath);
        }
        catch (Exception ex)
        {
            EnqueueLog($"[Transfer Error] {ex.Message}");
            _lblStatus.Text = T("msg.transfer_err", ex.Message);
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
            MessageBox.Show(this, T("msg.transfer_busy"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!_engine.IsConfigured)
        {
            MessageBox.Show(this, T("msg.connect_first"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var targets = GetCheckedLocalTargets();
        if (targets.Length == 0)
        {
            MessageBox.Show(this, T("msg.upload_select_first"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        await ExecuteUploadAsync(targets);
    }

    private async Task ExecuteUploadAsync(LocalSelectionTarget[] localTargets, string? expectedSessionId = null, string? expectedRemotePath = null)
    {
        if (_isTransferring || _isConnecting || _isRecoveryOperationRunning || _isRemoteMutationRunning || _isLocalZipExtracting)
        {
            MessageBox.Show(this, T("msg.transfer_busy"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!IsRemoteViewBoundToActiveSession())
        {
            MessageBox.Show(this, T("msg.remote_dir_unavailable"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        string activeSession = _engine.ActiveSessionId;
        string targetRemotePath = _remoteLoadedPath;
        if ((!string.IsNullOrEmpty(expectedSessionId) && !string.Equals(expectedSessionId, activeSession, StringComparison.Ordinal)) ||
            (!string.IsNullOrEmpty(expectedRemotePath) && !string.Equals(expectedRemotePath, targetRemotePath, StringComparison.Ordinal)))
        {
            MessageBox.Show(this, T("msg.session_changed_abort"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (!ValidateReadOnlyAndBackupAndWorkspaceForUpload(localTargets.Select(t => t.LocalPath), targetRemotePath, out var backupConfig, out var planGuard)) return;
        if (!TryPrepareRemoteArchiveConfig(out var remoteArchiveConfig, targetRemotePath)) return;
        if (!ConfirmUploadWithProtection(localTargets, targetRemotePath, backupConfig, previewJobCount: null, previewTotalBytes: null)) return;
        if (!IsRemoteViewBoundToActiveSession() ||
            !string.Equals(activeSession, _engine.ActiveSessionId, StringComparison.Ordinal) ||
            !string.Equals(targetRemotePath, _remoteLoadedPath, StringComparison.Ordinal))
        {
            MessageBox.Show(this, T("msg.session_changed_abort"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        SetTransferUiState(true, scanning: true);
        _transferCts = new CancellationTokenSource();
        _transferWatch.Restart();
        try
        {
            var overwritePol = CreateUploadOverwritePolicy();
            int configuredWorkers = (int)_numWorkers.Value;
            var res = await _engine.UploadPathsAsync(
                localTargets,
                targetRemotePath,
                configuredWorkers,
                overwritePol,
                EnqueueLog,
                UpdateProgressCounters,
                _transferCts.Token,
                backupConfig,
                UpdateBackupCounters,
                UpdateScanCounters,
                confirmUnknownTargetsAsync: ConfirmResolvedUnknownTargetsAsync,
                remoteArchiveConfig: remoteArchiveConfig,
                planGuard: planGuard,
                enableAutoTurbo: _chkAutoTurbo.Checked);

            // v2.7.41 (P1-02 / P2-01 / P2-02): ホワイトリスト判定＋ジャーナル整合チェックを通過した一時障害のみ 1 回自動リトライ。
            // 待機中・再試行中のキャンセル／例外でも初回転送結果と未解決項目を確実に保持して GUI へ反映する。
            var (autoRetryable, preservedNonRetryable) = FtpTransferEngine.PartitionSafeOneTimeAutoRetryUploadFailures(res, _engine.ActiveResourceKey);
            if (autoRetryable.Count > 0 && !_transferCts.IsCancellationRequested)
            {
                int retryWorkers = Math.Min(2, Math.Max(1, configuredWorkers));
                EnqueueLog(T("log.auto_retry_start", autoRetryable.Count, retryWorkers));
                try
                {
                    await Task.Delay(1500, _transferCts.Token);
                    // v2.7.41 (P1-01): 1.5秒待機完了直後・再実行直前に送信元同一性(サイズ/日時/SHA-256)とジャーナルを再検証
                    var (verifiedRetryable, rejectedBeforeRetry) = FtpTransferEngine.ReverifyAutoRetryCandidatesBeforeExecution(autoRetryable, _engine.ActiveResourceKey);
                    if (rejectedBeforeRetry.Count > 0)
                    {
                        preservedNonRetryable.AddRange(rejectedBeforeRetry);
                        EnqueueLog($"[自動リトライ直前安全除外] 送信元変更または復旧保留を検知した {rejectedBeforeRetry.Count:N0} 件を手動確認へ移行しました。");
                    }
                    if (verifiedRetryable.Count > 0)
                    {
                        var retryRes = await _engine.RetryFailedItemsAsync(
                            verifiedRetryable,
                            retryWorkers,
                            skipSameSize: false,
                            overwritePol,
                            EnqueueLog,
                            UpdateProgressCounters,
                            _transferCts.Token,
                            backupConfig,
                            UpdateBackupCounters,
                            UpdateScanCounters,
                            localBaseRootDir: _currentLocalPath,
                            remoteBaseForManifest: targetRemotePath,
                            confirmUnknownTargetsAsync: ConfirmResolvedUnknownTargetsAsync,
                            remoteArchiveConfig: remoteArchiveConfig,
                            planGuard: planGuard,
                            enableAutoTurbo: false,
                            retryOrigin: TransferRetryOrigin.UnattendedAutoRetry);
                        res = FtpTransferEngine.MergeOneTimeAutoRetryResult(res, retryRes, preservedNonRetryable);
                        _engine.AdoptMergedPerformanceReport(res.PerformanceReport);
                        EnqueueLog(T("log.auto_retry_done", retryRes.Completed, res.Failed));
                    }
                    else
                    {
                        res = FtpTransferEngine.BuildResultAfterAbortedAutoRetry(res, Array.Empty<FailedTransferItem>(), preservedNonRetryable, wasCanceled: false);
                        _engine.AdoptMergedPerformanceReport(res.PerformanceReport);
                    }
                }
                catch (OperationCanceledException)
                {
                    EnqueueLog(T("log.auto_retry_canceled"));
                    res = FtpTransferEngine.BuildResultAfterAbortedAutoRetry(res, autoRetryable, preservedNonRetryable, wasCanceled: true);
                    _engine.AdoptMergedPerformanceReport(res.PerformanceReport);
                }
                catch (Exception retryEx)
                {
                    EnqueueLog(T("log.auto_retry_err", retryEx.Message));
                    res = FtpTransferEngine.BuildResultAfterAbortedAutoRetry(res, autoRetryable, preservedNonRetryable, wasCanceled: false, abortErrorReason: retryEx.Message);
                    _engine.AdoptMergedPerformanceReport(res.PerformanceReport);
                }
            }

            FinishTransfer(T("msg.label_upload"), res);
            await LoadRemoteDirectoryAsync(targetRemotePath);
        }
        catch (Exception ex)
        {
            EnqueueLog($"[Upload Error] {ex.Message}");
            _lblStatus.Text = T("msg.upload_err", ex.Message);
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

        // P1-01: 別サーバー・別アカウント（大文字小文字区別）・別接続方式への誤再送を構造的に禁止（空SiteKeyも拒否）
        string currentSiteKey = _engine.ActiveSiteKey;
        var mismatched = _failedItems
            .Where(f => string.IsNullOrWhiteSpace(f.SiteKey) ||
                        !string.Equals(f.SiteKey, currentSiteKey, StringComparison.Ordinal))
            .ToList();
        if (mismatched.Count > 0)
        {
            string origSite = string.IsNullOrWhiteSpace(mismatched[0].Host)
                ? (string.IsNullOrWhiteSpace(mismatched[0].SiteKey) ? "(unknown)" : mismatched[0].SiteKey)
                : $"{mismatched[0].User}@{mismatched[0].Host}:{mismatched[0].Port}";
            MessageBox.Show(
                this,
                T("msg.retry_site_mismatch", origSite, _engine.ActiveConnectionDisplay),
                "FTPDX",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        var preservedNonRetryable = _failedItems
            .Where(f => f.Job.Kind is TransferJobKind.UnsupportedRemoteEntry or TransferJobKind.UploadConflict)
            .ToList();
        var retrySnapshot = _failedItems
            .Where(f => f.Job.Kind is not (TransferJobKind.UnsupportedRemoteEntry or TransferJobKind.UploadConflict))
            .ToList();
        if (retrySnapshot.Count == 0) return;
        bool hasUpload = retrySnapshot.Any(f => f.Job.IsUpload);
        bool hasDirScan = retrySnapshot.Any(f => f.Job.Kind is TransferJobKind.DirectoryScan or TransferJobKind.MissingLocalPath);
        UploadBackupConfig? backupConfig = null;
        RemoteOldFileArchiveConfig? remoteArchiveConfig = null;
        UploadTransferPlanGuard? retryPlanGuard = null;
        if (hasUpload)
        {
            // v2.7.41 (P2-01): 自動リトライで送信元変更により停止した項目等を手動再試行する場合、
            // 古い ExpectedSourceIdentity を自動解除せず、利用者の明示確認・承認後にのみ最新内容へ更新する。
            var changedSourceNotices = FtpTransferEngine.DetectChangedUploadSourcesForManualRetry(retrySnapshot);
            if (changedSourceNotices.Count > 0)
            {
                string detailLines = string.Join(
                    Environment.NewLine,
                    changedSourceNotices.Take(8).Select(n => $"  - {Path.GetFileName(n.Item.Job.LocalPath)} ({n.Reason})"));
                if (changedSourceNotices.Count > 8)
                {
                    detailLines += Environment.NewLine + T("msg.upload_confirm_more", changedSourceNotices.Count - 8);
                }
                var approveChanged = MessageBox.Show(
                    this,
                    T("msg.manual_retry_source_changed_body", changedSourceNotices.Count, detailLines),
                    T("msg.manual_retry_source_changed_title"),
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (approveChanged != DialogResult.Yes) return;
                var approvalRes = FtpTransferEngine.ApproveChangedSourcesForManualRetryDetailed(retrySnapshot, changedSourceNotices);
                retrySnapshot = approvalRes.ApprovedItems;
                if (approvalRes.HeldItems.Count > 0)
                {
                    preservedNonRetryable.AddRange(approvalRes.HeldItems);
                    EnqueueLog($"[手動再試行・再確認保留] 承認時の読取失敗または確認中の再変更を検知した {approvalRes.HeldItems.Count:N0} 件を保護保留しました。");
                    if (retrySnapshot.Count == 0)
                    {
                        UpdateFailedList(preservedNonRetryable);
                        return;
                    }
                }
            }

            var retryUploadJobs = retrySnapshot.Where(f => f.Job.IsUpload).Select(f => f.Job).ToList();
            var retryUploadPaths = retryUploadJobs.Select(j => j.LocalPath).ToList();
            var actualRetryRemoteDirs = ServerProtectionHelper.ExtractDistinctRemoteDestinationDirectories(retryUploadJobs);
            if (!ValidateReadOnlyAndBackupAndWorkspaceForUploadMultiRemote(retryUploadPaths, actualRetryRemoteDirs, out backupConfig, out retryPlanGuard)) return;
            if (_engine.ActiveServerContext?.ProtectionLevel == ServerProtectionLevel.StrictConfirm)
            {
                var retryTargets = retryUploadPaths.Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(p => new LocalSelectionTarget(p, Directory.Exists(p))).ToArray();
                string actualDestSummary = ServerProtectionHelper.FormatRetryDestinationsSummary(actualRetryRemoteDirs);
                if (!ConfirmUploadWithProtection(retryTargets, actualDestSummary, backupConfig, previewJobCount: retryUploadJobs.Count, previewTotalBytes: null))
                    return;
            }
        }
        if (hasUpload && !TryPrepareRemoteArchiveConfig(out remoteArchiveConfig))
        {
            return;
        }
        if (hasUpload && remoteArchiveConfig is { Mode: RemoteOldFileArchiveMode.MoveToTrashDir })
        {
            string normTrash = FtpTransferEngine.ValidateAndNormalizeRemoteArchiveTrashDir(remoteArchiveConfig.TrashDirectory);
            var cyclicRetry = retrySnapshot.FirstOrDefault(f =>
                f.Job.IsUpload &&
                !string.IsNullOrWhiteSpace(f.Job.RemotePath) &&
                (FtpTransferEngine.IsRemotePathUnderDirectory(f.Job.RemotePath, normTrash) ||
                 FtpTransferEngine.IsRemotePathUnderDirectory(normTrash, f.Job.RemotePath)));
            if (cyclicRetry != null)
            {
                MessageBox.Show(this, T("remote_archive.cyclic_blocked", cyclicRetry.Job.RemotePath, normTrash), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }

        SetTransferUiState(true, scanning: hasDirScan);
        _transferCts = new CancellationTokenSource();
        _transferWatch.Restart();
        try
        {
            var res = await _engine.RetryFailedItemsAsync(
                retrySnapshot,
                (int)_numWorkers.Value,
                _chkSkipSameSize.Checked,
                hasUpload ? CreateUploadOverwritePolicy() : null,
                EnqueueLog,
                UpdateProgressCounters,
                _transferCts.Token,
                backupConfig,
                UpdateBackupCounters,
                UpdateScanCounters,
                localBaseRootDir: _currentLocalPath,
                remoteBaseForManifest: _currentRemotePath,
                confirmUnknownTargetsAsync: ConfirmResolvedUnknownTargetsAsync,
                remoteArchiveConfig: remoteArchiveConfig,
                planGuard: retryPlanGuard,
                enableAutoTurbo: _chkAutoTurbo.Checked,
                retryOrigin: TransferRetryOrigin.ManualUserRetry);

            if (preservedNonRetryable.Count > 0)
            {
                var mergedFailures = FtpTransferEngine.MergePreservedNonRetryableAfterRetry(preservedNonRetryable, res.Failures);
                res = res with { Failures = mergedFailures };
            }
            FinishTransfer(T("msg.label_retry"), res);
            LoadLocalDirectory(_currentLocalPath);
            await LoadRemoteDirectoryAsync(_currentRemotePath);
        }
        catch (Exception ex)
        {
            EnqueueLog($"[Retry Error] {ex.Message}");
            _lblStatus.Text = T("msg.retry_err", ex.Message);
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
        // モーダル通知や終了後のディレクトリ再読込中に 100ms タイマーが最終ステータスを上書きしないよう即時停止
        _isScanning = false;
        _isBackingUp = false;
        _isProgressDisplayActive = false;
        _transferWatch.Stop();
        string elapsed = FormatElapsed(_transferWatch.Elapsed);

        if (res.BackupSummary is { AbortedUpload: true, WasCanceled: false } abortedBackup)
        {
            if (res.Failures is { Count: > 0 })
            {
                UpdateFailedList(res.Failures);
            }
            _progressBar.Style = ProgressBarStyle.Continuous;
            _progressBar.Value = 0;
            _progressBar.Maximum = 1;
            string abortMsg = T("backup.aborted_status");
            EnqueueLog($"=== {abortMsg} ===");
            _lblStatus.Text = abortMsg;
            MessageBox.Show(
                this,
                T("backup.aborted_body", abortedBackup.AbortReason ?? "Unknown error"),
                T("backup.aborted_title"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return;
        }

        // P2-11: 探索中・バックアップ中・実転送中のいずれでキャンセルしても、未完了ジョブ(CanceledItems)があれば確実に再試行リストへ反映する
        var combinedRetryable = FtpTransferEngine.CombineUnresolvedItemsUnique(res.Failures, res.CanceledItems);
        if (!(res.WasCanceled && res.BackupSummary is { AbortedUpload: true } && combinedRetryable.Count == 0))
        {
            UpdateFailedList(combinedRetryable);
        }

        if (res.WasCanceled)
        {
            string msg = res.CanceledCount > 0
                ? T("msg.transfer_canceled_remaining", label, res.Completed, res.Skipped, res.Failed, res.CanceledCount, elapsed)
                : T("msg.transfer_canceled", label, res.Completed, res.Skipped, res.Failed, elapsed);
            EnqueueLog($"=== {msg} ===");
            _lblStatus.Text = msg;
            return;
        }

        if (res.AuthFailed)
        {
            string msg = T("msg.transfer_auth_stopped", label, res.Failed);
            EnqueueLog($"=== {msg} ===");
            _lblStatus.Text = msg;
            return;
        }

        if (res.SecurityRejected)
        {
            string msg = T("msg.transfer_security_stopped", label, res.Failed, LogSanitizer.Sanitize(res.FatalAbortReason ?? ""));
            EnqueueLog($"=== {msg} ===");
            _lblStatus.Text = msg;
            return;
        }

        if (res.BlockedByJournal)
        {
            int unsentHeld = res.HeldCount;
            int uncertainTotal = res.PublishedPendingVerifyCount + res.PostTransmissionUncertainCount;
            int totalWithHeld = res.Completed + res.Skipped + res.Failed + unsentHeld + uncertainTotal;
            _progressBar.Style = ProgressBarStyle.Continuous;
            _progressBar.Maximum = Math.Max(1, totalWithHeld);
            _progressBar.Value = Math.Clamp(res.Completed + res.Skipped, _progressBar.Minimum, _progressBar.Maximum);
            string reasonSafe = LogSanitizer.Sanitize(!string.IsNullOrWhiteSpace(res.FatalAbortReason)
                ? res.FatalAbortReason
                : res.JournalFailureKind.ToString());
            string heldMsg = T("msg.transfer_journal_held", label, unsentHeld, res.Completed, res.Failed, elapsed, reasonSafe);
            if (uncertainTotal > 0)
            {
                heldMsg += T("msg.transfer_journal_uncertain_suffix", res.PublishedPendingVerifyCount, res.PostTransmissionUncertainCount);
            }
            EnqueueLog($"=== {heldMsg} ===");
            _lblStatus.Text = heldMsg;
            _sslHint.Text = T("status.hint");
            FlushAllPendingLogsNow();
            _lblStatus.Refresh();
            _progressBar.Refresh();
            if (_engine.IsConfigured) _ = RefreshPendingRecoveryBadgeAsync();
            return;
        }

        if (res.DownloadOwnershipStartFailed)
        {
            int notStartedDl = Math.Max(0, res.Failed + res.CanceledCount);
            _progressBar.Style = ProgressBarStyle.Continuous;
            _progressBar.Maximum = Math.Max(1, notStartedDl);
            _progressBar.Value = 0;
            string dlErrSafe = LogSanitizer.Sanitize(res.DownloadOwnershipFinalizationError ?? res.FatalAbortReason ?? "Unknown error");
            string dlStartMsg = T("msg.transfer_download_ownership_start_blocked", label, notStartedDl, elapsed, dlErrSafe);
            EnqueueLog($"=== {dlStartMsg} ===");
            _lblStatus.Text = dlStartMsg;
            _sslHint.Text = T("status.hint");
            FlushAllPendingLogsNow();
            _lblStatus.Refresh();
            _progressBar.Refresh();
            if (_engine.IsConfigured) _ = RefreshPendingRecoveryBadgeAsync();
            return;
        }

        if (res.DownloadOwnershipFinalizationFailed)
        {
            int totalDl = Math.Max(1, res.Completed + res.Skipped + res.Failed + res.CanceledCount);
            _progressBar.Style = ProgressBarStyle.Continuous;
            _progressBar.Maximum = totalDl;
            _progressBar.Value = Math.Clamp(res.Completed + res.Skipped, _progressBar.Minimum, Math.Max(0, totalDl - 1));
            string dlErrSafe = LogSanitizer.Sanitize(res.DownloadOwnershipFinalizationError ?? res.FatalAbortReason ?? "Unknown error");
            string dlWarnMsg = T("msg.transfer_download_ownership_warning", label, res.Completed, res.Failed, elapsed, dlErrSafe);
            EnqueueLog($"=== {dlWarnMsg} ===");
            _lblStatus.Text = dlWarnMsg;
            _sslHint.Text = T("status.hint");
            FlushAllPendingLogsNow();
            _lblStatus.Refresh();
            _progressBar.Refresh();
            if (_engine.IsConfigured) _ = RefreshPendingRecoveryBadgeAsync();
            return;
        }

        int total = res.Completed + res.Skipped + res.Failed;
        if (total == 0)
        {
            _progressBar.Value = 0;
            _progressBar.Maximum = 1;
            string msg = T("msg.transfer_zero", label, elapsed);
            EnqueueLog($"=== {msg} ===");
            _lblStatus.Text = msg;
            return;
        }

        // P3-20: 完了時のプログレスバー最終値を強制確定（100ms間引きによる途中止まりを防止）
        _progressBar.Style = ProgressBarStyle.Continuous;
        _progressBar.Maximum = Math.Max(1, total);
        _progressBar.Value = Math.Clamp(total, _progressBar.Minimum, _progressBar.Maximum);

        string siteTag = ServerProtectionHelper.FormatCompactSessionTag(_engine.ActiveServerContext, T);
        string sitePrefix = string.IsNullOrEmpty(siteTag) ? "" : siteTag + " ";
        string doneMsg = sitePrefix + T("msg.transfer_done", label, res.Completed, res.Skipped, res.Failed, elapsed);
        if (res.UnexpectedWorkerExceptionCount > 0 || !string.IsNullOrWhiteSpace(res.FatalAbortReason))
        {
            doneMsg += T("msg.transfer_worker_abort_suffix", LogSanitizer.Sanitize(res.FatalAbortReason ?? $"{res.UnexpectedWorkerExceptionCount} worker error(s)"));
        }
        doneMsg += ServerProtectionHelper.FormatBackupFinalStatusSuffix(res.BackupSummary, T);
        if (res.DirectOverwriteUnverifiedSizeCount > 0)
        {
            doneMsg += T("msg.direct_overwrite_unverified_suffix", res.DirectOverwriteUnverifiedSizeCount);
        }
        EnqueueLog($"=== {doneMsg} ===");
        _lblStatus.Text = doneMsg;
        _sslHint.Text = T("status.hint");
        // v1.9.0: 完了ステータスと最終ログを 100ms タイマーや一覧再読込を待たず即時 UI 反映する
        FlushAllPendingLogsNow();
        _lblStatus.Refresh();
        _progressBar.Refresh();
        if (_engine.IsConfigured) _ = RefreshPendingRecoveryBadgeAsync();
    }

    private void ExportLastPerformanceReport()
    {
        var report = _engine.LastTransferPerformanceReport;
        if (report == null)
        {
            MessageBox.Show(this, T("perf.export_none"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using var sfd = new SaveFileDialog
        {
            Title = T("menu.cmd.export_perf_report"),
            Filter = "JSON (*.json)|*.json|CSV (*.csv)|*.csv",
            FileName = $"ftpdx_perf_{DateTime.Now:yyyyMMdd_HHmmss}.json"
        };
        if (sfd.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(sfd.FileName)) return;
        try
        {
            bool isCsv = sfd.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase);
            File.WriteAllText(sfd.FileName, isCsv ? report.ToCsv() : report.ToJson(), new UTF8Encoding(false));
            _lblStatus.Text = T("perf.export_done", sfd.FileName);
            EnqueueLog($"[Performance Report Exported] {sfd.FileName}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // --- P1-04 / P2-06 / P2-07 / P2-12: 候補ファイル単位の復旧保留確認・解決ダイアログ ---
    private async Task RunOnDemandAutoRecoveryFromUiAsync()
    {
        if (!_engine.IsConnected || !_engine.IsConfigured)
        {
            EnqueueLog("[Auto-Recovery 2.0] サーバーに接続してから実行してください。");
            return;
        }
        // P2-08: 通常転送・接続中・リモート変更中・復旧実行中の二重起動を厳格防止
        if (_isTransferring || _isConnecting || _isRecoveryOperationRunning || _isRemoteMutationRunning || _isLocalZipExtracting)
        {
            EnqueueLog("[Auto-Recovery 2.0] 他の転送または復旧処理が実行中のためスキップしました。");
            return;
        }

        string boundSessionId = _engine.ActiveSessionId;
        var cts = new CancellationTokenSource();
        _onDemandRecoveryCts = cts;
        _isRecoveryOperationRunning = true;
        SyncActionMenuStates();
        try
        {
            // P2-07: Strict モード時はサーバー変更（削除・リネーム）直前に追加承認ダイアログを表示
            Func<StrictRecoveryMutationRequest, CancellationToken, Task<bool>>? strictConfirm =
                _engine.AutoRecoveryMode == AutoRecoveryMode.Strict
                    ? (req, tok) =>
                    {
                        if (tok.IsCancellationRequested || IsDisposed || !string.Equals(_engine.ActiveSessionId, boundSessionId, StringComparison.Ordinal))
                            return Task.FromResult(false);
                        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        BeginInvoke(new Action(() =>
                        {
                            if (IsDisposed || tok.IsCancellationRequested || !string.Equals(_engine.ActiveSessionId, boundSessionId, StringComparison.Ordinal))
                            {
                                tcs.TrySetResult(false);
                                return;
                            }
                            var dr = MessageBox.Show(
                                this,
                                T("recovery.strict_confirm_body", req.OperationKind, req.TargetPath, req.Summary),
                                T("recovery.strict_confirm_title"),
                                MessageBoxButtons.YesNo,
                                MessageBoxIcon.Warning,
                                MessageBoxDefaultButton.Button2);
                            tcs.TrySetResult(dr == DialogResult.Yes);
                        }));
                        return tcs.Task;
                    }
                    : null;

            var summary = await _engine.RunOnDemandAutoRecoveryAsync(
                reevaluateManualReview: _settings.EnableAutoReevaluateManualReview,
                log: EnqueueLog,
                ct: cts.Token,
                confirmStrictServerMutationAsync: strictConfirm);

            if (!IsDisposed && string.Equals(_engine.ActiveSessionId, boundSessionId, StringComparison.Ordinal))
            {
                _lblStatus.Text = T("status.auto_recovery_done", summary.AutoResolvedCount, summary.StillPendingCount, summary.ManualReviewCount);
                await LoadRemoteDirectoryAsync(_currentRemotePath);
            }
        }
        catch (OperationCanceledException)
        {
            EnqueueLog("[Auto-Recovery 2.0] オンデマンド自動復旧がキャンセルされました。");
        }
        catch (Exception ex)
        {
            EnqueueLog($"[Auto-Recovery 2.0 エラー] {ex.Message}");
        }
        finally
        {
            _isRecoveryOperationRunning = false;
            if (ReferenceEquals(_onDemandRecoveryCts, cts)) _onDemandRecoveryCts = null;
            try { cts.Dispose(); } catch { }
            if (!IsDisposed) SyncActionMenuStates();
        }
    }

    /// <summary>
    /// v2.7.41 (GUI P2-01): Windows 版手動復元ボタンから転送エンジンへ正しい引数順序
    /// (entryId, candidateRemotePath, candidateKind) を名前付き引数で引き渡す本番呼び出し経路。
    /// </summary>
    internal static Task InvokeManualRecoveryRestoreAsync(
        FtpTransferEngine engine,
        string entryId,
        FtpTransferEngine.RecoveryCandidateItem candidate,
        Action<string> log,
        CancellationToken ct,
        string? expectedUpdatedAtUtc = null,
        IReadOnlyList<FtpTransferEngine.ExpectedCandidateMetadata>? expectedMetadata = null)
        => engine.ResolveRecoveryRestoreCandidateAsync(
            entryId: entryId,
            candidateRemotePath: candidate.RemotePath,
            candidateKind: candidate.Kind,
            log: log,
            ct: ct,
            expectedUpdatedAtUtc: expectedUpdatedAtUtc,
            expectedMetadata: expectedMetadata);

    private async Task ShowPendingRecoveryDialogAsync()
    {
        if (!_engine.IsConfigured || _isTransferring || _isRecoveryOperationRunning) return;

        List<UploadJournalEntry> entries;
        try
        {
            entries = await _engine.GetPendingRecoveryEntriesAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, T("recovery.load_err", ex.Message), T("recovery.title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        if (!_engine.CanOpenRecoveryOrPreservationDialog(entries, out var initialRetainedHistory))
        {
            MessageBox.Show(this, T("recovery.none"), T("recovery.title"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using var form = new Form
        {
            Text = $"{T("recovery.title")} - {_engine.ActiveConnectionDisplay}",
            AutoScaleMode = AutoScaleMode.Dpi,
            FormBorderStyle = FormBorderStyle.Sizable,
            StartPosition = FormStartPosition.CenterParent,
            BackColor = _theme.BgPanel,
            ForeColor = _theme.TextPrimary,
            Font = Font,
            Padding = new Padding(ScaleDpi(12))
        };
        if (_appIcon != null) form.Icon = _appIcon;
        ApplyResponsiveDialogBounds(form, 920, 620, 540, 380);

        // v2.7.41 (P2-02): 長文説明や読み取り専用バナーが極小画面・高DPI時に一覧領域を圧迫しないよう
        // 上限高さ付きのスクロール領域 (descHost) へ収める。
        var descHost = new Panel
        {
            Dock = DockStyle.Top,
            AutoScroll = true,
            Height = ScaleDpi(54),
            BackColor = _theme.BgPanel,
            Padding = new Padding(0, 0, 0, ScaleDpi(4))
        };
        var lblDesc = new Label
        {
            Text = _engine.IsReadOnlySession ? (T("recovery.readonly_banner") + Environment.NewLine + T("recovery.simple_desc")) : T("recovery.simple_desc"),
            Location = new Point(0, 0),
            AutoSize = true,
            MaximumSize = new Size(Math.Max(ScaleDpi(240), form.ClientSize.Width - form.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - ScaleDpi(12)), 0),
            ForeColor = _theme.TextSecondary
        };
        descHost.Controls.Add(lblDesc);

        var lv = new BufferedListView
        {
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            Dock = DockStyle.Fill,
            BackColor = _theme.BgList,
            ForeColor = _theme.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle
        };
        lv.Columns.Add(T("recovery.col_path"), 230);
        lv.Columns.Add(T("recovery.col_state"), 135);
        lv.Columns.Add(T("recovery.col_reason"), 175);
        lv.Columns.Add(T("recovery.col_updated"), 125);
        lv.Columns.Add(T("recovery.col_note"), 220);

        var lvCandidates = new BufferedListView
        {
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            Dock = DockStyle.Bottom,
            Height = 145,
            BackColor = _theme.BgSubPanel,
            ForeColor = _theme.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle
        };
        lvCandidates.Columns.Add(T("recovery.cand_col_kind"), 90);
        lvCandidates.Columns.Add(T("recovery.cand_col_path"), 360);
        lvCandidates.Columns.Add(T("recovery.cand_col_status"), 90);
        lvCandidates.Columns.Add(T("recovery.cand_col_size"), 110);
        lvCandidates.Columns.Add(T("recovery.cand_col_mod"), 190);

        var lblCandTitle = new Label
        {
            Text = T("recovery.cand_header"),
            Dock = DockStyle.Bottom,
            AutoSize = true,
            ForeColor = _theme.TextSecondary,
            Padding = new Padding(0, 8, 0, 4)
        };

        var txtDetail = new TextBox
        {
            Dock = DockStyle.Bottom,
            Multiline = true,
            ReadOnly = true,
            Height = 82,
            ScrollBars = ScrollBars.Vertical,
            BackColor = _theme.BgSubPanel,
            ForeColor = _theme.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Consolas", 9f)
        };

        var btnBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Padding = new Padding(0, 8, 0, 0)
        };

        var btnAutoRecoverAll = CreateButton(T("recovery.btn_auto_recover_all"), bold: true, padH: 12);
        var btnInspectAll = CreateButton(T("recovery.btn_inspect_all"), padH: 10);
        var btnAdvancedMenu = CreateButton(T("recovery.btn_advanced_menu"), padH: 10);
        var btnCopyAiDiag = CreateButton(T("recovery.btn_copy_ai_diag"), padH: 10);
        var btnClose = CreateButton(T("common.close"), padH: 12);
        btnClose.Click += (_, _) => form.Close();

        // v2.7.41: 従来の 7 個の個別操作ボタンは「詳細・個別操作 ▾」ドロップダウンへ集約し、迷わず操作できる 5 ボタン構成へ刷新
        var btnInspect = new ToolStripMenuItem(T("recovery.btn_inspect"));
        var btnDownloadCand = new ToolStripMenuItem(T("recovery.btn_download_cand"));
        var btnRestoreSelected = new ToolStripMenuItem(T("recovery.btn_restore_selected"));
        var btnDeleteSelected = new ToolStripMenuItem(T("recovery.btn_delete_selected"));
        var btnKeepMain = new ToolStripMenuItem(T("recovery.btn_keep_main"));
        var btnKeepAllUnlock = new ToolStripMenuItem(T("recovery.btn_keep_all_unlock"));
        var btnFinishEmptyRecovery = new ToolStripMenuItem(T("recovery.btn_close_all_gone"));

        var advancedMenu = new ContextMenuStrip();
        advancedMenu.Items.AddRange(new ToolStripItem[]
        {
            btnInspect,
            btnDownloadCand,
            new ToolStripSeparator(),
            btnKeepMain,
            btnRestoreSelected,
            btnDeleteSelected,
            new ToolStripSeparator(),
            btnKeepAllUnlock,
            btnFinishEmptyRecovery
        });
        btnAdvancedMenu.Click += (_, _) => advancedMenu.Show(btnAdvancedMenu, new Point(0, btnAdvancedMenu.Height));

        btnBar.Controls.AddRange(new Control[]
        {
            btnAutoRecoverAll, btnInspectAll, btnAdvancedMenu, btnCopyAiDiag, btnClose
        });

        var batchLiveStatuses = new Dictionary<string, FtpTransferEngine.RecoveryRemoteStatus>(StringComparer.Ordinal);
        var currentRetainedHistory = new List<PreservationCompletionRecord>(initialRetainedHistory);
        int currentUnverifiableHistoryCount = 0;
        FtpTransferEngine.RecoveryRemoteStatus? currentLiveStatus = null;
        bool dialogBusy = false;

        UploadJournalEntry? GetSelectedEntry() => lv.SelectedItems.Count > 0 ? lv.SelectedItems[0].Tag as UploadJournalEntry : null;
        FtpTransferEngine.RecoveryCandidateItem? GetSelectedCandidate() =>
            lvCandidates.SelectedItems.Count > 0 ? lvCandidates.SelectedItems[0].Tag as FtpTransferEngine.RecoveryCandidateItem : null;

        void SyncRecoveryActionButtons()
        {
            var e = GetSelectedEntry();
            bool hasSel = e != null;
            var st = (hasSel && currentLiveStatus != null && string.Equals(currentLiveStatus.Entry.Id, e!.Id, StringComparison.Ordinal))
                ? currentLiveStatus
                : null;
            var selCand = GetSelectedCandidate();

            bool anyExists = st != null && st.Candidates.Any(c => c.Existence == RemoteFileExistence.Exists);
            bool anyUnknown = st != null && st.Candidates.Any(c => c.Existence is RemoteFileExistence.Unknown or RemoteFileExistence.DirectoryConflict);

            bool canRestoreSelected = false;
            if (!dialogBusy && st != null && selCand != null &&
                selCand.Kind != "MAIN" &&
                selCand.Existence == RemoteFileExistence.Exists &&
                st.MainExistence is RemoteFileExistence.Exists or RemoteFileExistence.NotFound)
            {
                if (selCand.Kind == "TEMP")
                {
                    canRestoreSelected = e!.ExpectedNewSize >= 0 && selCand.Size == e.ExpectedNewSize;
                }
                else
                {
                    canRestoreSelected = true;
                }
            }

            bool canDeleteSelected = !dialogBusy && st != null && selCand != null &&
                selCand.Kind != "MAIN" &&
                selCand.Existence == RemoteFileExistence.Exists;

            bool roMode = _engine.IsReadOnlySession;
            btnInspect.Enabled = !dialogBusy && hasSel;
            btnDownloadCand.Enabled = !dialogBusy && anyExists;
            btnRestoreSelected.Enabled = !roMode && canRestoreSelected;
            btnDeleteSelected.Enabled = !roMode && canDeleteSelected;
            btnKeepMain.Enabled = !roMode && !dialogBusy && st != null &&
                st.MainExistence == RemoteFileExistence.Exists &&
                !anyUnknown;
            btnKeepAllUnlock.Enabled = !roMode && !dialogBusy && st != null &&
                st.MainExistence == RemoteFileExistence.Exists;
            // P2-07: 本ファイルおよび全補助候補がすべて確実に NotFound（Exists/Unknown ゼロ）の場合のみロック解除を許可
            btnFinishEmptyRecovery.Enabled = !roMode && !dialogBusy && st != null &&
                st.MainExistence == RemoteFileExistence.NotFound &&
                !anyExists &&
                !anyUnknown;
            btnAutoRecoverAll.Enabled = !roMode && !dialogBusy && lv.Items.Count > 0;
            btnInspectAll.Enabled = !dialogBusy && lv.Items.Count > 0;
            btnAdvancedMenu.Enabled = !dialogBusy && hasSel;
            btnCopyAiDiag.Enabled = !dialogBusy && (lv.Items.Count > 0 || currentRetainedHistory.Count > 0 || currentUnverifiableHistoryCount > 0);
            btnClose.Enabled = !dialogBusy;

            ThemeManager.StyleButton(btnAutoRecoverAll, _theme, _theme.AccentPrimary);
            ThemeManager.StyleButton(btnInspectAll, _theme);
            ThemeManager.StyleButton(btnAdvancedMenu, _theme);
            ThemeManager.StyleButton(btnCopyAiDiag, _theme);
            ThemeManager.StyleButton(btnClose, _theme);
        }

        // P2-03: 復旧操作の実行中はウィンドウ右上の「×」や Alt+F4 による強制クローズを確実に禁止する
        form.FormClosing += (_, ev) =>
        {
            if (dialogBusy)
            {
                ev.Cancel = true;
                MessageBox.Show(form, T("recovery.busy_close_blocked"), T("recovery.title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };

        void SetDialogBusy(bool busy)
        {
            dialogBusy = busy;
            _isRecoveryOperationRunning = busy;
            if (!IsDisposed) SyncActionMenuStates();
            if (form.IsDisposed) return;
            form.ControlBox = !busy;
            form.Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
            SyncRecoveryActionButtons();
        }

        void RenderCandidates(FtpTransferEngine.RecoveryRemoteStatus? st)
        {
            lvCandidates.Items.Clear();
            if (st == null) return;
            foreach (var c in st.Candidates)
            {
                var ci = new ListViewItem(c.Kind) { Tag = c };
                ci.SubItems.Add(c.RemotePath);
                ci.SubItems.Add(c.Existence.ToString());
                ci.SubItems.Add(c.Size >= 0 ? $"{c.Size:N0} B" : "-");
                ci.SubItems.Add(c.ModifiedUtc > DateTime.MinValue ? c.ModifiedUtc.ToString("O") : "-");
                lvCandidates.Items.Add(ci);
            }
            if (lvCandidates.Items.Count > 0) lvCandidates.Items[0].Selected = true;
        }

        bool IsJapaneseUi() => string.Equals(LocalizationManager.CurrentCode, "ja", StringComparison.OrdinalIgnoreCase);

        void RenderEntryDetail(UploadJournalEntry e, FtpTransferEngine.RecoveryRemoteStatus? liveSt)
        {
            int histCount = e.StagedCurrentMainHistory?.Count ?? 0;
            string reasonDesc = AutoRecovery2Classifier.DescribeManualReviewReason(e.ManualReviewReasonCode, IsJapaneseUi());
            string priorStr = e.PriorStateBeforeManualReview.HasValue ? $" (元工程: {e.PriorStateBeforeManualReview.Value})" : "";
            string liveLine = liveSt != null
                ? $"[最新サーバー状態] MAIN={liveSt.MainExistence}, OLD={liveSt.OldExistence}, TEMP={liveSt.TempExistence}, CUR={liveSt.StagedCurrentExistence}"
                : (!string.IsNullOrWhiteSpace(e.LastVerifiedServerSummary) ? $"[最終確認状態] {e.LastVerifiedServerSummary}" : T("recovery.inspect_hint"));
            string blockLine = !string.IsNullOrWhiteSpace(e.ManualReviewBlockingReason) ? e.ManualReviewBlockingReason : e.Note;
            var retainedRecs = _engine.GetRetainedPreservationRecordsForActiveConnection();
            int retainedPathCnt = retainedRecs.Sum(r => r.RetainedServerAuxiliaryPaths?.Count ?? 0);
            int webSensCnt = retainedRecs.Sum(r => r.RetainedServerAuxiliaryPaths?.Count(rp => FtpTransferEngine.IsWebSensitiveAuxiliaryPath(rp, r.RemotePath)) ?? 0);
            string retainedBanner = retainedPathCnt > 0
                ? $"{Environment.NewLine}保持済候補 : サーバー上に保持中の旧補助候補 {retainedPathCnt} 件（公開Web要注意 {webSensCnt} 件）あり —「AI診断ログをコピー」で全パスとPC保全先を確認し、必要に応じて手動整理してください。"
                : "";
            txtDetail.Text = $"{liveLine}{Environment.NewLine}" +
                             $"対象パス   : {e.RemotePath}  (OrigSize={e.OriginalSize}, ExpectedNewSize={e.ExpectedNewSize}){Environment.NewLine}" +
                             $"状態/理由  : {e.State}{priorStr}  |  {e.ManualReviewReasonCode}: {reasonDesc}  |  履歴={histCount}{Environment.NewLine}" +
                             $"保留理由   : {blockLine}{retainedBanner}";
        }

        Action<string?>? refreshRetainedHistoryUi = null;
        void PopulateEntriesToList(IReadOnlyList<UploadJournalEntry> latest, bool preserveBatchStatuses = false)
        {
            string? prevSelectedId = GetSelectedEntry()?.Id;
            if (!preserveBatchStatuses) batchLiveStatuses.Clear();
            currentLiveStatus = null;
            lvCandidates.Items.Clear();
            lv.Items.Clear();
            bool jaUi = IsJapaneseUi();
            foreach (var e in latest)
            {
                var lvi = new ListViewItem(e.RemotePath) { Tag = e };
                string stateLabel = e.PendingStrictApproval ? $"{e.State} (承認待ち)" : e.State.ToString();
                lvi.SubItems.Add(stateLabel);
                lvi.SubItems.Add($"{e.ManualReviewReasonCode}: {AutoRecovery2Classifier.DescribeManualReviewReason(e.ManualReviewReasonCode, jaUi)}");
                lvi.SubItems.Add(e.UpdatedAtUtc);
                lvi.SubItems.Add(!string.IsNullOrWhiteSpace(e.ManualReviewBlockingReason) ? e.ManualReviewBlockingReason : e.Note);
                lv.Items.Add(lvi);
            }
            int nextIdx = RecoveryAndDetailLayoutHelper.ResolveReloadSelectedEntryIndex(
                latest.Select(x => x.Id).ToList(), prevSelectedId);
            if (nextIdx >= 0 && nextIdx < lv.Items.Count) lv.Items[nextIdx].Selected = true;
            else txtDetail.Text = T("recovery.none");
            refreshRetainedHistoryUi?.Invoke(null);
            SyncRecoveryActionButtons();
        }

        async Task ReloadListAsync()
        {
            var latest = await _engine.GetPendingRecoveryEntriesAsync();
            if (form.IsDisposed) return;
            PopulateEntriesToList(latest);
        }

        async Task InvalidateAndRefreshAfterRecoveryFailureAsync(
            IReadOnlyCollection<string>? affectedEntryIds,
            bool invalidateAllOnBatch)
        {
            await RecoveryAndDetailLayoutHelper.InvalidateAndRefreshAfterRecoveryFailureCoreAsync(
                liveStatusCache: batchLiveStatuses,
                affectedEntryIds: affectedEntryIds,
                invalidateAllOnBatch: invalidateAllOnBatch,
                getCurrentSelectedEntryId: () => form.IsDisposed ? null : GetSelectedEntry()?.Id,
                clearCurrentViewAndDisableActions: () =>
                {
                    currentLiveStatus = null;
                    if (form.IsDisposed) return;
                    lvCandidates.Items.Clear();
                    var curSel = GetSelectedEntry();
                    if (curSel != null) RenderEntryDetail(curSel, null);
                    else txtDetail.Text = lv.Items.Count == 0 ? T("recovery.none") : T("recovery.inspect_hint");
                    SyncRecoveryActionButtons();
                },
                reloadEntriesAsync: ReloadListAsync,
                onReloadFailed: reloadEx =>
                {
                    if (form.IsDisposed) return;
                    var curSel = GetSelectedEntry();
                    if (curSel == null || !batchLiveStatuses.ContainsKey(curSel.Id))
                    {
                        currentLiveStatus = null;
                        lvCandidates.Items.Clear();
                        txtDetail.Text = T("recovery.load_err", reloadEx.Message);
                    }
                    SyncRecoveryActionButtons();
                });
        }

        lv.SelectedIndexChanged += (_, _) =>
        {
            currentLiveStatus = null;
            lvCandidates.Items.Clear();
            var e = GetSelectedEntry();
            if (e != null)
            {
                if (batchLiveStatuses.TryGetValue(e.Id, out var cachedSt))
                {
                    currentLiveStatus = cachedSt;
                    RenderCandidates(cachedSt);
                }
                RenderEntryDetail(e, currentLiveStatus);
            }
            else
            {
                txtDetail.Text = lv.Items.Count == 0 ? T("recovery.none") : T("recovery.inspect_hint");
            }
            SyncRecoveryActionButtons();
        };

        // ① 安全に一括自動復旧 (Auto-Recovery 2.1: 安全証明できた項目のみ一括解決・強制削除なし)
        btnAutoRecoverAll.Click += async (_, _) =>
        {
            if (!_engine.IsConnected) return;
            var snapIds = lv.Items.Cast<ListViewItem>()
                .Select(x => (x.Tag as UploadJournalEntry)?.Id)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Cast<string>()
                .ToList();
            SetDialogBusy(true);
            try
            {
                Func<StrictRecoveryMutationRequest, CancellationToken, Task<bool>>? strictConfirm =
                    _engine.AutoRecoveryMode == AutoRecoveryMode.Strict
                        ? (req, tok) =>
                        {
                            if (tok.IsCancellationRequested || form.IsDisposed) return Task.FromResult(false);
                            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                            form.BeginInvoke(new Action(() =>
                            {
                                if (form.IsDisposed || tok.IsCancellationRequested) { tcs.TrySetResult(false); return; }
                                var dr = MessageBox.Show(
                                    form,
                                    T("recovery.strict_confirm_body", req.OperationKind, req.TargetPath, req.Summary),
                                    T("recovery.strict_confirm_title"),
                                    MessageBoxButtons.YesNo,
                                    MessageBoxIcon.Warning,
                                    MessageBoxDefaultButton.Button2);
                                tcs.TrySetResult(dr == DialogResult.Yes);
                            }));
                            return tcs.Task;
                        }
                        : null;

                var summary = await _engine.RunOnDemandAutoRecoveryAsync(
                    reevaluateManualReview: true,
                    log: EnqueueLog,
                    ct: CancellationToken.None,
                    confirmStrictServerMutationAsync: strictConfirm);
                if (!form.IsDisposed) await ReloadListAsync();
                await LoadRemoteDirectoryAsync(_currentRemotePath);
                if (!form.IsDisposed)
                {
                    MessageBox.Show(
                        form,
                        T("recovery.batch_auto_done", summary.AutoResolvedCount, summary.PriorManualReviewResolvedCount, summary.StillPendingCount, summary.ManualReviewCount),
                        T("recovery.title"),
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                await InvalidateAndRefreshAfterRecoveryFailureAsync(snapIds, invalidateAllOnBatch: true);
                if (!form.IsDisposed) MessageBox.Show(form, ex.Message, T("recovery.title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                SetDialogBusy(false);
            }
        };

        // ② 全件の最新サーバー状態を再検証（読み取り専用）
        btnInspectAll.Click += async (_, _) =>
        {
            var curEntries = lv.Items.Cast<ListViewItem>().Select(x => x.Tag as UploadJournalEntry).Where(x => x != null).Cast<UploadJournalEntry>().ToList();
            if (curEntries.Count == 0) return;
            SetDialogBusy(true);
            try
            {
                var inspectedMap = await _engine.InspectAllPendingRecoveryEntriesAsync(
                    curEntries,
                    (done, tot, path) =>
                    {
                        if (!form.IsDisposed)
                        {
                            form.BeginInvoke(new Action(() =>
                            {
                                if (!form.IsDisposed) txtDetail.Text = $"[{done}/{tot}] サーバー状態を再検証中... {path}";
                            }));
                        }
                    },
                    CancellationToken.None);
                batchLiveStatuses.Clear();
                foreach (var kv in inspectedMap) batchLiveStatuses[kv.Key] = kv.Value;

                var sel = GetSelectedEntry();
                if (sel != null)
                {
                    if (batchLiveStatuses.TryGetValue(sel.Id, out var selSt))
                    {
                        currentLiveStatus = selSt;
                        RenderCandidates(selSt);
                        RenderEntryDetail(sel, selSt);
                    }
                    else
                    {
                        currentLiveStatus = null;
                        lvCandidates.Items.Clear();
                        RenderEntryDetail(sel, null);
                    }
                }
                else
                {
                    currentLiveStatus = null;
                    lvCandidates.Items.Clear();
                    txtDetail.Text = lv.Items.Count == 0 ? T("recovery.none") : T("recovery.batch_inspect_done", inspectedMap.Count);
                }
                EnqueueLog($"[Auto-Recovery 2.1] {T("recovery.batch_inspect_done", inspectedMap.Count)}");
            }
            catch (Exception ex)
            {
                // v2.7.41 (P2-02): 一括再検証失敗時は対象全エントリの古い検証キャッシュを無効化し、
                // 同一エントリを再選択しても古い検証結果が復活しないよう同期する。
                RecoveryAndDetailLayoutHelper.InvalidateInspectionCacheOnBatchFailure(
                    batchLiveStatuses, curEntries.Select(x => x.Id));
                if (!form.IsDisposed)
                {
                    var curSel = GetSelectedEntry();
                    if (curSel == null || !batchLiveStatuses.ContainsKey(curSel.Id))
                    {
                        currentLiveStatus = null;
                        lvCandidates.Items.Clear();
                        if (curSel != null) RenderEntryDetail(curSel, null);
                        else txtDetail.Text = lv.Items.Count == 0 ? T("recovery.none") : T("recovery.inspect_hint");
                    }
                    SyncRecoveryActionButtons();
                    MessageBox.Show(form, ex.Message, T("recovery.title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            finally
            {
                SetDialogBusy(false);
            }
        };

        // AI診断ログをコピー（復旧保留 0 件でも保全済み履歴があればコピー可能・バックグラウンド生成＋例外安全捕捉）
        btnCopyAiDiag.Click += async (_, _) =>
        {
            try
            {
                var curEntries = lv.Items.Cast<ListViewItem>().Select(x => x.Tag as UploadJournalEntry).Where(x => x != null).Cast<UploadJournalEntry>().ToList();
                var liveSnapshot = new Dictionary<string, FtpTransferEngine.RecoveryRemoteStatus>(batchLiveStatuses, StringComparer.Ordinal);
                var loadResCopy = await Task.Run(() => _engine.GetRetainedPreservationLoadResultForActiveConnection());
                currentRetainedHistory = loadResCopy.Records;
                currentUnverifiableHistoryCount = loadResCopy.UnverifiableCount;
                if (curEntries.Count == 0 && currentRetainedHistory.Count == 0 && currentUnverifiableHistoryCount == 0) return;
                string report = await Task.Run(() => _engine.BuildAiRecoveryDiagnosticReport(curEntries, liveSnapshot));
                if (form.IsDisposed) return;
                Clipboard.SetText(report);
                string msg = currentRetainedHistory.Count > 0
                    ? T("recovery.ai_diag_copied_with_retained", curEntries.Count, currentRetainedHistory.Count)
                    : T("recovery.ai_diag_copied", curEntries.Count);
                MessageBox.Show(form, msg, T("recovery.title"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                if (!form.IsDisposed) MessageBox.Show(form, ex.Message, T("recovery.title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        };

        lvCandidates.SelectedIndexChanged += (_, _) => SyncRecoveryActionButtons();

        btnInspect.Click += async (_, _) =>
        {
            var e = GetSelectedEntry();
            if (e == null) return;
            string inspectedId = e.Id;
            SetDialogBusy(true);
            try
            {
                var st = await _engine.InspectRecoveryEntryAsync(e, CancellationToken.None);
                batchLiveStatuses[inspectedId] = st;
                if (!form.IsDisposed &&
                    RecoveryAndDetailLayoutHelper.ShouldApplyAsyncInspectionResultToView(inspectedId, GetSelectedEntry()?.Id))
                {
                    currentLiveStatus = st;
                    RenderCandidates(st);
                    RenderEntryDetail(e, st);
                }
            }
            catch (Exception ex)
            {
                // v2.7.41 (P2-02): 個別再検証失敗時は対象エントリ ID の古い検証キャッシュを無効化する。
                // 同一エントリが選択中の場合のみ画面を未検証状態へ同期し、別エントリ選択中は画面を上書きしない。
                RecoveryAndDetailLayoutHelper.InvalidateInspectionCacheOnSingleFailure(batchLiveStatuses, inspectedId);
                if (!form.IsDisposed)
                {
                    var curSel = GetSelectedEntry();
                    if (RecoveryAndDetailLayoutHelper.ShouldApplyAsyncInspectionResultToView(inspectedId, curSel?.Id))
                    {
                        currentLiveStatus = null;
                        lvCandidates.Items.Clear();
                        if (curSel != null) RenderEntryDetail(curSel, null);
                        SyncRecoveryActionButtons();
                    }
                    MessageBox.Show(form, ex.Message, T("recovery.title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            finally
            {
                SetDialogBusy(false);
            }
        };

        btnDownloadCand.Click += async (_, _) =>
        {
            var e = GetSelectedEntry();
            if (e == null || currentLiveStatus == null) return;

            var existingCands = currentLiveStatus.Candidates
                .Where(c => c.Existence == RemoteFileExistence.Exists)
                .ToList();
            if (existingCands.Count == 0) return;

            using var fbd = new FolderBrowserDialog
            {
                Description = T("recovery.download_dir_desc"),
                SelectedPath = Directory.Exists(_currentLocalPath) ? _currentLocalPath : Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
            };
            if (fbd.ShowDialog(form) != DialogResult.OK || string.IsNullOrWhiteSpace(fbd.SelectedPath)) return;

            SetDialogBusy(true);
            try
            {
                var (outDir, saved) = await _engine.DownloadRecoveryCandidatesToLocalAsync(
                    e, existingCands, fbd.SelectedPath, CancellationToken.None);
                MessageBox.Show(form, T("recovery.download_done", saved, outDir), T("recovery.title"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                OpenFolderInExplorerSafe(outDir);
            }
            catch (Exception ex)
            {
                MessageBox.Show(form, ex.Message, T("recovery.title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                SetDialogBusy(false);
            }
        };

        List<FtpTransferEngine.ExpectedCandidateMetadata> BuildExpectedMetadataForPaths(IEnumerable<string> paths)
        {
            var result = new List<FtpTransferEngine.ExpectedCandidateMetadata>();
            if (currentLiveStatus == null) return result;
            var pathSet = new HashSet<string>(paths.Where(p => !string.IsNullOrWhiteSpace(p)), StringComparer.Ordinal);
            foreach (var c in currentLiveStatus.Candidates)
            {
                if (c.Existence is RemoteFileExistence.Exists or RemoteFileExistence.NotFound &&
                    pathSet.Contains(c.RemotePath))
                {
                    result.Add(new FtpTransferEngine.ExpectedCandidateMetadata(c.RemotePath, c.Size, c.ModifiedUtc, c.Existence));
                }
            }
            return result;
        }

        btnRestoreSelected.Click += async (_, _) =>
        {
            var e = GetSelectedEntry();
            var cand = GetSelectedCandidate();
            if (e == null || cand == null) return;
            if (MessageBox.Show(
                form,
                T("recovery.confirm_restore_selected", cand.Kind, cand.RemotePath, e.RemotePath),
                T("recovery.title"),
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

            string? expectedUpdated = currentLiveStatus?.Entry.UpdatedAtUtc ?? e.UpdatedAtUtc;
            var expectedMeta = BuildExpectedMetadataForPaths(new[] { cand.RemotePath, e.RemotePath });
            SetDialogBusy(true);
            try
            {
                await InvokeManualRecoveryRestoreAsync(
                    engine: _engine,
                    entryId: e.Id,
                    candidate: cand,
                    log: EnqueueLog,
                    ct: CancellationToken.None,
                    expectedUpdatedAtUtc: expectedUpdated,
                    expectedMetadata: expectedMeta);
                if (!form.IsDisposed) await ReloadListAsync();
                await LoadRemoteDirectoryAsync(_currentRemotePath);
            }
            catch (Exception ex)
            {
                await InvalidateAndRefreshAfterRecoveryFailureAsync(new[] { e.Id }, invalidateAllOnBatch: false);
                if (!form.IsDisposed) MessageBox.Show(form, ex.Message, T("recovery.title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                SetDialogBusy(false);
            }
        };

        btnDeleteSelected.Click += async (_, _) =>
        {
            var e = GetSelectedEntry();
            var cand = GetSelectedCandidate();
            if (e == null || cand == null) return;
            if (MessageBox.Show(
                form,
                T("recovery.confirm_delete_selected", cand.Kind, cand.RemotePath),
                T("recovery.title"),
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

            string? expectedUpdated = currentLiveStatus?.Entry.UpdatedAtUtc ?? e.UpdatedAtUtc;
            var expectedMeta = BuildExpectedMetadataForPaths(new[] { cand.RemotePath });
            SetDialogBusy(true);
            try
            {
                await _engine.ResolveRecoveryDeleteSingleCandidateAsync(
                    entryId: e.Id,
                    candidateRemotePath: cand.RemotePath,
                    log: EnqueueLog,
                    ct: CancellationToken.None,
                    expectedUpdatedAtUtc: expectedUpdated,
                    expectedMetadata: expectedMeta);
                if (!form.IsDisposed) await ReloadListAsync();
                await LoadRemoteDirectoryAsync(_currentRemotePath);
            }
            catch (Exception ex)
            {
                await InvalidateAndRefreshAfterRecoveryFailureAsync(new[] { e.Id }, invalidateAllOnBatch: false);
                if (!form.IsDisposed) MessageBox.Show(form, ex.Message, T("recovery.title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                SetDialogBusy(false);
            }
        };

        btnKeepMain.Click += async (_, _) =>
        {
            var e = GetSelectedEntry();
            if (e == null || currentLiveStatus == null) return;

            var auxToDelete = currentLiveStatus.Candidates
                .Where(c => c.Kind != "MAIN" && c.Existence == RemoteFileExistence.Exists)
                .Select(c => c.RemotePath)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            string deleteListText = auxToDelete.Count == 0
                ? "(none)"
                : string.Join(Environment.NewLine, auxToDelete.Select(p => $"  - {p}"));

            if (MessageBox.Show(
                form,
                T("recovery.confirm_keep_main_list", e.RemotePath, deleteListText),
                T("recovery.title"),
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

            string? expectedUpdated = currentLiveStatus?.Entry.UpdatedAtUtc ?? e.UpdatedAtUtc;
            var expectedMeta = BuildExpectedMetadataForPaths(auxToDelete.Append(e.RemotePath));
            SetDialogBusy(true);
            try
            {
                await _engine.ResolveRecoveryKeepMainAsync(
                    entryId: e.Id,
                    approvedDeletePaths: auxToDelete,
                    log: EnqueueLog,
                    ct: CancellationToken.None,
                    expectedUpdatedAtUtc: expectedUpdated,
                    expectedMetadata: expectedMeta);
                if (!form.IsDisposed) await ReloadListAsync();
                await LoadRemoteDirectoryAsync(_currentRemotePath);
            }
            catch (Exception ex)
            {
                await InvalidateAndRefreshAfterRecoveryFailureAsync(new[] { e.Id }, invalidateAllOnBatch: false);
                if (!form.IsDisposed) MessageBox.Show(form, ex.Message, T("recovery.title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                SetDialogBusy(false);
            }
        };

        btnKeepAllUnlock.Click += async (_, _) =>
        {
            var e = GetSelectedEntry();
            if (e == null) return;
            if (MessageBox.Show(
                form,
                T("recovery.confirm_keep_all_unlock", e.RemotePath),
                T("recovery.title"),
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

            string? expectedUpdated = currentLiveStatus?.Entry.UpdatedAtUtc ?? e.UpdatedAtUtc;
            var expectedMeta = BuildExpectedMetadataForPaths(new[] { e.RemotePath });
            SetDialogBusy(true);
            try
            {
                await _engine.ResolveRecoveryKeepAllUnlockAsync(
                    entryId: e.Id,
                    log: EnqueueLog,
                    ct: CancellationToken.None,
                    expectedUpdatedAtUtc: expectedUpdated,
                    expectedMetadata: expectedMeta);
                if (!form.IsDisposed) await ReloadListAsync();
                await LoadRemoteDirectoryAsync(_currentRemotePath);
            }
            catch (Exception ex)
            {
                await InvalidateAndRefreshAfterRecoveryFailureAsync(new[] { e.Id }, invalidateAllOnBatch: false);
                if (!form.IsDisposed) MessageBox.Show(form, ex.Message, T("recovery.title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                SetDialogBusy(false);
            }
        };

        btnFinishEmptyRecovery.Click += async (_, _) =>
        {
            var e = GetSelectedEntry();
            if (e == null) return;
            if (MessageBox.Show(
                form,
                T("recovery.confirm_close_all_gone", e.RemotePath),
                T("recovery.title"),
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

            string? expectedUpdated = currentLiveStatus?.Entry.UpdatedAtUtc ?? e.UpdatedAtUtc;
            SetDialogBusy(true);
            try
            {
                await _engine.ResolveRecoveryCloseWhenAllGoneAsync(
                    entryId: e.Id,
                    log: EnqueueLog,
                    ct: CancellationToken.None,
                    expectedUpdatedAtUtc: expectedUpdated);
                if (!form.IsDisposed) await ReloadListAsync();
                await LoadRemoteDirectoryAsync(_currentRemotePath);
            }
            catch (Exception ex)
            {
                await InvalidateAndRefreshAfterRecoveryFailureAsync(new[] { e.Id }, invalidateAllOnBatch: false);
                if (!form.IsDisposed) MessageBox.Show(form, ex.Message, T("recovery.title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                SetDialogBusy(false);
            }
        };

        var tabControl = new TabControl { Dock = DockStyle.Fill };
        var tabPending = new TabPage(T("recovery.tab_pending", entries.Count))
        {
            BackColor = _theme.BgPanel,
            ForeColor = _theme.TextPrimary,
            Padding = new Padding(4)
        };
        var compactSubTabs = new TabControl { Dock = DockStyle.Fill };
        var compactEntriesTab = new TabPage(T("recovery.col_path")) { BackColor = _theme.BgPanel, ForeColor = _theme.TextPrimary, Padding = new Padding(2) };
        var compactCandTab = new TabPage(T("recovery.cand_header").TrimEnd(':', '：')) { BackColor = _theme.BgPanel, ForeColor = _theme.TextPrimary, Padding = new Padding(2) };
        var compactDetailTab = new TabPage(T("recovery.col_note")) { BackColor = _theme.BgPanel, ForeColor = _theme.TextPrimary, Padding = new Padding(2) };
        compactSubTabs.TabPages.Add(compactEntriesTab);
        compactSubTabs.TabPages.Add(compactCandTab);
        compactSubTabs.TabPages.Add(compactDetailTab);

        tabPending.Controls.Add(lv);
        tabPending.Controls.Add(lblCandTitle);
        tabPending.Controls.Add(lvCandidates);
        tabPending.Controls.Add(txtDetail);

        bool isCompactPendingMode = false;
        bool isSyncingRecoveryLayout = false;

        // v2.7.41 (P2-02): 通常画面では 3 領域表示を維持し、1280x720@200%/250% 等の極小画面で
        // 3 領域の実用的最小高さを確保できない場合のみコンパクトタブ切替へ自動移行する。
        void SyncPendingRecoveryPaneHeights()
        {
            if (form.IsDisposed || tabPending.IsDisposed || isSyncingRecoveryLayout) return;
            isSyncingRecoveryLayout = true;
            try
            {
                float curDpi = form.IsHandleCreated && form.DeviceDpi > 0 ? form.DeviceDpi : DeviceDpi;
                isCompactPendingMode = ApplyPendingRecoveryLayoutCore(
                    form,
                    descHost,
                    lblDesc,
                    tabPending,
                    lv,
                    lblCandTitle,
                    lvCandidates,
                    txtDetail,
                    compactSubTabs,
                    compactEntriesTab,
                    compactCandTab,
                    compactDetailTab,
                    btnBar,
                    isCompactPendingMode,
                    curDpi);
            }
            finally
            {
                isSyncingRecoveryLayout = false;
            }
        }
        form.Shown += (_, _) => SyncPendingRecoveryPaneHeights();
        form.SizeChanged += (_, _) => SyncPendingRecoveryPaneHeights();
        form.DpiChanged += (_, _) => SyncPendingRecoveryPaneHeights();
        tabPending.SizeChanged += (_, _) => SyncPendingRecoveryPaneHeights();

        var tabRetained = new TabPage(T("recovery.tab_retained", initialRetainedHistory.Count))
        {
            BackColor = _theme.BgPanel,
            ForeColor = _theme.TextPrimary,
            Padding = new Padding(6)
        };
        var lblRetainedDesc = new Label
        {
            Text = T("recovery.retained_desc"),
            Dock = DockStyle.Top,
            AutoSize = true,
            MaximumSize = new Size(860, 0),
            ForeColor = _theme.TextSecondary,
            Padding = new Padding(0, 0, 0, 6)
        };
        AttachDialogWrapTracking(form, tabRetained, lblRetainedDesc);
        var lvRetained = new BufferedListView
        {
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            Dock = DockStyle.Fill,
            BackColor = _theme.BgList,
            ForeColor = _theme.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle
        };
        lvRetained.Columns.Add(T("recovery.retained_col_aux"), 200);
        lvRetained.Columns.Add(T("recovery.retained_col_target"), 145);
        lvRetained.Columns.Add(T("recovery.retained_col_warning"), 115);
        lvRetained.Columns.Add(T("recovery.retained_col_verify"), 180);
        lvRetained.Columns.Add(T("recovery.retained_col_time"), 120);
        lvRetained.Columns.Add(T("recovery.retained_col_manifest"), 180);

        var retainedBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Padding = new Padding(0, 6, 0, 0)
        };
        var btnOpenPreservedDir = CreateButton(T("recovery.btn_open_preserved_dir"), padH: 10);
        var btnVerifyFullAsync = CreateButton(T("recovery.btn_verify_preserved_full"), padH: 10);
        var lblVerifyStatus = new Label { AutoSize = true, ForeColor = _theme.TextSecondary, Padding = new Padding(8, 7, 0, 0) };
        ThemeManager.StyleButton(btnOpenPreservedDir, _theme);
        ThemeManager.StyleButton(btnVerifyFullAsync, _theme);
        CancellationTokenSource? fullVerifyCts = null;
        form.FormClosed += (_, _) => { try { fullVerifyCts?.Cancel(); fullVerifyCts?.Dispose(); } catch { } fullVerifyCts = null; };

        btnOpenPreservedDir.Click += (_, _) =>
        {
            string? targetDir = null;
            if (lvRetained.SelectedItems.Count > 0 && lvRetained.SelectedItems[0].Tag is string mp && !string.IsNullOrWhiteSpace(mp))
            {
                targetDir = Path.GetDirectoryName(mp);
            }
            if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
            {
                targetDir = FtpTransferEngine.GetRecoveryPreservationRootDirectory();
            }
            if (!string.IsNullOrWhiteSpace(targetDir) && Directory.Exists(targetDir))
            {
                try { var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false }; psi.ArgumentList.Add(targetDir); Process.Start(psi); }
                catch (Exception ex) { MessageBox.Show(form, ex.Message, T("recovery.title"), MessageBoxButtons.OK, MessageBoxIcon.Error); }
            }
        };
        btnVerifyFullAsync.Click += async (_, _) =>
        {
            if (fullVerifyCts != null)
            {
                try { fullVerifyCts.Cancel(); } catch { }
                return;
            }
            if (currentRetainedHistory.Count == 0) return;
            var cts = new CancellationTokenSource();
            fullVerifyCts = cts;
            string runToken = Guid.NewGuid().ToString("N");
            btnVerifyFullAsync.Text = T("recovery.btn_verify_preserved_cancel");
            lblVerifyStatus.Text = T("recovery.verify_progress", 0, currentRetainedHistory.Count);
            try
            {
                var prog = new Progress<(int Completed, int Total, string RemotePath)>(p =>
                {
                    if (!form.IsDisposed) lblVerifyStatus.Text = T("recovery.verify_progress", p.Completed, p.Total);
                });
                var snapshot = currentRetainedHistory.ToList();
                var freshResults = await FtpTransferEngine.VerifyRetainedPreservationRecordsFullAsync(snapshot, prog, cts.Token, verifyRunToken: runToken);
                if (!form.IsDisposed)
                {
                    // v2.7.41 (P2-01): 実行トークンは検証完了直後の 1 回表示のみに使用し、画面へ常駐保持しない。
                    refreshRetainedHistoryUi?.Invoke(runToken);
                    var sum = FtpTransferEngine.SummarizePreservationVerificationResults(freshResults.Values);
                    lblVerifyStatus.Text = T("recovery.verify_done_summary", sum.VerifiedCount, sum.PastCachedCount, sum.UnverifiedCount, sum.IssueCount);
                }
            }
            catch (OperationCanceledException)
            {
                if (!form.IsDisposed)
                {
                    refreshRetainedHistoryUi?.Invoke(null);
                    lblVerifyStatus.Text = T("recovery.verify_canceled");
                }
            }
            catch (Exception ex)
            {
                if (!form.IsDisposed)
                {
                    refreshRetainedHistoryUi?.Invoke(null);
                    lblVerifyStatus.Text = ex.Message;
                }
            }
            finally
            {
                if (ReferenceEquals(fullVerifyCts, cts)) fullVerifyCts = null;
                cts.Dispose();
                if (!form.IsDisposed) btnVerifyFullAsync.Text = T("recovery.btn_verify_preserved_full");
            }
        };

        retainedBar.Controls.Add(btnOpenPreservedDir);
        retainedBar.Controls.Add(btnVerifyFullAsync);
        retainedBar.Controls.Add(lblVerifyStatus);
        tabRetained.Controls.Add(lvRetained);
        tabRetained.Controls.Add(retainedBar);
        tabRetained.Controls.Add(lblRetainedDesc);

        tabControl.TabPages.Add(tabPending);
        tabControl.TabPages.Add(tabRetained);

        refreshRetainedHistoryUi = (oneShotFreshRunToken) =>
        {
            RetainedPreservationLoadResult loadRes;
            try
            {
                loadRes = _engine.GetRetainedPreservationLoadResultForActiveConnection();
            }
            catch
            {
                loadRes = new RetainedPreservationLoadResult(new List<PreservationCompletionRecord>(), new List<UnverifiablePreservationHistoryItem>());
            }
            currentRetainedHistory = loadRes.Records;
            currentUnverifiableHistoryCount = loadRes.UnverifiableCount;
            lvRetained.Items.Clear();
            int totalRetainedFiles = 0;
            var evalList = new List<PreservationVerificationResult>();
            foreach (var hr in currentRetainedHistory)
            {
                if (hr.RetainedServerAuxiliaryPaths == null) continue;
                PreservationVerificationResult vr = FtpTransferEngine.EvaluatePreservationRecordMetadataFast(hr, oneShotFreshRunToken);
                evalList.Add(vr);
                string verifyLabel = FtpTransferEngine.FormatPreservationVerificationResult(vr, T);
                foreach (string rp in hr.RetainedServerAuxiliaryPaths)
                {
                    totalRetainedFiles++;
                    bool isWebSens = FtpTransferEngine.IsWebSensitiveAuxiliaryPath(rp, hr.RemotePath);
                    string displayAuxPath = FtpTransferEngine.FormatRetainedPathForDisplay(_engine.ActiveConnectionInfo, rp, hr.RemotePath, hr.ManifestPath, hr.ManifestContentSha256);
                    string displayTargetPath = FtpTransferEngine.FormatRetainedPathForDisplay(_engine.ActiveConnectionInfo, hr.RemotePath, isKnownCanonicalTargetPath: true);
                    var rvi = new ListViewItem(displayAuxPath) { Tag = hr.ManifestPath };
                    rvi.SubItems.Add(displayTargetPath);
                    rvi.SubItems.Add(isWebSens ? T("recovery.retained_web_warn") : T("recovery.retained_web_normal"));
                    rvi.SubItems.Add(verifyLabel);
                    rvi.SubItems.Add(hr.CompletedAtUtc);
                    rvi.SubItems.Add(hr.ManifestPath);
                    lvRetained.Items.Add(rvi);
                }
            }
            var curSum = FtpTransferEngine.SummarizePreservationVerificationResults(evalList);
            if (fullVerifyCts == null && (currentRetainedHistory.Count > 0 || loadRes.UnverifiableCount > 0))
            {
                string statusText = T("recovery.verify_counts_header", curSum.VerifiedCount, curSum.PastCachedCount, curSum.UnverifiedCount, curSum.IssueCount);
                if (loadRes.UnverifiableCount > 0)
                {
                    statusText += T("recovery.retained_unverifiable_suffix",
                        loadRes.UnverifiableCount, loadRes.AccessDeniedCount, loadRes.TransientIoErrorCount,
                        loadRes.ManifestCorruptOrConflictCount, loadRes.MissingScopeCount);
                }
                lblVerifyStatus.Text = statusText;
            }
            tabPending.Text = T("recovery.tab_pending", lv.Items.Count);
            tabRetained.Text = T("recovery.tab_retained", totalRetainedFiles);
            btnOpenPreservedDir.Enabled = totalRetainedFiles > 0 || loadRes.UnverifiableCount > 0 || Directory.Exists(FtpTransferEngine.GetRecoveryPreservationRootDirectory());
            btnVerifyFullAsync.Enabled = currentRetainedHistory.Count > 0;
        };

        form.Controls.Add(tabControl);
        form.Controls.Add(btnBar);
        form.Controls.Add(descHost);
        PopulateEntriesToList(entries);
        if (entries.Count == 0 && (currentRetainedHistory.Count > 0 || currentUnverifiableHistoryCount > 0))
        {
            tabControl.SelectedTab = tabRetained;
        }
        form.ShowDialog(this);
        await RefreshPendingRecoveryBadgeAsync();
    }

    // --- フォルダ作成・リネーム・削除 ---
    private void CreateLocalDirectoryPrompt()
    {
        string? name = ShowInputDialog(T("msg.mkdir_local_title"), T("msg.mkdir_local_prompt"));
        if (string.IsNullOrWhiteSpace(name)) return;
        string trimmed = name.Trim();
        if (trimmed is "." or "..")
        {
            MessageBox.Show(this, T("msg.name_invalid_dots"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Any(char.IsControl))
        {
            MessageBox.Show(this, T("msg.name_invalid_slash"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        try
        {
            Directory.CreateDirectory(Path.Combine(_currentLocalPath, trimmed));
            LoadLocalDirectory(_currentLocalPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, T("msg.mkdir_failed", ex.Message), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task CreateRemoteDirectoryPromptAsync()
    {
        if (!IsRemoteViewBoundToActiveSession() || _isTransferring || _isRecoveryOperationRunning || _isRemoteMutationRunning) return;
        if (!EnsureRemoteWriteAllowedAndConfirm(T("pane.new_folder"), _remoteLoadedPath)) return;
        string reqSession = _engine.ActiveSessionId;
        string baseDir = _remoteLoadedPath.TrimEnd('/');

        string? name = ShowInputDialog(T("msg.mkdir_remote_title"), T("msg.mkdir_remote_prompt", _remoteLoadedPath));
        if (string.IsNullOrWhiteSpace(name)) return;
        if (!IsRemoteViewBoundToActiveSession() || !string.Equals(reqSession, _engine.ActiveSessionId, StringComparison.Ordinal))
        {
            MessageBox.Show(this, T("msg.session_changed_abort"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        string trimmed = name.Trim();
        if (trimmed is "." or "..")
        {
            MessageBox.Show(this, T("msg.name_invalid_dots"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Any(char.IsControl))
        {
            MessageBox.Show(this, T("msg.name_invalid_slash"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _isRemoteMutationRunning = true;
        SyncActionMenuStates();
        try
        {
            bool created = await _engine.CreateDirectoryAsync($"{baseDir}/{trimmed}", CancellationToken.None);
            EnqueueLog(created
                ? $"Remote directory created: {baseDir}/{trimmed}"
                : $"Remote directory already exists: {baseDir}/{trimmed}");
            await LoadRemoteDirectoryAsync(_remoteLoadedPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, T("msg.mkdir_failed", ex.Message), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Error);
            await LoadRemoteDirectoryAsync(_remoteLoadedPath);
        }
        finally
        {
            _isRemoteMutationRunning = false;
            SyncActionMenuStates();
        }
    }

    private async Task RenameSelectedRemoteItemAsync()
    {
        if (!IsRemoteViewBoundToActiveSession() || _isTransferring || _isRecoveryOperationRunning || _isRemoteMutationRunning || _lvRemote.SelectedItems.Count == 0) return;
        if (_lvRemote.SelectedItems[0].Tag is not FtpListItem item) return;

        if (!EnsureRemoteWriteAllowedAndConfirm(T("ctx.remote.rename"), item.FullName)) return;
        string reqSession = _engine.ActiveSessionId;
        string baseDir = _remoteLoadedPath.TrimEnd('/');
        string? newName = ShowInputDialog(T("msg.rename_title"), $"{T("msg.rename_prompt")}\n[{_engine.ActiveConnectionDisplay}]", item.Name);
        if (string.IsNullOrWhiteSpace(newName) || newName.Trim() == item.Name) return;
        if (!IsRemoteViewBoundToActiveSession() || !string.Equals(reqSession, _engine.ActiveSessionId, StringComparison.Ordinal))
        {
            MessageBox.Show(this, T("msg.session_changed_abort"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        string trimmed = newName.Trim();
        if (trimmed is "." or "..")
        {
            MessageBox.Show(this, T("msg.name_invalid_dots"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Any(char.IsControl))
        {
            MessageBox.Show(this, T("msg.name_invalid_slash"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _isRemoteMutationRunning = true;
        SyncActionMenuStates();
        try
        {
            string destPath = $"{baseDir}/{trimmed}";

            bool existsInCache = _cachedRemoteItems.Any(x =>
                !string.Equals(x.FullName, item.FullName, StringComparison.Ordinal) &&
                string.Equals(x.Name, trimmed, StringComparison.Ordinal));
            if (existsInCache)
            {
                MessageBox.Show(this, T("msg.rename_exists", destPath), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            var destState = await _engine.CheckRemoteItemExistsAsync(destPath, CancellationToken.None);
            if (destState == RemoteFileExistence.Exists)
            {
                MessageBox.Show(this, T("msg.rename_exists", destPath), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (destState == RemoteFileExistence.Unknown)
            {
                MessageBox.Show(this, T("msg.rename_failed", $"改名先の存在確認が確定できませんでした: {destPath}"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            await _engine.RenameAsync(item.FullName, destPath, CancellationToken.None, isDirectory: item.Type == FtpObjectType.Directory);
            EnqueueLog($"Renamed: {item.FullName} -> {destPath}");
            await LoadRemoteDirectoryAsync(_remoteLoadedPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, T("msg.rename_failed", ex.Message), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Error);
            await LoadRemoteDirectoryAsync(_remoteLoadedPath);
        }
        finally
        {
            _isRemoteMutationRunning = false;
            SyncActionMenuStates();
        }
    }

    private List<FtpListItem> GetRemoteChmodTargetItems()
    {
        var result = new List<FtpListItem>();
        if (_checkedRemotePaths.Count > 0)
        {
            foreach (var item in _cachedRemoteItems)
            {
                if (item.Name is not ("." or "..") && _checkedRemotePaths.Contains(item.FullName))
                    result.Add(item);
            }
        }
        if (result.Count > 0) return result;

        foreach (ListViewItem? lvi in _lvRemote.SelectedItems)
        {
            if (lvi != null && lvi.Tag is FtpListItem item)
            {
                result.Add(item);
            }
        }
        return result;
    }

    private async Task ChangeSelectedRemotePermissionsAsync()
    {
        if (!IsRemoteViewBoundToActiveSession() || _isTransferring || _isRecoveryOperationRunning || _isRemoteMutationRunning) return;
        if (!EnsureRemoteWriteAllowedAndConfirm(T("ctx.remote.chmod"), _remoteLoadedPath)) return;
        if (!_engine.SupportsRemoteChmod)
        {
            MessageBox.Show(this, T("chmod.not_supported"), T("chmod.title"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var items = GetRemoteChmodTargetItems();
        if (items.Count == 0) return;

        // P2-04 (v1.2.0): 直接選択・チェック混在のシンボリックリンクは安全のため対象から除外し、除外件数を把握する
        int preSkippedSymlinks = items.Count(x => x.Type == FtpObjectType.Link);
        var actionableItems = items.Where(x => x.Type != FtpObjectType.Link).ToList();
        if (actionableItems.Count == 0)
        {
            MessageBox.Show(this, T("chmod.only_symlinks"), T("chmod.title"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string reqSession = _engine.ActiveSessionId;
        string reloadPath = _remoteLoadedPath;
        int directoryTargetCount = actionableItems.Count(x => x.Type == FtpObjectType.Directory);
        bool hasDirectory = directoryTargetCount > 0;

        // P2-03 (v1.2.1): 単一選択で一覧情報から属性を取得できない場合（MLSD で 0000 が欠落したフォルダ等）のみ、
        // ダイアログ表示前にサーバーへ 1 回だけ個別照会して正確な現在属性（000 等）を取得する。
        RemotePermissions? probedSinglePerms = null;
        if (actionableItems.Count == 1 && !RemotePermissionHelper.TryExtractFromFtpListItem(actionableItems[0], out _))
        {
            probedSinglePerms = await _engine.TryGetLivePermissionsAsync(
                actionableItems[0].FullName,
                actionableItems[0].Type == FtpObjectType.Directory,
                CancellationToken.None);
            if (!IsRemoteViewBoundToActiveSession() || !string.Equals(reqSession, _engine.ActiveSessionId, StringComparison.Ordinal))
            {
                MessageBox.Show(this, T("msg.session_changed_abort"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }

        var initialState = ChmodDialogInputHelper.ResolveInitialDialogState(actionableItems, probedSinglePerms);
        string targetSummary = actionableItems.Count == 1
            ? T("chmod.target_single", actionableItems[0].FullName)
            : T("chmod.target_multi", actionableItems.Count);
        if (preSkippedSymlinks > 0)
        {
            targetSummary += T("chmod.skipped_symlinks_note", preSkippedSymlinks);
        }

        var choice = ShowChmodDialog(targetSummary, initialState, hasDirectory, directoryTargetCount);
        if (choice == null) return;

        if (!IsRemoteViewBoundToActiveSession() || !string.Equals(reqSession, _engine.ActiveSessionId, StringComparison.Ordinal))
        {
            MessageBox.Show(this, T("msg.session_changed_abort"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var targets = items
            .Select(x =>
            {
                bool hasEp = RemotePermissionHelper.TryExtractFromFtpListItem(x, out var ep);
                if (!hasEp && probedSinglePerms.HasValue && actionableItems.Count == 1 &&
                    string.Equals(x.FullName, actionableItems[0].FullName, StringComparison.Ordinal))
                {
                    ep = probedSinglePerms.Value;
                    hasEp = true;
                }
                int? knownSpecial = hasEp ? ep.Special : null;
                int? knownBasic = hasEp ? (ep.Owner * 100 + ep.Group * 10 + ep.Others) : null;
                return new RemoteSelectionTarget(
                    x.FullName,
                    x.Name,
                    x.Type == FtpObjectType.Directory,
                    x.Size,
                    IsSymlink: x.Type == FtpObjectType.Link,
                    KnownSpecialBits: knownSpecial,
                    KnownBasicMode: knownBasic);
            })
            .ToList();

        _isRemoteMutationRunning = true;
        _remoteMutationCts = new CancellationTokenSource();
        _lblStatus.Text = T("chmod.running");
        SyncActionMenuStates();
        try
        {
            var res = await _engine.ChangePermissionsAsync(
                targets,
                choice.Value.Permissions.DecimalOctalMode,
                choice.Value.Recursive,
                choice.Value.ApplyToFiles,
                choice.Value.ApplyToDirectories,
                EnqueueLog,
                _remoteMutationCts.Token,
                applySpecialBits: choice.Value.ApplySpecialBits);

            await LoadRemoteDirectoryAsync(reloadPath);

            string skipNote = res.SkippedSymlinkCount > 0
                ? T("chmod.skipped_symlinks_note", res.SkippedSymlinkCount)
                : "";
            string warnNote = "";
            if (res.Warnings is { Count: > 0 } warnList)
            {
                string warnPreview = string.Join(Environment.NewLine, warnList.Take(4).Select(w => $"  - {w}"));
                if (warnList.Count > 4) warnPreview += Environment.NewLine + T("msg.upload_confirm_more", warnList.Count - 4);
                warnNote = T("chmod.warnings_note", warnList.Count, warnPreview);
            }
            string shownOctal = ChmodDialogInputHelper.FormatEditorText(choice.Value.Permissions, choice.Value.ApplySpecialBits);
            string shownSym = ChmodDialogInputHelper.FormatPreviewSymbolic(choice.Value.Permissions, choice.Value.ApplySpecialBits);

            if (res.IsCanceled)
            {
                string uncertainNote = "";
                if (res.UncertainCount > 0)
                {
                    var uList = res.UncertainPaths ?? new List<string>();
                    string preview = string.Join(Environment.NewLine, uList.Take(5).Select(p => $"  - {p}"));
                    if (uList.Count > 5) preview += Environment.NewLine + T("msg.upload_confirm_more", uList.Count - 5);
                    uncertainNote = T("chmod.uncertain_note", res.UncertainCount, preview);
                }
                string errNote = res.Errors.Count > 0
                    ? Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, res.Errors.Take(4))
                    : "";
                string unscannedNote = res.UnscannedDirectoryCount > 0
                    ? T("chmod.unscanned_dirs_note", res.UnscannedDirectoryCount)
                    : "";
                MessageBox.Show(
                    this,
                    T("chmod.canceled", res.SucceededCount, res.UncertainCount, res.FailedCount, res.UnprocessedCount) + unscannedNote + skipNote + warnNote + uncertainNote + errNote,
                    T("chmod.title"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
            else if (res.FailedCount == 0)
            {
                EnqueueLog($"CHMOD complete: {shownOctal} ({shownSym}) ({res.SucceededCount} item(s), skipped symlinks={res.SkippedSymlinkCount})");
                MessageBox.Show(
                    this,
                    T("chmod.done", shownOctal, shownSym, res.SucceededCount) + skipNote + warnNote,
                    T("chmod.title"),
                    MessageBoxButtons.OK,
                    warnNote.Length > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            }
            else
            {
                string errDetail = string.Join(Environment.NewLine, res.Errors.Take(6));
                if (res.Errors.Count > 6) errDetail += Environment.NewLine + T("msg.upload_confirm_more", res.Errors.Count - 6);
                string msg = (res.SucceededCount > 0
                    ? T("chmod.partial", res.SucceededCount, res.FailedCount, errDetail)
                    : T("chmod.failed", errDetail)) + skipNote + warnNote;
                MessageBox.Show(this, msg, T("chmod.title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (OperationCanceledException)
        {
            var (remConf, remUnsc) = FtpTransferEngine.ComputeCanceledTopTargetCounts(
                targets, choice.Value.Recursive, choice.Value.ApplyToFiles, choice.Value.ApplyToDirectories);
            string unscannedNote = remUnsc > 0 ? T("chmod.unscanned_dirs_note", remUnsc) : "";
            MessageBox.Show(this, T("chmod.canceled", 0, 0, 0, remConf) + unscannedNote, T("chmod.title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            await LoadRemoteDirectoryAsync(reloadPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, T("chmod.failed", ex.Message), T("chmod.title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            await LoadRemoteDirectoryAsync(reloadPath);
        }
        finally
        {
            _remoteMutationCts?.Dispose();
            _remoteMutationCts = null;
            _isRemoteMutationRunning = false;
            _lblStatus.Text = T("status.ready");
            SyncActionMenuStates();
        }
    }

    private (RemotePermissions Permissions, bool ApplySpecialBits, bool Recursive, bool ApplyToFiles, bool ApplyToDirectories)? ShowChmodDialog(
        string targetSummary,
        ChmodDialogInputHelper.ChmodInitialDialogState initialState,
        bool allowRecursive,
        int targetDirectoryCount)
    {
        RemotePermissions initialPerms = initialState.InitialPermissions ?? default;
        string currentPermLabel = initialState.CurrentPermissionsLabel;
        using var form = new Form
        {
            Text = T("chmod.title"),
            AutoScaleMode = AutoScaleMode.Dpi,
            FormBorderStyle = FormBorderStyle.Sizable,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = _theme.BgPanel,
            ForeColor = _theme.TextPrimary,
            Font = Font,
            Padding = new Padding(ScaleDpi(14))
        };
        if (_appIcon != null) form.Icon = _appIcon;
        ApplyResponsiveDialogBounds(form, 560, allowRecursive ? 520 : 440, 380, 320);

        var bodyScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = _theme.BgPanel };
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 8
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int r = 0; r < 8; r++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var lblTarget = new Label
        {
            Text = $"{targetSummary}\n{T("chmod.current", currentPermLabel)}\n[{_engine.ActiveConnectionDisplay}]",
            AutoSize = true,
            MaximumSize = new Size(460, 0),
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 10)
        };

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 4,
            RowCount = 4,
            Margin = new Padding(0, 0, 0, 10)
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 37));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 21));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 21));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 21));
        for (int r = 0; r < 4; r++) grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        Label MakeHdr(string text) => new() { Text = text, AutoSize = true, ForeColor = _theme.TextSecondary, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(4, 3, 4, 4) };
        Label MakeRowLbl(string text) => new() { Text = text, AutoSize = true, ForeColor = _theme.TextPrimary, Margin = new Padding(4, 5, 8, 4) };
        CheckBox MakePermChk(bool init) => new() { AutoSize = true, Checked = init, ForeColor = _theme.TextPrimary, Margin = new Padding(8, 3, 4, 3) };

        grid.Controls.Add(MakeHdr(""), 0, 0);
        grid.Controls.Add(MakeHdr(T("chmod.read")), 1, 0);
        grid.Controls.Add(MakeHdr(T("chmod.write")), 2, 0);
        grid.Controls.Add(MakeHdr(T("chmod.exec")), 3, 0);

        var chkOR = MakePermChk(initialPerms.OwnerRead);
        var chkOW = MakePermChk(initialPerms.OwnerWrite);
        var chkOX = MakePermChk(initialPerms.OwnerExecute);
        var chkGR = MakePermChk(initialPerms.GroupRead);
        var chkGW = MakePermChk(initialPerms.GroupWrite);
        var chkGX = MakePermChk(initialPerms.GroupExecute);
        var chkTR = MakePermChk(initialPerms.OthersRead);
        var chkTW = MakePermChk(initialPerms.OthersWrite);
        var chkTX = MakePermChk(initialPerms.OthersExecute);

        grid.Controls.Add(MakeRowLbl(T("chmod.owner")), 0, 1);
        grid.Controls.Add(chkOR, 1, 1);
        grid.Controls.Add(chkOW, 2, 1);
        grid.Controls.Add(chkOX, 3, 1);

        grid.Controls.Add(MakeRowLbl(T("chmod.group")), 0, 2);
        grid.Controls.Add(chkGR, 1, 2);
        grid.Controls.Add(chkGW, 2, 2);
        grid.Controls.Add(chkGX, 3, 2);

        grid.Controls.Add(MakeRowLbl(T("chmod.others")), 0, 3);
        grid.Controls.Add(chkTR, 1, 3);
        grid.Controls.Add(chkTW, 2, 3);
        grid.Controls.Add(chkTX, 3, 3);

        // P2-05 (v1.2.0): 特殊権限 (SetUID / SetGID / Sticky) は既定で対象ごとの既存値を保持し、明示チェック時または 4 桁入力時のみ変更する
        var chkChangeSpecial = new CheckBox
        {
            Text = T("chmod.change_special"),
            AutoSize = true,
            Checked = false,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 4)
        };
        var specialRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(16, 0, 0, 8)
        };
        var chkSuid = new CheckBox { Text = T("chmod.setuid"), AutoSize = true, Checked = initialPerms.SetUid, Enabled = false, ForeColor = _theme.TextPrimary };
        var chkSgid = new CheckBox { Text = T("chmod.setgid"), AutoSize = true, Checked = initialPerms.SetGid, Enabled = false, ForeColor = _theme.TextPrimary };
        var chkSticky = new CheckBox { Text = T("chmod.sticky"), AutoSize = true, Checked = initialPerms.StickyBit, Enabled = false, ForeColor = _theme.TextPrimary };
        specialRow.Controls.AddRange(new Control[] { chkSuid, chkSgid, chkSticky });

        var numRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 0, 0, 8)
        };
        var lblNum = new Label { Text = T("chmod.numeric_label"), AutoSize = true, ForeColor = _theme.TextPrimary, Margin = new Padding(0, 5, 8, 0) };
        // P1-01 (v1.2.0): 「特殊権限も変更する」がオフの間は必ず 3 桁 (BasicOctalText) のみを表示し、
        // 既存の特殊権限は上部の「現在の属性」欄でのみ表示して、意図しない 4 桁上書きを確実に防止する。
        var txtMode = new TextBox
        {
            Text = initialState.InitialEditorText,
            MaxLength = 4,
            Width = 72,
            BackColor = _theme.BgInput,
            ForeColor = _theme.TextPrimary,
            Font = new Font("Consolas", 10f, FontStyle.Bold),
            Margin = new Padding(0, 1, 10, 0)
        };
        var lblSym = new Label
        {
            Text = initialState.InitialPermissions.HasValue
                ? ChmodDialogInputHelper.FormatPreviewSymbolic(initialState.InitialPermissions.Value, changeSpecialBits: false)
                : "---",
            AutoSize = true,
            ForeColor = _theme.AccentPrimary,
            Font = new Font("Consolas", 10f, FontStyle.Bold),
            Margin = new Padding(0, 5, 0, 0)
        };
        numRow.Controls.Add(lblNum);
        numRow.Controls.Add(txtMode);
        numRow.Controls.Add(lblSym);

        var presetRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 0, 0, 10)
        };
        presetRow.Controls.Add(new Label { Text = T("chmod.presets_label"), AutoSize = true, ForeColor = _theme.TextSecondary, Margin = new Padding(0, 5, 6, 0) });

        bool syncing = false;
        void ApplyPermsToControls(RemotePermissions p, bool updateText, bool updateSpecialChecks)
        {
            syncing = true;
            try
            {
                chkOR.Checked = p.OwnerRead; chkOW.Checked = p.OwnerWrite; chkOX.Checked = p.OwnerExecute;
                chkGR.Checked = p.GroupRead; chkGW.Checked = p.GroupWrite; chkGX.Checked = p.GroupExecute;
                chkTR.Checked = p.OthersRead; chkTW.Checked = p.OthersWrite; chkTX.Checked = p.OthersExecute;
                if (updateSpecialChecks)
                {
                    chkSuid.Checked = p.SetUid;
                    chkSgid.Checked = p.SetGid;
                    chkSticky.Checked = p.StickyBit;
                }
                bool changeSpecial = chkChangeSpecial.Checked;
                int previewSpecial = (chkSuid.Checked ? 4 : 0) | (chkSgid.Checked ? 2 : 0) | (chkSticky.Checked ? 1 : 0);
                var previewPerms = new RemotePermissions(p.Owner, p.Group, p.Others, previewSpecial);
                if (updateText)
                {
                    txtMode.Text = ChmodDialogInputHelper.FormatEditorText(previewPerms, changeSpecial);
                }
                lblSym.Text = ChmodDialogInputHelper.FormatPreviewSymbolic(previewPerms, changeSpecial);
            }
            finally { syncing = false; }
        }

        void SyncFromCheckboxes()
        {
            if (syncing) return;
            var p = RemotePermissions.FromFlags(
                chkOR.Checked, chkOW.Checked, chkOX.Checked,
                chkGR.Checked, chkGW.Checked, chkGX.Checked,
                chkTR.Checked, chkTW.Checked, chkTX.Checked,
                chkSuid.Checked, chkSgid.Checked, chkSticky.Checked);
            ApplyPermsToControls(p, updateText: true, updateSpecialChecks: false);
        }

        chkChangeSpecial.CheckedChanged += (_, _) =>
        {
            bool en = chkChangeSpecial.Checked;
            chkSuid.Enabled = en;
            chkSgid.Enabled = en;
            chkSticky.Enabled = en;
            if (!syncing) SyncFromCheckboxes();
        };
        foreach (var c in new[] { chkOR, chkOW, chkOX, chkGR, chkGW, chkGX, chkTR, chkTW, chkTX, chkSuid, chkSgid, chkSticky })
        {
            c.CheckedChanged += (_, _) => SyncFromCheckboxes();
        }
        txtMode.TextChanged += (_, _) =>
        {
            if (syncing) return;
            if (RemotePermissionHelper.TryParseOctalMode(txtMode.Text, out var parsed, out bool hasExplicitSpecial))
            {
                if (hasExplicitSpecial && !chkChangeSpecial.Checked)
                {
                    syncing = true;
                    chkChangeSpecial.Checked = true;
                    chkSuid.Enabled = true;
                    chkSgid.Enabled = true;
                    chkSticky.Enabled = true;
                    syncing = false;
                }
                ApplyPermsToControls(parsed, updateText: false, updateSpecialChecks: hasExplicitSpecial);
            }
            else
            {
                lblSym.Text = "---";
            }
        };

        foreach (string preset in new[] { "755", "644", "600", "700" })
        {
            var pBtn = CreateButton(preset, padH: 8);
            ThemeManager.StyleButton(pBtn, _theme);
            string captured = preset;
            pBtn.Click += (_, _) =>
            {
                if (RemotePermissionHelper.TryParseOctalMode(captured, out var p))
                    ApplyPermsToControls(p, updateText: true, updateSpecialChecks: false);
            };
            presetRow.Controls.Add(pBtn);
        }

        var chkRecursive = new CheckBox
        {
            Text = T("chmod.recursive"),
            AutoSize = true,
            Checked = false,
            Enabled = allowRecursive,
            Visible = allowRecursive,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 4)
        };

        var scopeRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Visible = allowRecursive,
            Margin = new Padding(16, 0, 0, 10)
        };
        var radAll = new RadioButton { Text = T("chmod.scope_all"), AutoSize = true, Checked = true, Enabled = false, ForeColor = _theme.TextPrimary };
        var radFiles = new RadioButton { Text = T("chmod.scope_files"), AutoSize = true, Enabled = false, ForeColor = _theme.TextPrimary };
        var radDirs = new RadioButton { Text = T("chmod.scope_dirs"), AutoSize = true, Enabled = false, ForeColor = _theme.TextPrimary };
        scopeRow.Controls.AddRange(new Control[] { radAll, radFiles, radDirs });
        chkRecursive.CheckedChanged += (_, _) =>
        {
            bool en = chkRecursive.Checked;
            radAll.Enabled = en;
            radFiles.Enabled = en;
            radDirs.Enabled = en;
        };

        RemotePermissions confirmedPerms = initialPerms;
        bool confirmedApplySpecial = false;
        var btnPanel = CreateDialogButtonPanel(new Padding(0, ScaleDpi(10), 0, ScaleDpi(2)), _theme.BgPanel);
        var ok = CreateDialogButton(T("common.ok"), bold: true, padH: 14);
        ok.Click += (_, _) =>
        {
            if (!ChmodDialogInputHelper.TryConfirmSelection(
                    txtMode.Text,
                    chkChangeSpecial.Checked,
                    chkSuid.Checked,
                    chkSgid.Checked,
                    chkSticky.Checked,
                    out var finalPerms,
                    out bool applySpecial,
                    out var confirmErr))
            {
                string errKey = confirmErr == ChmodConfirmError.SpecialBitsConflict
                    ? "chmod.special_conflict"
                    : "chmod.invalid_mode";
                MessageBox.Show(form, T(errKey), T("chmod.title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                txtMode.Focus();
                return;
            }
            bool recNow = allowRecursive && chkRecursive.Checked;
            bool applyDirsNow = !recNow || radAll.Checked || radDirs.Checked;
            if (ChmodDialogInputHelper.RemovesAllDirectorySearchBits(finalPerms, targetDirectoryCount > 0, recNow, applyDirsNow))
            {
                string modeLabel = ChmodDialogInputHelper.FormatEditorText(finalPerms, applySpecial);
                var warnDr = MessageBox.Show(
                    form,
                    T("chmod.confirm_remove_dir_exec_body", modeLabel, targetDirectoryCount),
                    T("chmod.confirm_remove_dir_exec_title"),
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (warnDr != DialogResult.Yes) return;
            }
            confirmedApplySpecial = applySpecial;
            confirmedPerms = finalPerms;
            form.DialogResult = DialogResult.OK;
            form.Close();
        };
        var cancel = CreateButton(T("common.cancel"), padH: 12);
        cancel.DialogResult = DialogResult.Cancel;
        ThemeManager.StyleButton(ok, _theme, _theme.AccentPrimary);
        ThemeManager.StyleButton(cancel, _theme);
        btnPanel.Controls.Add(cancel);
        btnPanel.Controls.Add(ok);

        root.Controls.Add(lblTarget, 0, 0);
        root.Controls.Add(grid, 0, 1);
        root.Controls.Add(chkChangeSpecial, 0, 2);
        root.Controls.Add(specialRow, 0, 3);
        root.Controls.Add(numRow, 0, 4);
        root.Controls.Add(presetRow, 0, 5);
        root.Controls.Add(chkRecursive, 0, 6);
        root.Controls.Add(scopeRow, 0, 7);
        bodyScroll.Controls.Add(root);

        form.Controls.Add(bodyScroll);
        form.Controls.Add(btnPanel);
        AttachDialogWrapTracking(form, bodyScroll, lblTarget, chkChangeSpecial, chkRecursive);
        form.AcceptButton = ok;
        form.CancelButton = cancel;

        if (form.ShowDialog(this) != DialogResult.OK) return null;
        bool recursive = allowRecursive && chkRecursive.Checked;
        bool applyFiles = !recursive || radAll.Checked || radFiles.Checked;
        bool applyDirs = !recursive || radAll.Checked || radDirs.Checked;
        return (confirmedPerms, confirmedApplySpecial, recursive, applyFiles, applyDirs);
    }

    private async Task DeleteSelectedRemoteItemAsync()
    {
        if (!IsRemoteViewBoundToActiveSession() || _isTransferring || _isRecoveryOperationRunning || _isRemoteMutationRunning || _lvRemote.SelectedItems.Count == 0) return;
        if (_lvRemote.SelectedItems[0].Tag is not FtpListItem item) return;

        if (!EnsureRemoteWriteAllowedAndConfirm(T("ctx.remote.delete"), item.FullName)) return;
        string reqSession = _engine.ActiveSessionId;
        string reloadPath = _remoteLoadedPath;
        bool isDir = item.Type == FtpObjectType.Directory;
        var dr = MessageBox.Show(
            this,
            (isDir ? T("msg.delete_confirm_dir", item.FullName) : T("msg.delete_confirm_file", item.FullName)) + $"\n\n[{_engine.ActiveConnectionDisplay}]",
            T("msg.delete_confirm_title"),
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);

        if (dr != DialogResult.Yes) return;
        if (!IsRemoteViewBoundToActiveSession() || !string.Equals(reqSession, _engine.ActiveSessionId, StringComparison.Ordinal))
        {
            MessageBox.Show(this, T("msg.session_changed_abort"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _isRemoteMutationRunning = true;
        SyncActionMenuStates();
        try
        {
            await _engine.DeleteItemAsync(item.FullName, isDir, CancellationToken.None);
            EnqueueLog($"Deleted: {item.FullName}");
            await LoadRemoteDirectoryAsync(reloadPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, T("msg.delete_failed", ex.Message), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Error);
            await LoadRemoteDirectoryAsync(reloadPath);
        }
        finally
        {
            _isRemoteMutationRunning = false;
            SyncActionMenuStates();
        }
    }

    private string? ShowInputDialog(string title, string prompt, string defaultValue = "")
    {
        using var form = new Form
        {
            Text = title,
            AutoScaleMode = AutoScaleMode.Dpi,
            FormBorderStyle = FormBorderStyle.Sizable,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = _theme.BgPanel,
            ForeColor = _theme.TextPrimary,
            Font = Font,
            Padding = new Padding(ScaleDpi(14))
        };
        if (_appIcon != null) form.Icon = _appIcon;
        ApplyResponsiveDialogBounds(form, 500, 230, 340, 190);

        var bodyScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = _theme.BgPanel };
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int r = 0; r < 2; r++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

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

        var btnPanel = CreateDialogButtonPanel(new Padding(0, ScaleDpi(10), 0, ScaleDpi(2)), _theme.BgPanel);
        var ok = CreateDialogButton(T("common.ok"), bold: true, padH: 14);
        ok.DialogResult = DialogResult.OK;
        var cancel = CreateDialogButton(T("common.cancel"), padH: 12);
        cancel.DialogResult = DialogResult.Cancel;
        ThemeManager.StyleButton(ok, _theme, _theme.AccentPrimary);
        ThemeManager.StyleButton(cancel, _theme);

        btnPanel.Controls.Add(cancel);
        btnPanel.Controls.Add(ok);

        root.Controls.Add(lbl, 0, 0);
        root.Controls.Add(txt, 0, 1);
        bodyScroll.Controls.Add(root);

        form.Controls.Add(bodyScroll);
        form.Controls.Add(btnPanel);
        AttachDialogWrapTracking(form, bodyScroll, lbl);
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        return form.ShowDialog(this) == DialogResult.OK ? txt.Text : null;
    }

    // --- 進捗・状態更新 ---
    private void UpdateFailedList(List<FailedTransferItem> failures)
    {
        string siteKey = _engine.ActiveSiteKey;
        if (!string.IsNullOrEmpty(siteKey))
        {
            if (failures.Count > 0) _failedItemsBySite[siteKey] = new List<FailedTransferItem>(failures);
            else _failedItemsBySite.Remove(siteKey);
        }
        RenderFailedList(failures);
    }

    private void RenderFailedList(List<FailedTransferItem> failures)
    {
        _failedItems = failures;
        var items = failures.Select(f =>
        {
            string dirTag = (f.Job.IsUpload ? "UP" : "DL") + (f.Job.Kind == TransferJobKind.DirectoryScan ? "-DIR" : (f.Job.Kind == TransferJobKind.UnsupportedRemoteEntry ? "-UNSUP" : (f.Job.Kind == TransferJobKind.UploadConflict ? "-CONFLICT" : "")));
            string cleanErr = LogSanitizer.Sanitize(f.ErrorMessage);
            var lvi = new ListViewItem(dirTag)
            {
                Tag = f,
                ToolTipText = $"[{dirTag}] {f.FailedAt:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}{f.Job.RemotePath}{Environment.NewLine}{cleanErr}"
            };
            lvi.SubItems.Add(f.Job.RemotePath);
            lvi.SubItems.Add(cleanErr);
            lvi.SubItems.Add(f.FailedAt.ToString("HH:mm:ss"));
            return lvi;
        }).ToArray();

        _lvFailed.BeginUpdate();
        _lvFailed.Items.Clear();
        if (items.Length > 0) _lvFailed.Items.AddRange(items);
        _lvFailed.EndUpdate();

        _tabFailed.Text = T("tab.failed", failures.Count);
        AdjustFailedListColumns();
        UpdateFailedAlertBadgeUi();
        SyncActionMenuStates();
    }

    private void AdjustFailedListColumns(bool forceAutoFit = false)
    {
        if (_lvFailed == null || _lvFailed.IsDisposed || !_lvFailed.IsHandleCreated || _lvFailed.Columns.Count < 4) return;
        if (_isAdjustingColumns) return;
        if (!forceAutoFit && _failedColumnsManuallyResized) return;
        int clientW = _lvFailed.ClientSize.Width;
        if (clientW < 120) return;

        _isAdjustingColumns = true;
        try
        {
            float dpiScale = Math.Max(1.0f, _lvFailed.DeviceDpi / 96.0f);
            int padCell = (int)Math.Ceiling(20 * dpiScale);
            int padHeader = (int)Math.Ceiling(24 * dpiScale);

            int Measure(string text)
            {
                if (string.IsNullOrEmpty(text)) return 0;
                return TextRenderer.MeasureText(text, _lvFailed.Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
            }

            int mDir = Measure(_lvFailed.Columns[0].Text) + padHeader;
            int mPath = Measure(_lvFailed.Columns[1].Text) + padHeader;
            int mErr = Measure(_lvFailed.Columns[2].Text) + padHeader;
            int mTime = Math.Max(Measure(_lvFailed.Columns[3].Text) + padHeader, Measure("00:00:00") + padCell);

            int limit = Math.Min(_lvFailed.Items.Count, 500);
            for (int i = 0; i < limit; i++)
            {
                var item = _lvFailed.Items[i];
                if (item == null) continue;
                int wd = Measure(item.Text) + padCell;
                if (wd > mDir) mDir = wd;
                if (item.SubItems.Count > 1)
                {
                    int wp = Measure(item.SubItems[1].Text) + padCell;
                    if (wp > mPath) mPath = wp;
                }
                if (item.SubItems.Count > 2)
                {
                    int we = Measure(item.SubItems[2].Text) + padCell;
                    if (we > mErr) mErr = we;
                }
                if (item.SubItems.Count > 3)
                {
                    int wt = Measure(item.SubItems[3].Text) + padCell;
                    if (wt > mTime) mTime = wt;
                }
            }

            var (wDir, wPath, wErr, wTime) = ServerProtectionHelper.ComputeFailedListColumnWidths(
                clientW, mDir, mPath, mErr, mTime, dpiScale);

            _lvFailed.BeginUpdate();
            try
            {
                _lvFailed.Columns[0].Width = wDir;
                _lvFailed.Columns[1].Width = wPath;
                _lvFailed.Columns[2].Width = wErr;
                _lvFailed.Columns[3].Width = wTime;
            }
            finally
            {
                _lvFailed.EndUpdate();
            }
            _lastFailedClientWidth = _lvFailed.ClientSize.Width;
        }
        finally
        {
            _isAdjustingColumns = false;
        }
    }

    private void ShowSelectedFailedItemDetailDialog()
    {
        if (_lvFailed.SelectedItems.Count == 0 || _lvFailed.SelectedItems[0].Tag is not FailedTransferItem f) return;
        string cleanErr = LogSanitizer.Sanitize(f.ErrorMessage);
        string detailText = $"Direction : {(f.Job.IsUpload ? "UP" : "DL")} ({f.Job.Kind}){Environment.NewLine}" +
                            $"Time      : {f.FailedAt:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}" +
                            $"Local     : {f.Job.LocalPath}{Environment.NewLine}" +
                            $"Remote    : {f.Job.RemotePath}{Environment.NewLine}{Environment.NewLine}" +
                            $"Error:{Environment.NewLine}{cleanErr}";
        using var dlg = new Form
        {
            Text = T("fail.detail_title"),
            AutoScaleMode = AutoScaleMode.Dpi,
            ClientSize = new Size(ScaleDpi(660), ScaleDpi(340)),
            MinimumSize = new Size(ScaleDpi(480), ScaleDpi(260)),
            FormBorderStyle = FormBorderStyle.Sizable,
            StartPosition = FormStartPosition.CenterParent,
            BackColor = _theme.BgPanel,
            ForeColor = _theme.TextPrimary,
            Font = Font,
            Padding = new Padding(ScaleDpi(12))
        };
        if (_appIcon != null) dlg.Icon = _appIcon;
        ApplyResponsiveDialogBounds(dlg, 660, 340, 400, 240);
        var txt = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = true,
            Text = detailText,
            BackColor = _theme.BgInput,
            ForeColor = _theme.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle
        };
        var bar = CreateDialogButtonPanel(new Padding(0, ScaleDpi(10), 0, ScaleDpi(2)), _theme.BgPanel);
        var btnClose = CreateDialogButton(T("common.close"), padH: 16); btnClose.DialogResult = DialogResult.OK; ThemeManager.StyleButton(btnClose, _theme);
        var btnCopy = CreateDialogButton(T("fail.copy_btn"), padH: 16); ThemeManager.StyleButton(btnCopy, _theme, _theme.AccentPrimary);
        btnCopy.Click += (_, _) => { try { Clipboard.SetText(detailText); _lblStatus.Text = T("fail.copied_status"); } catch { } };
        bar.Controls.Add(btnClose); bar.Controls.Add(btnCopy);
        dlg.Controls.Add(txt); dlg.Controls.Add(bar); dlg.CancelButton = btnClose;
        dlg.ShowDialog(this);
    }

    private void SetTransferUiState(bool running, bool scanning, bool previewScanning = false)
    {
        _isTransferring = running;
        _isScanning = scanning;
        _isPreviewScanning = running && scanning && previewScanning;
        _isBackingUp = false;
        _isProgressDisplayActive = running;
        Volatile.Write(ref _backupChecked, 0);
        Volatile.Write(ref _backupSaved, 0);
        Volatile.Write(ref _backupTotal, 0);
        Volatile.Write(ref _backupCurrentPath, "");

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
        SyncActionMenuStates();
    }

    internal TimeSpan MaxObservedUiLogFlushLag => _logQueue.MaxObservedLag;

    /// <summary>v2.7.41 (R7 / T24): バッチ単位で UI ログ滞留時間計測を初期化する。</summary>
    internal void BeginTransferUiLogLagTracking() => _logQueue.ResetBatch();

    /// <summary>v2.7.41 (R7 / T24): 未表示キューに残っている最古ログを含め最大 UI 滞留時間を取得する（未計測時は null）。</summary>
    internal TimeSpan? CaptureTransferUiLogMaxFlushLag() => _logQueue.CaptureMaxFlushLag();

    private void EnqueueLog(string message)
        => _logQueue.Enqueue($"[{DateTime.Now:HH:mm:ss}] {LogSanitizer.Sanitize(message)}");

    private void UpdateScanCounters(int foundCount, string currentDir)
    {
        Volatile.Write(ref _scanFoundCount, foundCount);
        Volatile.Write(ref _scanCurrentDir, currentDir);
    }

    private void UpdateBackupCounters(int checkedCount, int savedCount, int totalCount, string currentPath)
    {
        _isScanning = false;
        _isBackingUp = true;
        Volatile.Write(ref _backupChecked, checkedCount);
        Volatile.Write(ref _backupSaved, savedCount);
        Volatile.Write(ref _backupTotal, totalCount);
        Volatile.Write(ref _backupCurrentPath, currentPath ?? "");
    }

    private void UpdateProgressCounters(int completed, int skipped, int failed, int total, long bytes)
    {
        _isScanning = false;
        _isBackingUp = false;
        Volatile.Write(ref _progCompleted, completed);
        Volatile.Write(ref _progSkipped, skipped);
        Volatile.Write(ref _progFailed, failed);
        Volatile.Write(ref _progTotal, total);
        Interlocked.Exchange(ref _progBytes, bytes);
    }

    private void FlushAllPendingLogsNow()
    {
        if (_logQueue.IsEmpty) return;
        var sb = new StringBuilder();
        _logQueue.Drain(maxItems: 0, line => sb.AppendLine(line));
        if (sb.Length == 0) return;
        if (_txtLog.TextLength > 60000) _txtLog.Clear();
        _txtLog.AppendText(sb.ToString());
    }

    private void FlushUiUpdates()
    {
        if (!_logQueue.IsEmpty)
        {
            var sb = new StringBuilder();
            _logQueue.Drain(maxItems: 500, line => sb.AppendLine(line));
            if (_txtLog.TextLength > 60000) _txtLog.Clear();
            _txtLog.AppendText(sb.ToString());
        }

        if (_isScanning)
        {
            int found = Volatile.Read(ref _scanFoundCount);
            string dir = Volatile.Read(ref _scanCurrentDir);
            _lblStatus.Text = _isPreviewScanning
                ? T("status.preview_scanning", found, dir)
                : T("status.scanning", found, dir);
            return;
        }

        if (_progressBar.Style == ProgressBarStyle.Marquee)
        {
            _progressBar.Style = ProgressBarStyle.Continuous;
        }

        if (!_isTransferring || !_isProgressDisplayActive) return;

        if (_isBackingUp)
        {
            int bTotal = Volatile.Read(ref _backupTotal);
            int bChecked = Volatile.Read(ref _backupChecked);
            int bSaved = Volatile.Read(ref _backupSaved);
            string bPath = Volatile.Read(ref _backupCurrentPath);
            if (bTotal > 0)
            {
                if (_progressBar.Value > bTotal) _progressBar.Value = 0;
                _progressBar.Maximum = bTotal;
                _progressBar.Value = Math.Clamp(bChecked, _progressBar.Minimum, bTotal);
            }
            _lblStatus.Text = T("status.backing_up", bChecked, bTotal, bSaved, bPath);
            return;
        }

        int total = Volatile.Read(ref _progTotal);
        if (total <= 0)
        {
            int doneDisc = Volatile.Read(ref _progCompleted);
            int skipDisc = Volatile.Read(ref _progSkipped);
            int failDisc = Volatile.Read(ref _progFailed);
            long bytesDisc = Interlocked.Read(ref _progBytes);
            if (doneDisc > 0 || skipDisc > 0 || failDisc > 0 || bytesDisc > 0)
            {
                if (_progressBar.Style != ProgressBarStyle.Marquee) _progressBar.Style = ProgressBarStyle.Marquee;
                double secDisc = Math.Max(0.1, _transferWatch.Elapsed.TotalSeconds);
                string speedDisc = _transferWatch.IsRunning ? T("status.speed", FormatBytes((long)(bytesDisc / secDisc))) : "";
                string tagDisc = ServerProtectionHelper.FormatCompactSessionTag(_engine.ActiveServerContext, T);
                string pfxDisc = string.IsNullOrEmpty(tagDisc) ? "" : tagDisc + " ";
                _lblStatus.Text = pfxDisc + T("status.pipeline_discovering_progress", doneDisc, skipDisc, failDisc, FormatBytes(bytesDisc), speedDisc);
            }
        }
        else if (total > 0)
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
            string speed = _transferWatch.IsRunning ? T("status.speed", FormatBytes((long)(bytes / sec))) : "";
            string progTag = ServerProtectionHelper.FormatCompactSessionTag(_engine.ActiveServerContext, T);
            string progPrefix = string.IsNullOrEmpty(progTag) ? "" : progTag + " ";
            _lblStatus.Text = progPrefix + T("status.progress", processed, total, done, skip, fail, FormatBytes(bytes), speed);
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

    // --- ブックマーク操作（前方一致検索対応） ---
    private void FocusBookmarkSearch()
    {
        _txtBookmarkSearch.Focus();
        _txtBookmarkSearch.SelectAll();
    }

    private void LoadBookmarks()
    {
        _bookmarks = BookmarkManager.Load();
        RefreshBookmarkCombo();
    }

    private void RefreshBookmarkCombo(string? selectName = null)
    {
        string query = _txtBookmarkSearch.Text.Trim();
        var filtered = BookmarkManager.FilterByPrefix(_bookmarks, query);

        if (!string.IsNullOrEmpty(selectName) &&
            !filtered.Any(b => b.Name.Equals(selectName, StringComparison.OrdinalIgnoreCase)))
        {
            _suppressBookmarkEvents = true;
            try
            {
                _txtBookmarkSearch.Clear();
            }
            finally
            {
                _suppressBookmarkEvents = false;
            }
            query = "";
            filtered = BookmarkManager.FilterByPrefix(_bookmarks, "");
        }

        string? previouslySelectedName = (_cmbBookmarks.SelectedItem as FtpBookmark)?.Name;
        string currentTypedText = _cmbBookmarks.Text;

        _suppressBookmarkEvents = true;
        _cmbBookmarks.BeginUpdate();
        try
        {
            _cmbBookmarks.Items.Clear();
            if (filtered.Count > 0)
            {
                _cmbBookmarks.Items.AddRange(filtered.Cast<object>().ToArray());
            }

            if (!string.IsNullOrEmpty(selectName))
            {
                int idx = filtered.FindIndex(b => b.Name.Equals(selectName, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) _cmbBookmarks.SelectedIndex = idx;
            }
            else if (!string.IsNullOrEmpty(previouslySelectedName))
            {
                int idx = filtered.FindIndex(b => b.Name.Equals(previouslySelectedName, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    _cmbBookmarks.SelectedIndex = idx;
                }
                else
                {
                    _cmbBookmarks.SelectedIndex = -1;
                    _cmbBookmarks.Text = "";
                }
            }
            else if (string.IsNullOrEmpty(query))
            {
                _cmbBookmarks.Text = currentTypedText;
            }
            else
            {
                _cmbBookmarks.SelectedIndex = -1;
                _cmbBookmarks.Text = "";
            }
        }
        finally
        {
            _cmbBookmarks.EndUpdate();
            _suppressBookmarkEvents = false;
        }

        AdjustBookmarkDropDownWidth(filtered);
        UpdateBookmarkCountIndicator(filtered.Count, query.Length > 0);

        if (!string.IsNullOrEmpty(selectName) && _cmbBookmarks.SelectedItem is FtpBookmark)
        {
            ApplySelectedBookmark();
        }
    }

    private void AdjustBookmarkDropDownWidth(IReadOnlyList<FtpBookmark> items)
    {
        try
        {
            int maxWidth = _cmbBookmarks.Width;
            foreach (var b in items)
            {
                int w = TextRenderer.MeasureText(b.ToString(), _cmbBookmarks.Font).Width + SystemInformation.VerticalScrollBarWidth + 16;
                if (w > maxWidth) maxWidth = w;
            }
            _cmbBookmarks.DropDownWidth = Math.Clamp(maxWidth, _cmbBookmarks.Width, 520);
        }
        catch { }
    }

    private void UpdateBookmarkCountIndicator(int shownCount, bool isFiltering)
    {
        int totalCount = _bookmarks.Count;
        if (totalCount == 0)
        {
            _lblBookmarkCount.Text = "";
            return;
        }

        if (isFiltering)
        {
            _lblBookmarkCount.Text = T("bm.count_filtered", shownCount, totalCount);
            _lblBookmarkCount.ForeColor = shownCount == 0 ? _theme.AccentDanger : _theme.AccentPrimary;
        }
        else
        {
            _lblBookmarkCount.Text = T("bm.count", totalCount);
            _lblBookmarkCount.ForeColor = _theme.TextSecondary;
        }
    }

    private void SelectBestMatchingBookmarkFromSearch()
    {
        if (_cmbBookmarks.Items.Count == 0)
        {
            EnqueueLog($"[Bookmark Search] No prefix match: {_txtBookmarkSearch.Text.Trim()}");
            return;
        }

        string query = _txtBookmarkSearch.Text.Trim();
        int targetIdx = 0;
        for (int i = 0; i < _cmbBookmarks.Items.Count; i++)
        {
            if (_cmbBookmarks.Items[i] is FtpBookmark b &&
                b.ToString().Equals(query, StringComparison.OrdinalIgnoreCase))
            {
                targetIdx = i;
                break;
            }
        }

        _suppressBookmarkEvents = true;
        try
        {
            _cmbBookmarks.SelectedIndex = targetIdx;
        }
        finally
        {
            _suppressBookmarkEvents = false;
        }

        ApplySelectedBookmark();
        if (_cmbBookmarks.SelectedItem is FtpBookmark selected)
        {
            EnqueueLog($"Bookmark selected: {selected.Name}");
        }
    }

    private void SelectBookmarkByTypedText()
    {
        string typed = _cmbBookmarks.Text.Trim();
        if (string.IsNullOrEmpty(typed)) return;

        int exactIdx = -1;
        int prefixIdx = -1;
        for (int i = 0; i < _cmbBookmarks.Items.Count; i++)
        {
            if (_cmbBookmarks.Items[i] is not FtpBookmark b) continue;
            string disp = b.ToString();
            if (disp.Equals(typed, StringComparison.OrdinalIgnoreCase))
            {
                exactIdx = i;
                break;
            }
            if (prefixIdx < 0 && (disp.StartsWith(typed, StringComparison.OrdinalIgnoreCase) ||
                b.Host.StartsWith(typed, StringComparison.OrdinalIgnoreCase)))
            {
                prefixIdx = i;
            }
        }

        int chosen = exactIdx >= 0 ? exactIdx : prefixIdx;
        if (chosen >= 0)
        {
            _suppressBookmarkEvents = true;
            try
            {
                _cmbBookmarks.SelectedIndex = chosen;
            }
            finally
            {
                _suppressBookmarkEvents = false;
            }
            ApplySelectedBookmark();
        }
    }

    private void ApplySelectedBookmark()
    {
        if (_isTransferring || _engine.IsConfigured) return;
        if (_cmbBookmarks.SelectedItem is not FtpBookmark b) return;
        _suppressEncryptionPortHint = true;
        try
        {
            _txtHost.Text = b.Host;
            var uiEncryption = BookmarkManager.ResolveEffectiveUiEncryption(b);
            _cmbEncryption.SelectedIndex = Math.Clamp((int)uiEncryption, 0, Math.Max(0, _cmbEncryption.Items.Count - 1));
            _numPort.Value = Math.Clamp(b.Port, (int)_numPort.Minimum, (int)_numPort.Maximum);
            _txtUser.Text = b.User;
            _txtPass.Text = b.Password;
            _chkAllowInvalidCert.Checked = b.AllowInvalidCert;
            _txtSftpKeyPath.Text = b.SftpPrivateKeyPath ?? "";
            _suppressExplicitAdvancedEvents = true;
            try
            {
                string loadedDavBase = string.IsNullOrWhiteSpace(b.WebDavBasePath) ? "/" : b.WebDavBasePath;
                _txtWebDavBasePath.Text = loadedDavBase;
                _txtS3Bucket.Text = b.S3Bucket ?? "";
                _cmbS3Region.Text = string.IsNullOrWhiteSpace(b.S3Region) ? "ap-northeast-1" : b.S3Region;
                _chkS3ForcePathStyle.Checked = b.S3ForcePathStyle;
                _chkS3UseHttp.Checked = b.S3UseHttp;
                _connExplicitState.ApplyLoadedBookmark(b);
            }
            finally { _suppressExplicitAdvancedEvents = false; }
            _txtS3SessionToken.Text = b.S3SessionToken;
            UpdateProtocolOptionsUiState(updateDefaultPort: false);
            _chkEnableFilter.Checked = b.EnableFolderFilter;
            _txtFilterFolder.Text = b.FilterFolder;
            SyncWorkersMaxForProtocol(b.Encryption);
            _suppressWorkersWarn = true;
            try
            {
                _numWorkers.Value = Math.Clamp(b.Workers, (int)_numWorkers.Minimum, (int)_numWorkers.Maximum);
                _lastConfirmedWorkers = (int)_numWorkers.Value;
            }
            finally { _suppressWorkersWarn = false; }
            if (!string.IsNullOrWhiteSpace(b.LocalDir) && Directory.Exists(b.LocalDir))
            {
                string targetLocal = Path.GetFullPath(b.LocalDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string curLocal = string.IsNullOrWhiteSpace(_currentLocalPath)
                    ? ""
                    : Path.GetFullPath(_currentLocalPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!string.Equals(targetLocal, curLocal, StringComparison.OrdinalIgnoreCase))
                {
                    LoadLocalDirectory(b.LocalDir);
                }
            }
            _txtRemotePath.Text = string.IsNullOrWhiteSpace(b.InitialRemoteDir) ? "/" : b.InitialRemoteDir;
            _suppressBackupEvents = true;
            try
            {
                if (!string.IsNullOrWhiteSpace(b.UploadBackupDir))
                {
                    _txtUploadBackupDir.Text = b.UploadBackupDir;
                }
                if (b.EnableUploadBackup.HasValue)
                {
                    _chkUploadBackup.Checked = b.EnableUploadBackup.Value;
                }
                string effectiveTrash = !string.IsNullOrWhiteSpace(b.RemoteArchiveTrashDir)
                    ? b.RemoteArchiveTrashDir
                    : (string.IsNullOrWhiteSpace(_settings.RemoteArchiveTrashDir)
                        ? FtpTransferEngine.DefaultRemoteArchiveTrashDir
                        : _settings.RemoteArchiveTrashDir);
                _txtRemoteArchiveTrashDir.Text = effectiveTrash;

                var effectiveMode = b.RemoteOldFileArchiveMode.HasValue && Enum.IsDefined(typeof(RemoteOldFileArchiveMode), b.RemoteOldFileArchiveMode.Value)
                    ? b.RemoteOldFileArchiveMode.Value
                    : _settings.RemoteOldFileArchiveMode;
                int modeIdx = (int)effectiveMode;
                if (modeIdx >= 0 && modeIdx < _cmbRemoteArchiveMode.Items.Count)
                {
                    _cmbRemoteArchiveMode.SelectedIndex = modeIdx;
                }
            }
            finally
            {
                _suppressBackupEvents = false;
            }
            _editEnv = b.Environment;
            _editAccentColorHex = b.AccentColorHex ?? "";
            _editProtectionLevel = b.ProtectionLevel;
            _editRequireBackupOnOverwrite = b.RequireUploadBackupOnOverwrite;
            _editUploadTransferMode = b.UploadTransferMode;
            _editEnableSyncBrowsing = b.EnableSyncBrowsing;
            _editLocalWorkspaceMode = b.LocalWorkspaceMode;
            _editAllowedLocalWorkspaceDirs = b.AllowedLocalWorkspaceDirs != null ? new List<string>(b.AllowedLocalWorkspaceDirs) : new List<string>();
            _editRemoteWorkspaceMode = b.RemoteWorkspaceMode;
            _editRemoteWorkspaceRoot = b.RemoteWorkspaceRoot ?? "";
            _editFilenameCaseSensitivity = b.FilenameCaseSensitivity;
            _hasUnsavedSiteProtectionChanges = false;
            UpdateSiteProtectionButtonLabel();
            UpdateConnectionSecurityFlagsUi();
            UpdateFilterUiState();
            UpdateUploadBackupUiState();
        }
        finally { _suppressEncryptionPortHint = false; }
    }

    private void SaveCurrentBookmark()
    {
        var resolved = BuildConnectionResolutionFromUi();
        if (!string.IsNullOrWhiteSpace(resolved.ConflictMessage))
        {
            MessageBox.Show(this, resolved.ConflictMessage, T("msg.conn_settings_conflict_title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        var info = resolved.Info;
        if (string.IsNullOrEmpty(info.Host))
        {
            MessageBox.Show(this, T("msg.host_required"), T("bm.save_err_title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        string name = string.IsNullOrWhiteSpace(_cmbBookmarks.Text) ? info.Host : _cmbBookmarks.Text.Trim();
        var updatedItem = new FtpBookmark
        {
            Name = name,
            Host = info.Host,
            Port = info.Port,
            User = info.User,
            Encryption = info.Encryption,
            LockFtpEncryption = info.Encryption.IsFtpFamily() && info.Encryption != EncryptionOption.Auto,
            AllowInvalidCert = info.AllowInvalidCert,
            EnableFolderFilter = _chkEnableFilter.Checked,
            FilterFolder = _txtFilterFolder.Text.Trim(),
            Workers = (int)_numWorkers.Value,
            LocalDir = _currentLocalPath,
            InitialRemoteDir = FtpTransferEngine.NormalizeRemotePath(
                string.IsNullOrWhiteSpace(_txtRemotePath.Text) ? _currentRemotePath : _txtRemotePath.Text),
            EnableUploadBackup = _chkUploadBackup.Checked,
            UploadBackupDir = _txtUploadBackupDir.Text.Trim(),
            RemoteOldFileArchiveMode = GetSelectedRemoteArchiveMode(),
            RemoteArchiveTrashDir = GetCurrentRemoteArchiveTrashDirOrDefault(),
            SftpPrivateKeyPath = info.SftpPrivateKeyPath,
            WebDavBasePath = info.WebDavBasePath,
            S3Bucket = info.S3Bucket,
            S3Region = info.S3Region,
            S3ForcePathStyle = info.S3ForcePathStyle,
            S3UseHttp = info.S3UseHttp,
            Environment = _editEnv,
            AccentColorHex = _editAccentColorHex,
            ProtectionLevel = _editProtectionLevel,
            RequireUploadBackupOnOverwrite = _editRequireBackupOnOverwrite,
            UploadTransferMode = _editUploadTransferMode,
            EnableSyncBrowsing = _editEnableSyncBrowsing,
            LocalWorkspaceMode = _editLocalWorkspaceMode,
            AllowedLocalWorkspaceDirs = new List<string>(_editAllowedLocalWorkspaceDirs),
            RemoteWorkspaceMode = _editRemoteWorkspaceMode,
            RemoteWorkspaceRoot = _editRemoteWorkspaceRoot,
            FilenameCaseSensitivity = _editFilenameCaseSensitivity,
            WorkspaceRootsExplicitlyConfigured = true
        };
        FtpTransferEngine.ApplyNormalizedConnectionInfoToBookmark(updatedItem, info, _connExplicitState, resolved);
        updatedItem.Password = _txtPass.Text;
        updatedItem.S3SessionToken = _txtS3SessionToken.Text.Trim();

        try
        {
            _bookmarks = BookmarkManager.UpsertAtomic(updatedItem);
            _hasUnsavedSiteProtectionChanges = false;
            UpdateSiteProtectionButtonLabel();
            RefreshBookmarkCombo(name);
            EnqueueLog($"Bookmark saved (DPAPI, atomic merge): {name}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, T("bm.save_failed", ex.Message), T("bm.save_err_title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void DeleteSelectedBookmark()
    {
        if (_cmbBookmarks.SelectedItem is not FtpBookmark b) return;
        if (MessageBox.Show(this, T("bm.del_confirm", b.Name), T("bm.del_confirm_title"), MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        try
        {
            _bookmarks = BookmarkManager.DeleteAtomic(b.Name);
            _cmbBookmarks.Text = "";
            ResetEditSiteProtectionFields();
            RefreshBookmarkCombo();
            EnqueueLog($"Bookmark deleted (atomic merge): {b.Name}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, T("bm.del_failed", ex.Message), T("bm.del_err_title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // --- FFFTP互換 INI インポート / エクスポート（設定移行） ---
    private void ImportFromIniWorkflow()
    {
        if (_isTransferring)
        {
            MessageBox.Show(this, T("ini.busy"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using var ofd = new OpenFileDialog
        {
            Title = T("ini.open_title"),
            Filter = T("ini.file_filter"),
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
            MessageBox.Show(this, T("ini.parse_failed", ex.Message), T("ini.err_title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        // P1-01 (v1.2.0): FFFTP の全設定暗号化 INI (EncryptedOptions / EncryptAll=1) は検出時点で確実に中止し、保存・全置換へ進ませない
        if (preview.IsEncryptedAllSettings)
        {
            EnqueueLog("INI import blocked: unsupported FFFTP EncryptedOptions / EncryptAll=1 INI detected.");
            MessageBox.Show(this, T("ini.no_hosts_encrypted_all"), T("ini.no_hosts_title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (preview.HostCount == 0)
        {
            MessageBox.Show(this, T("ini.no_hosts"), T("ini.no_hosts_title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var opt = ShowIniImportOptionsDialog(Path.GetFileName(ofd.FileName), preview);
        if (opt == null) return;

        try
        {
            string? masterPass = opt.Value.MasterPassword;
            var res = FfftpIniMigrator.ImportFromIni(ofd.FileName, masterPass, opt.Value.IncludeGroupPrefix);

            int retryAttempt = 0;
            while (res.PasswordUndecryptedCount > 0 && retryAttempt < 3)
            {
                string prompt = string.IsNullOrEmpty(masterPass)
                    ? T("ini.master_prompt_first", res.PasswordUndecryptedCount)
                    : T("ini.master_prompt_retry", res.PasswordUndecryptedCount);

                string? retryMaster = ShowPasswordInputDialog(T("ini.master_title"), prompt);
                if (string.IsNullOrEmpty(retryMaster)) break;

                masterPass = retryMaster;
                res = FfftpIniMigrator.ImportFromIni(ofd.FileName, masterPass, opt.Value.IncludeGroupPrefix);
                retryAttempt++;
            }

            // P2-04 (v1.2.0): 全設定暗号化 INI 等で 1 件も復号できなかった場合は既存ブックマークを保護して安全中止する
            if (res.Bookmarks.Count == 0 && res.PasswordUndecryptedCount > 0)
            {
                EnqueueLog("INI import aborted: 0 host entries could be decrypted from EncryptedOptions INI.");
                MessageBox.Show(this, T("ini.encrypted_all_abort"), T("ini.dlg_import_title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // P2-04 (v1.2.0): 未復号ホストがある場合は保存前に該当ホスト一覧を示して続行確認し、同名既存パスワードを保護する
            if (res.PasswordUndecryptedCount > 0)
            {
                var listSb = new StringBuilder();
                foreach (var n in res.UndecryptedHostNames.Take(5)) listSb.AppendLine($"  - {n}");
                if (res.UndecryptedHostNames.Count > 5)
                    listSb.AppendLine(T("ini.import_done_more", res.UndecryptedHostNames.Count - 5));

                var confirmRes = MessageBox.Show(
                    this,
                    T("ini.undecrypted_confirm_save", res.PasswordUndecryptedCount, listSb.ToString().TrimEnd()),
                    T("ini.dlg_import_title"),
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (confirmRes != DialogResult.Yes)
                {
                    EnqueueLog("INI import aborted by user due to undecrypted passwords.");
                    return;
                }
            }

            var (savedBookmarks, added, updated) = BookmarkManager.ImportAtomic(res.Bookmarks, opt.Value.ReplaceAll, res.UndecryptedHostNames);
            _bookmarks = savedBookmarks;
            string? selectName = res.Bookmarks.FirstOrDefault()?.Name;
            RefreshBookmarkCombo(selectName);

            var msg = new StringBuilder();
            msg.AppendLine(T("ini.import_done_header"));
            msg.AppendLine();
            msg.AppendLine(T("ini.import_done_enc", res.DetectedEncodingName));
            msg.AppendLine(opt.Value.ReplaceAll
                ? T("ini.import_done_replace", added)
                : T("ini.import_done_merge", added, updated));
            if (res.GroupSkippedCount > 0)
                msg.AppendLine(T("ini.import_done_groups", res.GroupSkippedCount));
            if (res.PasswordDecryptedCount > 0)
                msg.AppendLine(T("ini.import_done_decrypted", res.PasswordDecryptedCount));
            if (res.PasswordUndecryptedCount > 0)
            {
                msg.AppendLine();
                msg.AppendLine(T("ini.import_done_undecrypted", res.PasswordUndecryptedCount));
                foreach (var n in res.UndecryptedHostNames.Take(5))
                    msg.AppendLine($"  - {n}");
                if (res.UndecryptedHostNames.Count > 5)
                    msg.AppendLine(T("ini.import_done_more", res.UndecryptedHostNames.Count - 5));
            }

            EnqueueLog($"INI import complete: {Path.GetFileName(ofd.FileName)} (added:{added}, updated:{updated}, decrypted:{res.PasswordDecryptedCount}, undecrypted:{res.PasswordUndecryptedCount})");
            MessageBox.Show(this, msg.ToString(), T("ini.import_done_title"), MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            EnqueueLog($"[INI Import Error] {ex.Message}");
            MessageBox.Show(this, T("ini.import_failed", ex.Message), T("ini.err_title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ExportToIniWorkflow()
    {
        if (_bookmarks.Count == 0)
        {
            MessageBox.Show(this, T("ini.export_empty"), T("ini.export_empty_title"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        int ftpExportableCount = _bookmarks.Count(b => b.Encryption.IsFtpFamily());
        int nonFtpCount = _bookmarks.Count - ftpExportableCount;
        if (ftpExportableCount == 0)
        {
            MessageBox.Show(this, T("ini.export_no_ftp_only", nonFtpCount), T("ini.export_empty_title"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var opt = ShowIniExportOptionsDialog(ftpExportableCount);
        if (opt == null) return;

        using var sfd = new SaveFileDialog
        {
            Title = T("ini.save_title"),
            Filter = T("ini.file_filter"),
            FileName = "ffftp.ini",
            OverwritePrompt = true
        };
        if (sfd.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var res = FfftpIniMigrator.ExportToIni(sfd.FileName, _bookmarks, opt.Value.IncludePasswords, opt.Value.MasterPassword, opt.Value.AllowDefaultWeakKey);
            EnqueueLog($"INI export complete (exported:{res.ExportedCount:N0}, skipped non-FTP:{res.SkippedNonFtpCount:N0}): {sfd.FileName}");
            string body = T("ini.export_done_body", res.ExportedCount, sfd.FileName, opt.Value.IncludePasswords ? T("ini.export_note_enc") : T("ini.export_note_no_pass"));
            if (res.SkippedNonFtpCount > 0)
            {
                string previewNames = string.Join(", ", res.SkippedBookmarkNames.Take(5));
                if (res.SkippedBookmarkNames.Count > 5) previewNames += $" (+{res.SkippedBookmarkNames.Count - 5})";
                body += Environment.NewLine + Environment.NewLine + T("ini.export_skipped_non_ftp", res.SkippedNonFtpCount, previewNames);
            }
            MessageBox.Show(
                this,
                body,
                T("ini.export_done_title"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            EnqueueLog($"[INI Export Error] {ex.Message}");
            MessageBox.Show(this, T("ini.export_failed", ex.Message), T("ini.export_err_title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private (bool ReplaceAll, bool IncludeGroupPrefix, string MasterPassword)? ShowIniImportOptionsDialog(
        string fileName,
        IniPreviewSummary preview)
    {
        using var form = new Form
        {
            Text = T("ini.dlg_import_title"),
            AutoScaleMode = AutoScaleMode.Dpi,
            FormBorderStyle = FormBorderStyle.Sizable,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = _theme.BgPanel,
            ForeColor = _theme.TextPrimary,
            Font = Font,
            Padding = new Padding(ScaleDpi(14))
        };
        if (_appIcon != null) form.Icon = _appIcon;
        ApplyResponsiveDialogBounds(form, 540, 380, 380, 260);

        var bodyScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = _theme.BgPanel };
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 6
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int r = 0; r < 6; r++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var lblSummary = new Label
        {
            Text = T("ini.dlg_import_summary", fileName, preview.HostCount, preview.GroupCount, preview.EncryptedPasswordCount, preview.DetectedEncodingName),
            AutoSize = true,
            MaximumSize = new Size(440, 0),
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 10)
        };

        var rbMerge = new RadioButton
        {
            Text = T("ini.dlg_import_merge"),
            AutoSize = true,
            Checked = true,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 2, 0, 2)
        };
        var rbReplace = new RadioButton
        {
            Text = T("ini.dlg_import_replace"),
            AutoSize = true,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 2, 0, 8)
        };
        var chkGroup = new CheckBox
        {
            Text = T("ini.dlg_import_group"),
            AutoSize = true,
            Checked = true,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 10)
        };
        var lblMaster = new Label
        {
            Text = T("ini.dlg_import_master"),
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

        var btnPanel = CreateDialogButtonPanel(new Padding(0, ScaleDpi(10), 0, ScaleDpi(2)), _theme.BgPanel);
        var ok = CreateDialogButton(T("ini.dlg_import_ok"), bold: true, padH: 12);
        ok.DialogResult = DialogResult.OK;
        var cancel = CreateDialogButton(T("common.cancel"), padH: 12);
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
        bodyScroll.Controls.Add(root);

        form.Controls.Add(bodyScroll);
        form.Controls.Add(btnPanel);
        AttachDialogWrapTracking(form, bodyScroll, lblSummary, rbMerge, rbReplace, chkGroup, lblMaster);
        form.AcceptButton = ok;
        form.CancelButton = cancel;

        if (form.ShowDialog(this) != DialogResult.OK) return null;
        return (rbReplace.Checked, chkGroup.Checked, txtMaster.Text);
    }

    private (bool IncludePasswords, string MasterPassword, bool AllowDefaultWeakKey)? ShowIniExportOptionsDialog(int count)
    {
        using var form = new Form
        {
            Text = T("ini.dlg_export_title"),
            AutoScaleMode = AutoScaleMode.Dpi,
            FormBorderStyle = FormBorderStyle.Sizable,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = _theme.BgPanel,
            ForeColor = _theme.TextPrimary,
            Font = Font,
            Padding = new Padding(ScaleDpi(14))
        };
        if (_appIcon != null) form.Icon = _appIcon;
        ApplyResponsiveDialogBounds(form, 580, 390, 400, 280);

        var bodyScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = _theme.BgPanel };
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 5
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int r = 0; r < 5; r++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var lblInfo = new Label
        {
            Text = T("ini.dlg_export_info", count),
            AutoSize = true,
            MaximumSize = new Size(460, 0),
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 10)
        };
        // P1-06: 既定ではパスワードを含めず出力（安全側デフォルト）
        var chkPass = new CheckBox
        {
            Text = T("ini.dlg_export_pass"),
            AutoSize = true,
            Checked = false,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 8)
        };
        var lblMaster = new Label
        {
            Text = T("ini.dlg_export_master"),
            AutoSize = true,
            MaximumSize = new Size(460, 0),
            ForeColor = _theme.TextSecondary,
            Margin = new Padding(0, 0, 0, 4)
        };
        var txtMaster = new TextBox
        {
            UseSystemPasswordChar = true,
            Enabled = false,
            Width = 450,
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            BackColor = _theme.BgInput,
            ForeColor = _theme.TextPrimary,
            Margin = new Padding(0, 0, 0, 8)
        };
        var chkCompatWeak = new CheckBox
        {
            Text = T("ini.dlg_export_weak_compat"),
            AutoSize = true,
            Checked = false,
            Enabled = false,
            ForeColor = _theme.AccentWarning,
            Margin = new Padding(0, 0, 0, 12)
        };
        void SyncExportPassInputs()
        {
            txtMaster.Enabled = chkPass.Checked;
            // P2-01 (v1.2.0): 未入力だけでなく公開既定固定鍵 ("DefaultPassword") の手入力時も互換モード明示同意を必須化
            bool usesDefaultWeak = FfftpIniMigrator.IsDefaultWeakMasterPassword(txtMaster.Text);
            chkCompatWeak.Enabled = chkPass.Checked && usesDefaultWeak;
            if (!chkPass.Checked || !usesDefaultWeak)
            {
                chkCompatWeak.Checked = false;
            }
        }
        chkPass.CheckedChanged += (_, _) => SyncExportPassInputs();
        txtMaster.TextChanged += (_, _) => SyncExportPassInputs();

        var btnPanel = CreateDialogButtonPanel(new Padding(0, ScaleDpi(10), 0, ScaleDpi(2)), _theme.BgPanel);
        var ok = CreateDialogButton(T("ini.dlg_export_ok"), bold: true, padH: 12);
        ok.Click += (_, _) =>
        {
            if (chkPass.Checked)
            {
                if (FfftpIniMigrator.IsDefaultWeakMasterPassword(txtMaster.Text))
                {
                    if (!chkCompatWeak.Checked)
                    {
                        string msgKey = string.IsNullOrEmpty(txtMaster.Text)
                            ? "ini.dlg_export_master_required"
                            : "ini.dlg_export_default_key_typed";
                        MessageBox.Show(form, T(msgKey), T("ini.dlg_export_title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        txtMaster.Focus();
                        return;
                    }
                }
                else
                {
                    // P2-02 (v1.2.0): FFFTP 標準画面で復元可能なマスターパスワード条件を事前検証
                    var pwErr = FfftpIniMigrator.ValidateExportMasterPassword(txtMaster.Text);
                    if (pwErr == FfftpIniMigrator.ExportMasterPasswordValidationError.LeadingOrTrailingAsciiSpace)
                    {
                        MessageBox.Show(form, T("ini.dlg_export_master_edge_space"), T("ini.dlg_export_title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        txtMaster.Focus();
                        return;
                    }
                    if (pwErr == FfftpIniMigrator.ExportMasterPasswordValidationError.ExceedsMaxUtf8Bytes)
                    {
                        MessageBox.Show(form, T("ini.dlg_export_master_too_long", Encoding.UTF8.GetByteCount(txtMaster.Text)), T("ini.dlg_export_title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        txtMaster.Focus();
                        return;
                    }
                }
            }
            form.DialogResult = DialogResult.OK;
            form.Close();
        };
        var cancel = CreateButton(T("common.cancel"), padH: 12);
        cancel.DialogResult = DialogResult.Cancel;
        ThemeManager.StyleButton(ok, _theme, _theme.AccentPrimary);
        ThemeManager.StyleButton(cancel, _theme);
        btnPanel.Controls.Add(cancel);
        btnPanel.Controls.Add(ok);

        root.Controls.Add(lblInfo, 0, 0);
        root.Controls.Add(chkPass, 0, 1);
        root.Controls.Add(lblMaster, 0, 2);
        root.Controls.Add(txtMaster, 0, 3);
        root.Controls.Add(chkCompatWeak, 0, 4);
        bodyScroll.Controls.Add(root);

        form.Controls.Add(bodyScroll);
        form.Controls.Add(btnPanel);
        AttachDialogWrapTracking(form, bodyScroll, lblInfo, chkPass, lblMaster, chkCompatWeak);
        form.AcceptButton = ok;
        form.CancelButton = cancel;

        if (form.ShowDialog(this) != DialogResult.OK) return null;
        // P2-03 (v1.2.0): パスワード除外時は無効化された入力欄に残った独自マスターを渡さない
        return (chkPass.Checked, chkPass.Checked ? txtMaster.Text : "", chkPass.Checked && chkCompatWeak.Checked);
    }

    private string? ShowPasswordInputDialog(string title, string prompt)
    {
        using var form = new Form
        {
            Text = title,
            AutoScaleMode = AutoScaleMode.Dpi,
            FormBorderStyle = FormBorderStyle.Sizable,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = _theme.BgPanel,
            ForeColor = _theme.TextPrimary,
            Font = Font,
            Padding = new Padding(ScaleDpi(14))
        };
        if (_appIcon != null) form.Icon = _appIcon;
        ApplyResponsiveDialogBounds(form, 500, 230, 340, 190);

        var bodyScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = _theme.BgPanel };
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int r = 0; r < 2; r++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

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

        var btnPanel = CreateDialogButtonPanel(new Padding(0, ScaleDpi(10), 0, ScaleDpi(2)), _theme.BgPanel);
        var ok = CreateDialogButton(T("common.ok"), bold: true, padH: 14);
        ok.DialogResult = DialogResult.OK;
        var cancel = CreateDialogButton(T("common.skip"), padH: 12);
        cancel.DialogResult = DialogResult.Cancel;
        ThemeManager.StyleButton(ok, _theme, _theme.AccentPrimary);
        ThemeManager.StyleButton(cancel, _theme);
        btnPanel.Controls.Add(cancel);
        btnPanel.Controls.Add(ok);

        root.Controls.Add(lbl, 0, 0);
        root.Controls.Add(txt, 0, 1);
        bodyScroll.Controls.Add(root);

        form.Controls.Add(bodyScroll);
        form.Controls.Add(btnPanel);
        AttachDialogWrapTracking(form, bodyScroll, lbl);
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        return form.ShowDialog(this) == DialogResult.OK ? txt.Text : null;
    }

    private void ResetEditSiteProtectionFields()
    {
        _editEnv = ServerEnvironmentKind.Unset;
        _editAccentColorHex = "";
        _editProtectionLevel = ServerProtectionLevel.Normal;
        _editRequireBackupOnOverwrite = false;
        _editUploadTransferMode = UploadTransferMode.StandardSafe;
        _editEnableSyncBrowsing = false;
        _editLocalWorkspaceMode = WorkspaceBoundaryMode.Unrestricted;
        _editAllowedLocalWorkspaceDirs = new List<string>();
        _editRemoteWorkspaceMode = WorkspaceBoundaryMode.Unrestricted;
        _editRemoteWorkspaceRoot = "";
        _editFilenameCaseSensitivity = FilenameCaseSensitivityMode.Auto;
        _hasUnsavedSiteProtectionChanges = false;
        UpdateSiteProtectionButtonLabel();
    }

    private FtpBookmark BuildCurrentBookmarkDraftForContext()
    {
        var enc = GetSelectedEncryptionOption();
        string host = GetEffectiveHostInput(enc);
        var matchedSel = _cmbBookmarks.SelectedItem is FtpBookmark sel &&
                         string.Equals((sel.Host ?? "").Trim(), host, StringComparison.OrdinalIgnoreCase)
            ? sel
            : null;
        string bmName = matchedSel != null && !string.IsNullOrWhiteSpace(matchedSel.Name)
            ? matchedSel.Name.Trim()
            : host;
        return new FtpBookmark
        {
            Name = bmName, Host = host, Port = (int)_numPort.Value, User = _txtUser.Text.Trim(), Encryption = enc,
            LocalDir = matchedSel != null && !string.IsNullOrWhiteSpace(matchedSel.LocalDir) ? matchedSel.LocalDir : _currentLocalPath,
            InitialRemoteDir = matchedSel != null && !string.IsNullOrWhiteSpace(matchedSel.InitialRemoteDir)
                ? matchedSel.InitialRemoteDir : (string.IsNullOrWhiteSpace(_txtRemotePath.Text) ? "/" : _txtRemotePath.Text.Trim()),
            Environment = _editEnv, AccentColorHex = _editAccentColorHex, ProtectionLevel = _editProtectionLevel,
            RequireUploadBackupOnOverwrite = _editRequireBackupOnOverwrite,
            UploadTransferMode = _editUploadTransferMode, EnableSyncBrowsing = _editEnableSyncBrowsing,
            LocalWorkspaceMode = _editLocalWorkspaceMode, AllowedLocalWorkspaceDirs = new List<string>(_editAllowedLocalWorkspaceDirs),
            RemoteWorkspaceMode = _editRemoteWorkspaceMode,
            RemoteWorkspaceRoot = _editRemoteWorkspaceRoot,
            FilenameCaseSensitivity = _editFilenameCaseSensitivity,
            WorkspaceRootsExplicitlyConfigured = true
        };
    }

    private void UpdateSiteProtectionButtonLabel()
    {
        if (_btnSiteProtection == null) return;
        string baseTxt = T("action.site_protection");
        _btnSiteProtection.Text = _hasUnsavedSiteProtectionChanges ? baseTxt + " *" : baseTxt;
        _toolTip.SetToolTip(_btnSiteProtection, _hasUnsavedSiteProtectionChanges ? T("ui.unsaved_protection_tip") : baseTxt);
    }

    private void UpdateConnectionSecurityFlagsUi()
    {
        if (_lblSecurityFlags == null) return;
        var resolved = BuildConnectionResolutionFromUi();
        var info = resolved.Info;
        var enc = info.Encryption;
        var flags = new List<string>();
        if (!string.IsNullOrWhiteSpace(resolved.ConflictMessage)) flags.Add(T("ui.security_flag_conn_conflict"));
        if (info.AllowInvalidCert) flags.Add(T("ui.security_flag_cert"));
        if (enc == EncryptionOption.WebDavHttp || (enc.IsS3() && info.S3UseHttp)) flags.Add(T("ui.security_flag_http"));
        if (enc.IsSftp() && !string.IsNullOrWhiteSpace(info.SftpPrivateKeyPath)) flags.Add(T("ui.security_flag_key"));
        _lblSecurityFlags.Text = string.Join("  ", flags);
        _lblSecurityFlags.Visible = flags.Count > 0;
        _lblSecurityFlags.ForeColor = flags.Any(f => f.Contains("⚠")) ? _theme.AccentWarning : _theme.TextSecondary;
    }

    private void UpdateTransferSettingsSummary()
    {
        if (_lblTransferSummary == null) return;
        var (text, hasWarn) = ServerProtectionHelper.FormatTransferSettingsSummary(
            _chkUploadBackup.Checked, _txtUploadBackupDir.Text.Trim(), (int)_numWorkers.Value,
            _chkSkipSameSize.Checked, _chkEnableFilter.Checked, _txtFilterFolder.Text.Trim(),
            GetSelectedRemoteArchiveMode(), _engine.IsConfigured ? _engine.ActiveServerContext : null, T,
            autoTurboEnabled: _chkAutoTurbo.Checked, selectedEncryption: GetSelectedEncryptionOption());
        _lblTransferSummary.Text = text;
        _lblTransferSummary.ForeColor = hasWarn ? _theme.AccentDanger : _theme.TextSecondary;
    }

    private void SetTransferSettingsExpanded(bool expanded, bool persist)
    {
        _settings.ExpandTransferSettings = expanded;
        if (_transferSettingsPanel != null) _transferSettingsPanel.Visible = expanded;
        if (_btnTransferSettingsToggle != null) _btnTransferSettingsToggle.Text = expanded ? T("ui.transfer_settings_hide") : T("ui.transfer_settings_show");
        if (_miViewTransferSettings != null) _miViewTransferSettings.Checked = expanded;
        if (persist) AppSettingsManager.Save(_settings);
    }

    private void SetDiffLegendDetailsExpanded(bool expanded, bool persist)
    {
        _settings.ExpandDiffLegendDetails = expanded;
        if (_diffLegendBar != null) _diffLegendBar.Visible = _chkDiffHighlight.Checked && expanded;
        if (_btnDiffLegendToggle != null) _btnDiffLegendToggle.Text = expanded ? T("ui.legend_toggle_hide") : T("ui.legend_toggle_show");
        if (persist) AppSettingsManager.Save(_settings);
    }

    private void ApplySavedBottomPanelHeight()
    {
        if (_mainSplit == null || _isBottomLogCollapsed) return;
        _suppressBottomSplitterTracking = true;
        try
        {
            int totalH = _mainSplit.Height;
            int sw = _mainSplit.SplitterWidth;
            if (totalH <= sw + 80) return;

            int maxAllowedMin = Math.Max(25, (totalH - sw) / 3);
            int p1Min = Math.Min(160, maxAllowedMin);
            int p2Min = Math.Min(AppSettings.MinBottomPanelHeight, maxAllowedMin);
            _mainSplit.FixedPanel = FixedPanel.None;
            _mainSplit.Panel1MinSize = 0;
            _mainSplit.Panel2MinSize = 0;
            int dist = ServerProtectionHelper.ComputeRestoredBottomSplitterDistance(
                totalH, sw, AppSettings.NormalizeBottomPanelHeight(_savedBottomPanelHeight), p1Min, p2Min);
            _mainSplit.SplitterDistance = dist;
            _mainSplit.Panel1MinSize = p1Min;
            _mainSplit.Panel2MinSize = p2Min;
        }
        catch { }
        finally { _suppressBottomSplitterTracking = false; }
    }

    private void SetBottomLogCollapsed(bool collapsed, bool persist)
    {
        if (_mainSplit == null || _bottomTabs == null) return;
        _isBottomLogCollapsed = collapsed;
        _settings.CollapseBottomLogPanel = collapsed;
        _bottomTabs.Visible = !collapsed;
        if (_btnToggleBottomLog != null) _btnToggleBottomLog.Text = collapsed ? T("ui.log_toggle_show") : T("ui.log_toggle_hide");
        if (_miViewBottomLog != null) _miViewBottomLog.Checked = !collapsed;
        _suppressBottomSplitterTracking = true;
        try
        {
            int totalH = _mainSplit.Height;
            int sw = _mainSplit.SplitterWidth;
            if (totalH > sw + 80)
            {
                if (collapsed)
                {
                    float dpiScale = Math.Max(1.0f, DeviceDpi / 96.0f);
                    int headerH = ServerProtectionHelper.ComputeCollapsedBottomHeaderHeight(
                        _progressBar?.Height ?? 14, _statusRow?.Height ?? 28, dpiScale);
                    _mainSplit.FixedPanel = FixedPanel.Panel2;
                    _mainSplit.Panel2MinSize = Math.Min(headerH, totalH / 3);
                    _mainSplit.SplitterDistance = Math.Clamp(totalH - sw - headerH, 80, totalH - sw - _mainSplit.Panel2MinSize);
                }
                else
                {
                    ApplySavedBottomPanelHeight();
                }
            }
        }
        catch { }
        finally { _suppressBottomSplitterTracking = false; }
        if (persist) { _settings.BottomPanelHeight = AppSettings.NormalizeBottomPanelHeight(_savedBottomPanelHeight); AppSettingsManager.Save(_settings); }
    }

    private void UpdateFailedAlertBadgeUi()
    {
        if (_btnFailedAlertBadge == null) return;
        int failCount = _failedItems.Count;
        _btnFailedAlertBadge.Visible = failCount > 0;
        if (failCount > 0)
        {
            _btnFailedAlertBadge.Text = T("ui.failed_badge_alert", failCount);
            ThemeManager.StyleButton(_btnFailedAlertBadge, _theme, _theme.AccentDanger);
        }
    }

    private async Task<PendingRecoveryBadgeState> RefreshPendingRecoveryBadgeAsync()
    {
        int seq = Interlocked.Increment(ref _pendingRecoveryCheckSeq);
        if (!_engine.IsConfigured)
        {
            _cachedPendingRecoveryState = new PendingRecoveryBadgeState(PendingRecoveryCheckStatus.Unknown, 0);
            RenderPendingRecoveryBadgeUi();
            return _cachedPendingRecoveryState;
        }
        string expectedSession = _engine.ActiveSessionId;
        var state = await _engine.CheckPendingRecoveryBadgeAsync();
        if (IsDisposed || seq != Volatile.Read(ref _pendingRecoveryCheckSeq) || !string.Equals(expectedSession, _engine.ActiveSessionId, StringComparison.Ordinal))
            return new PendingRecoveryBadgeState(PendingRecoveryCheckStatus.Unknown, 0);
        _cachedPendingRecoveryState = state;
        RenderPendingRecoveryBadgeUi();
        return state;
    }

    private void RenderPendingRecoveryBadgeUi()
    {
        if (_btnSessionPendingRecovery == null) return;
        if (!_engine.IsConfigured)
        {
            _btnSessionPendingRecovery.Visible = false;
            return;
        }
        var st = _cachedPendingRecoveryState;
        if (st.Status == PendingRecoveryCheckStatus.Failed)
        {
            _btnSessionPendingRecovery.Visible = true;
            _btnSessionPendingRecovery.Text = T("ui.session_pending_recovery_error");
            _toolTip.SetToolTip(_btnSessionPendingRecovery, st.ErrorMessage ?? T("ui.session_pending_recovery_error"));
            ThemeManager.StyleButton(_btnSessionPendingRecovery, _theme, _theme.AccentDanger);
        }
        else if (st.Status == PendingRecoveryCheckStatus.Loaded && st.Count > 0)
        {
            _btnSessionPendingRecovery.Visible = true;
            _btnSessionPendingRecovery.Text = T("ui.session_pending_recovery", st.Count);
            _toolTip.SetToolTip(_btnSessionPendingRecovery, _btnSessionPendingRecovery.Text);
            ThemeManager.StyleButton(_btnSessionPendingRecovery, _theme, _theme.AccentWarning);
        }
        else
        {
            _btnSessionPendingRecovery.Visible = false;
        }
    }

    private void UpdateActiveServerVisualIdentity()
    {
        var ctx = _engine.IsConfigured ? _engine.ActiveServerContext : null;
        if (ctx == null)
        {
            Text = $"FTPDX {AppVersion}";
            if (_sessionStripHost != null) _sessionStripHost.Visible = false;
            if (_remoteAccentStripe != null) _remoteAccentStripe.Visible = false;
            if (_remoteBannerPanel != null) _remoteBannerPanel.BackColor = _theme.BgPaneBanner;
            _lblRemoteSub.Text = T("pane.remote_sub");
            _lblRemoteSub.ForeColor = _theme.TextSecondary;
            RenderPendingRecoveryBadgeUi();
            UpdateTransferSettingsSummary();
            return;
        }
        string badgeText = ServerProtectionHelper.FormatSessionBadgeText(ctx, T);
        Text = $"FTPDX {AppVersion} — {badgeText}";
        _lblRemoteSub.Text = $"{badgeText} [{_currentRemotePath}]";

        var stripParts = new List<string> { badgeText, $"[{ctx.Encryption}]", $"Path: {_currentRemotePath}" };
        if (ctx.RequireUploadBackupOnOverwrite) stripParts.Add($"🛡 {T("ui.session_backup_required")}");
        string fullStripText = string.Join("   |   ", stripParts);
        if (_lblSessionStripMain != null)
        {
            _lblSessionStripMain.Text = fullStripText;
            _lblSessionStripMain.ForeColor = _theme.TextPrimary;
            _toolTip.SetToolTip(_lblSessionStripMain, fullStripText);
        }
        if (_sessionStripHost != null) _sessionStripHost.Visible = true;

        RenderPendingRecoveryBadgeUi();

        if (ServerProtectionHelper.IsValidHexColor(ctx.AccentColorHex))
        {
            Color accent = ColorTranslator.FromHtml(ctx.AccentColorHex);
            if (_sessionStripAccent != null) _sessionStripAccent.BackColor = accent;
            if (_lblSessionStripDot != null) _lblSessionStripDot.ForeColor = accent;
            if (_remoteAccentStripe != null) { _remoteAccentStripe.BackColor = accent; _remoteAccentStripe.Visible = true; }
            _lblConnBadge.Text = $"● {badgeText}";
            _lblConnBadge.ForeColor = _theme.TextPrimary;
            _lblRemoteSub.ForeColor = _theme.TextPrimary;
        }
        else
        {
            if (_sessionStripAccent != null) _sessionStripAccent.BackColor = _theme.AccentSuccess;
            if (_lblSessionStripDot != null) _lblSessionStripDot.ForeColor = _theme.AccentSuccess;
            if (_remoteAccentStripe != null) _remoteAccentStripe.Visible = false;
            _lblConnBadge.Text = T("conn.connected") + $" ({ctx.DisplayName})";
            _lblConnBadge.ForeColor = _theme.AccentSuccess;
            _lblRemoteSub.ForeColor = _theme.TextSecondary;
        }
        UpdateTransferSettingsSummary();
    }

    private void RefreshDiffLegendUi()
    {
        if (_lblDiffCompactSummary != null)
        {
            if (!_chkDiffHighlight.Checked) { _lblDiffCompactSummary.Text = ""; _lblDiffCompactSummary.Visible = false; }
            else if (!_engine.IsConfigured) { _lblDiffCompactSummary.Text = T("diff.not_connected"); _lblDiffCompactSummary.ForeColor = _theme.TextSecondary; _lblDiffCompactSummary.Visible = true; }
            else if (_syncOutOfSync) { _lblDiffCompactSummary.Text = T("diff.paused_sync_mismatch"); _lblDiffCompactSummary.ForeColor = _theme.AccentWarning; _lblDiffCompactSummary.Visible = true; }
            else
            {
                var s = _currentDiffResult.Summary;
                var caseRes = DirectoryDiffEngine.ResolveCaseSensitivityDetailed(
                    _engine.ActiveServerContext?.FilenameCaseSensitivity ?? FilenameCaseSensitivityMode.Auto,
                    _engine.ActiveConnectionInfo, _engine.ActiveServerSystemType);
                string caseBadge = T(caseRes.CaseSensitive ? "diff.case_badge_sensitive" : "diff.case_badge_insensitive")
                    + (caseRes.IsEstimated ? T("diff.case_badge_estimated_suffix") : "");
                int updatedCnt = s.SizeDifferentCount + s.ModifiedDifferentCount + s.TypeMismatchCount;
                string compact = $"[+L] {s.LocalOnlyCount}  [+R] {s.RemoteOnlyCount}  [≠] {updatedCnt}  [=] {s.MatchCount}";
                if (s.IncomparableCount > 0) compact += $"  [?] {s.IncomparableCount}";
                compact += $"  |  {caseBadge}";
                _lblDiffCompactSummary.Text = compact;
                _lblDiffCompactSummary.ForeColor = (caseRes.IsEstimated || s.IncomparableCount > 0) ? _theme.AccentWarning : _theme.TextSecondary;
                _lblDiffCompactSummary.Visible = true;
            }
        }

        if (_diffLegendBar == null) return;
        _diffLegendBar.Visible = _chkDiffHighlight.Checked && _settings.ExpandDiffLegendDetails;
        _diffLegendBar.SuspendLayout();
        try
        {
            _diffLegendBar.Controls.Clear();
            _lblDiffLegend.Text = T("diff.legend_title");
            _lblDiffLegend.ForeColor = _theme.TextSecondary;
            _diffLegendBar.Controls.Add(_lblDiffLegend);
            if (!_engine.IsConfigured) { _diffLegendBar.Controls.Add(new Label { Text = T("diff.not_connected"), AutoSize = true, ForeColor = _theme.TextSecondary, Margin = new Padding(4, 2, 8, 2) }); return; }
            if (_syncOutOfSync) { _diffLegendBar.Controls.Add(new Label { Text = T("diff.paused_sync_mismatch"), AutoSize = true, ForeColor = _theme.AccentWarning, Margin = new Padding(4, 2, 8, 2) }); return; }
            FileDiffStatus[] statuses = { FileDiffStatus.LocalOnly, FileDiffStatus.RemoteOnly, FileDiffStatus.SizeDifferent, FileDiffStatus.ModifiedDifferent, FileDiffStatus.TypeMismatch, FileDiffStatus.SizeAndTimeMatch, FileDiffStatus.Incomparable };
            foreach (var st in statuses)
            {
                var style = DirectoryDiffEngine.GetVisualStyle(st, string.Equals(_theme.Name, "Dark", StringComparison.OrdinalIgnoreCase));
                _diffLegendBar.Controls.Add(new Label
                {
                    Text = $"{style.BadgeText} {T(style.LabelKey)}",
                    AutoSize = true, Padding = new Padding(4, 1, 4, 1), Margin = new Padding(2, 1, 4, 1),
                    ForeColor = string.IsNullOrEmpty(style.ForegroundHex) ? _theme.TextPrimary : ColorTranslator.FromHtml(style.ForegroundHex),
                    BackColor = string.IsNullOrEmpty(style.BackgroundHex) ? _theme.BgPanel : ColorTranslator.FromHtml(style.BackgroundHex)
                });
            }
            var caseRes = DirectoryDiffEngine.ResolveCaseSensitivityDetailed(
                _engine.ActiveServerContext?.FilenameCaseSensitivity ?? FilenameCaseSensitivityMode.Auto,
                _engine.ActiveConnectionInfo, _engine.ActiveServerSystemType);
            string caseBadge = T(caseRes.CaseSensitive ? "diff.case_badge_sensitive" : "diff.case_badge_insensitive")
                + (caseRes.IsEstimated ? T("diff.case_badge_estimated_suffix") : "");
            _diffLegendBar.Controls.Add(new Label
            {
                Text = $"| {caseBadge}", AutoSize = true, Padding = new Padding(4, 1, 4, 1), Margin = new Padding(4, 1, 4, 1),
                ForeColor = caseRes.IsEstimated ? _theme.AccentWarning : _theme.TextSecondary
            });
        }
        finally { _diffLegendBar.ResumeLayout(); }
    }

    private async Task RefreshDiffComparisonAsync()
    {
        int seq = Interlocked.Increment(ref _diffSeq);
        if (!_chkDiffHighlight.Checked || !IsRemoteViewBoundToActiveSession() || _syncOutOfSync)
        {
            _currentDiffResult = DirectoryDiffResult.Empty;
            RefreshDiffLegendUi();
            RenderLocalList();
            RenderRemoteList();
            return;
        }
        bool showHidden = _chkShowHidden.Checked;
        var localInputs = _cachedLocalItems.Where(x => showHidden || !x.IsHidden)
            .Select(x => new DiffEntryInput(x.Name, x.FullPath, x.IsDirectory, false, x.Size, x.ModifiedUtc, x.ModifiedUtc > DateTime.MinValue, x.IsHidden)).ToList();
        var remoteInputs = _cachedRemoteItems.Where(x => x.Name is not ("." or "..")).Where(x => showHidden || !DirectoryDiffEngine.IsHiddenRemoteItem(x.Name))
            .Select(x =>
            {
                bool isDir = x.Type == FtpObjectType.Directory;
                bool isLink = x.Type != FtpObjectType.File && x.Type != FtpObjectType.Directory;
                DateTime modUtc = FtpTransferEngine.NormalizeFtpMdtmToUtc(x.Modified);
                return new DiffEntryInput(x.Name, x.FullName, isDir, isLink, isDir ? 0 : x.Size, modUtc, modUtc > DateTime.MinValue, DirectoryDiffEngine.IsHiddenRemoteItem(x.Name));
            }).ToList();
        var caseRes = DirectoryDiffEngine.ResolveCaseSensitivityDetailed(
            _engine.ActiveServerContext?.FilenameCaseSensitivity ?? FilenameCaseSensitivityMode.Auto,
            _engine.ActiveConnectionInfo,
            _engine.ActiveServerSystemType);
        var result = await DirectoryDiffEngine.CompareAsync(
            localInputs, remoteInputs, caseSensitive: caseRes.CaseSensitive, isCaseSensitivityEstimated: caseRes.IsEstimated);
        if (IsDisposed || seq != Volatile.Read(ref _diffSeq)) return;
        _currentDiffResult = result;
        RefreshDiffLegendUi();
        RenderLocalList();
        RenderRemoteList();
    }

    private void OnSyncBrowseToggled(bool enabled)
    {
        if (!enabled) { _syncOutOfSync = false; _ = RefreshDiffComparisonAsync(); return; }
        _syncLocalRoot = _currentLocalPath;
        _syncRemoteRoot = string.IsNullOrWhiteSpace(_currentRemotePath) ? "/" : _currentRemotePath;
        _syncOutOfSync = false;
        EnqueueLog(T("sync.enabled_roots", _syncLocalRoot, _syncRemoteRoot));
        _ = RefreshDiffComparisonAsync();
    }

    private async Task TrySyncRemoteFromLocalAsync(string targetLocalDir)
    {
        var resolved = SynchronizedBrowsingHelper.TryResolveRemoteFromLocal(_syncLocalRoot, _syncRemoteRoot, targetLocalDir);
        if (resolved.Status != SyncBrowseResolveStatus.Resolved)
        {
            _syncOutOfSync = true;
            string msg = T("sync.out_of_root", resolved.ErrorMessage ?? targetLocalDir);
            EnqueueLog(msg); _lblStatus.Text = msg; await RefreshDiffComparisonAsync(); return;
        }
        try
        {
            if (!await _engine.RemoteDirectoryExistsAsync(resolved.TargetPath, CancellationToken.None))
            {
                _syncOutOfSync = true;
                string msg = T("sync.missing_remote", resolved.TargetPath);
                EnqueueLog(msg); _lblStatus.Text = msg; await RefreshDiffComparisonAsync(); return;
            }
            _syncOutOfSync = false; _suppressSyncNavigation = true;
            try { await LoadRemoteDirectoryAsync(resolved.TargetPath, fromUserInput: false, triggerSync: false); }
            finally { _suppressSyncNavigation = false; }
            await RefreshDiffComparisonAsync();
        }
        catch (Exception ex) { _syncOutOfSync = true; EnqueueLog($"[Sync Browse Remote Error] {ex.Message}"); await RefreshDiffComparisonAsync(); }
    }

    private void TrySyncLocalFromRemote(string targetRemoteDir)
    {
        var resolved = SynchronizedBrowsingHelper.TryResolveLocalFromRemote(_syncLocalRoot, _syncRemoteRoot, targetRemoteDir);
        if (resolved.Status != SyncBrowseResolveStatus.Resolved)
        {
            _syncOutOfSync = true; string msg = T("sync.out_of_root", resolved.ErrorMessage ?? targetRemoteDir);
            EnqueueLog(msg); _lblStatus.Text = msg; return;
        }
        if (!Directory.Exists(resolved.TargetPath))
        {
            _syncOutOfSync = true; string msg = T("sync.missing_local", resolved.TargetPath);
            EnqueueLog(msg); _lblStatus.Text = msg; return;
        }
        _syncOutOfSync = false; _suppressSyncNavigation = true;
        try { LoadLocalDirectory(resolved.TargetPath, triggerSync: false); }
        finally { _suppressSyncNavigation = false; }
    }

    private bool EnsureRemoteWriteAllowedAndConfirm(string operationLabel, string targetPath)
    {
        var ctx = _engine.ActiveServerContext;
        if (ctx == null) return true;
        if (ctx.ProtectionLevel == ServerProtectionLevel.ReadOnly)
        {
            MessageBox.Show(this, T("protect.readonly_blocked", $"{ctx.DisplayName} ({ctx.Host})", operationLabel), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        if (ctx.ProtectionLevel == ServerProtectionLevel.StrictConfirm)
        {
            string envText = T(ServerProtectionHelper.GetEnvironmentLocalizationKey(ctx.Environment));
            return MessageBox.Show(this, T("protect.strict_mutation_confirm", envText, ctx.DisplayName, ctx.Host, operationLabel, targetPath), T("protect.strict_confirm"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }
        return true;
    }

    private bool ValidateReadOnlyAndBackupAndWorkspaceForUpload(IEnumerable<string> localSources, string targetRemoteDir, out UploadBackupConfig? backupConfig, out UploadTransferPlanGuard? planGuard)
        => ValidateReadOnlyAndBackupAndWorkspaceForUploadMultiRemote(localSources, new[] { targetRemoteDir }, out backupConfig, out planGuard);

    private bool ValidateReadOnlyAndBackupAndWorkspaceForUploadMultiRemote(IEnumerable<string> localSources, IEnumerable<string> targetRemoteDirs, out UploadBackupConfig? backupConfig, out UploadTransferPlanGuard? planGuard)
    {
        backupConfig = null; planGuard = null;
        var ctx = _engine.ActiveServerContext;
        if (ctx != null && ctx.ProtectionLevel == ServerProtectionLevel.ReadOnly)
        {
            MessageBox.Show(this, T("protect.readonly_blocked", $"{ctx.DisplayName} ({ctx.Host})", T("action.upload")), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        if (!TryPrepareUploadBackupConfig(out backupConfig)) return false;
        if (ctx != null && ctx.RequireUploadBackupOnOverwrite && (backupConfig == null || string.IsNullOrWhiteSpace(backupConfig.RootDirectory)))
        {
            MessageBox.Show(this, T("protect.backup_required_block", $"{ctx.DisplayName} ({ctx.Host})"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        var sourceList = localSources.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        var remoteDirList = targetRemoteDirs.Where(p => !string.IsNullOrWhiteSpace(p)).Select(FtpTransferEngine.NormalizeRemotePath).Distinct(StringComparer.Ordinal).ToList();
        if (remoteDirList.Count == 0) remoteDirList.Add("/");
        if (ctx != null)
        {
            var wsRes = ServerProtectionHelper.ValidateWorkspacePaths(ctx, sourceList, remoteDirList);
            string sampleLines = string.Join(Environment.NewLine, wsRes.OutOfBoundsLocalPaths.Take(5).Select(p => $"  • {p}"));
            if (wsRes.RemoteOutOfBounds)
            {
                var badRemotes = wsRes.OutOfBoundsRemotePaths is { Count: > 0 } ? wsRes.OutOfBoundsRemotePaths : remoteDirList;
                string remSample = string.Join(Environment.NewLine, badRemotes.Take(5).Select(r => $"  • Remote: {r}"));
                sampleLines = (string.IsNullOrEmpty(sampleLines) ? "" : sampleLines + Environment.NewLine) + remSample;
            }
            if (wsRes.IsBlocked)
            {
                MessageBox.Show(this, T("protect.ws_blocked_body", ctx.DisplayName, ctx.Host, wsRes.ReasonSummary, sampleLines), T("protect.ws_blocked_title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
            if (wsRes.RequiresWarning)
            {
                if (MessageBox.Show(this, T("protect.ws_warn_body", ctx.DisplayName, ctx.Host, wsRes.ReasonSummary, sampleLines), T("protect.ws_warn_title"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return false;
            }
        }
        var connInfo = BuildConnectionInfoFromUi();
        if (_engine.ActiveServerContext != null)
        {
            connInfo = connInfo with { Host = _engine.ActiveServerContext.Host, Port = _engine.ActiveServerContext.Port, User = _engine.ActiveServerContext.User, Encryption = _engine.ActiveServerContext.Encryption, S3Bucket = _engine.ActiveServerContext.S3Bucket, WebDavBasePath = _engine.ActiveServerContext.WebDavBasePath };
        }
        planGuard = ServerProtectionHelper.BuildUploadTransferPlanGuard(_engine.ActiveSessionId, connInfo, ctx, remoteDirList, sourceList);
        return true;
    }

    private bool ConfirmUploadWithProtection(LocalSelectionTarget[] localTargets, string targetRemoteDir, UploadBackupConfig? backupConfig, int? previewJobCount, long? previewTotalBytes)
    {
        var ctx = _engine.ActiveServerContext;
        if (ctx == null || ctx.ProtectionLevel != ServerProtectionLevel.StrictConfirm) return ConfirmUpload(localTargets, targetRemoteDir);

        string envLabel = ctx.Environment == ServerEnvironmentKind.Unset ? T("protect.strict_confirm") : T(ServerProtectionHelper.GetEnvironmentLocalizationKey(ctx.Environment));
        string srcPreview = string.Join(Environment.NewLine, localTargets.Take(6).Select(t => $"  • {t.LocalPath}"));
        if (localTargets.Length > 6) srcPreview += Environment.NewLine + T("msg.upload_confirm_more", localTargets.Length - 6);
        string countNote = previewJobCount.HasValue && previewTotalBytes.HasValue ? T("protect.strict_count_previewed", previewJobCount.Value, FormatBytes(previewTotalBytes.Value)) : T("protect.strict_count_unscanned");
        string backupStateText = backupConfig != null && !string.IsNullOrWhiteSpace(backupConfig.RootDirectory) ? T("msg.upload_confirm_backup_on", backupConfig.RootDirectory) : T("protect.backup_off_warn");
        string body = T("protect.strict_upload_body", envLabel, ctx.DisplayName, ctx.Host, ctx.Encryption.ToString(), ctx.Port, ctx.User, T(ServerProtectionHelper.GetProtectionLevelLocalizationKey(ctx.ProtectionLevel)), localTargets.Length, srcPreview, targetRemoteDir, countNote, backupStateText);

        using var dlg = new Form { Text = T("protect.strict_upload_title", envLabel), AutoScaleMode = AutoScaleMode.Dpi, FormBorderStyle = FormBorderStyle.Sizable, StartPosition = FormStartPosition.CenterParent, MaximizeBox = false, MinimizeBox = false, BackColor = _theme.BgPanel, ForeColor = _theme.TextPrimary, Font = Font, Padding = new Padding(ScaleDpi(14)) };
        if (_appIcon != null) dlg.Icon = _appIcon;
        ApplyResponsiveDialogBounds(dlg, 640, 460, 420, 300);
        Color headerAccent = ServerProtectionHelper.IsValidHexColor(ctx.AccentColorHex) ? ColorTranslator.FromHtml(ctx.AccentColorHex) : _theme.AccentDanger;
        string hdrBgHex = ServerProtectionHelper.IsValidHexColor(ctx.AccentColorHex) ? ctx.AccentColorHex : $"#{headerAccent.R:X2}{headerAccent.G:X2}{headerAccent.B:X2}";
        Color hdrFg = ColorTranslator.FromHtml(ServerProtectionHelper.SelectReadableForegroundHex(hdrBgHex));

        // v2.7.41 (P2-04): 長いブックマーク名・接続先情報を含むヘッダーバーと詳細本文を統合スクロール領域へ収め、
        // 本文および下部フッターの操作ボタン (キャンセル / 続行) が圧迫されないようにする。
        var bodyScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = _theme.BgPanel };
        var bodyTable = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = _theme.BgPanel,
            Margin = Padding.Empty
        };
        bodyTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        bodyTable.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        bodyTable.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var headerBar = new Panel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = headerAccent, Padding = new Padding(ScaleDpi(10), ScaleDpi(8), ScaleDpi(10), ScaleDpi(8)), Margin = new Padding(0, 0, 0, ScaleDpi(10)) };
        var lblStrictHdr = new Label { Text = $"⚠ {T("protect.strict_upload_title", envLabel)} — {ctx.DisplayName} ({ctx.Host})", Dock = DockStyle.Top, AutoSize = true, ForeColor = hdrFg, Font = new Font(Font, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft };
        headerBar.Controls.Add(lblStrictHdr);

        string normBody = body.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
        var txtBody = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, WordWrap = true, ScrollBars = ScrollBars.Vertical, Text = normBody, BackColor = _theme.BgInput, ForeColor = _theme.TextPrimary, BorderStyle = BorderStyle.FixedSingle };

        bodyTable.Controls.Add(headerBar, 0, 0);
        bodyTable.Controls.Add(txtBody, 0, 1);
        bodyScroll.Controls.Add(bodyTable);

        var footer = CreateDialogButtonPanel(new Padding(0, ScaleDpi(10), 0, ScaleDpi(2)), _theme.BgPanel);
        var btnCancel = CreateDialogButton(T("common.cancel"), padH: 16); btnCancel.DialogResult = DialogResult.Cancel; ThemeManager.StyleButton(btnCancel, _theme);
        var btnProceed = CreateDialogButton(T("protect.strict_upload_btn", envLabel), bold: true, padH: 16); btnProceed.DialogResult = DialogResult.OK; ThemeManager.StyleButton(btnProceed, _theme, headerAccent); btnProceed.ForeColor = hdrFg;
        footer.Controls.Add(btnCancel); footer.Controls.Add(btnProceed);

        void SyncStrictBodyMetrics()
        {
            if (dlg.IsDisposed) return;
            float curDpi = dlg.IsHandleCreated && dlg.DeviceDpi > 0 ? dlg.DeviceDpi : DeviceDpi;
            int availW = Math.Max(120, (bodyScroll.ClientSize.Width > 0 ? bodyScroll.ClientSize.Width : dlg.ClientSize.Width - dlg.Padding.Horizontal) - SystemInformation.VerticalScrollBarWidth - ScaleForDpi(12, curDpi));
            lblStrictHdr.MaximumSize = new Size(Math.Max(80, availW - ScaleForDpi(20, curDpi)), 0);
            var measuredBody = TextRenderer.MeasureText(normBody, txtBody.Font, new Size(Math.Max(80, availW - ScaleForDpi(16, curDpi)), int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl);
            int targetBodyH = Math.Max(ScaleForDpi(160, curDpi), Math.Min(ScaleForDpi(600, curDpi), measuredBody.Height + ScaleForDpi(24, curDpi)));
            txtBody.MinimumSize = new Size(Math.Max(80, availW), targetBodyH);
            txtBody.Height = targetBodyH;
            ClampFooterButtonsToPanelWidth(footer, curDpi);
        }
        dlg.Shown += (_, _) => SyncStrictBodyMetrics();
        dlg.SizeChanged += (_, _) => SyncStrictBodyMetrics();
        dlg.DpiChanged += (_, _) => SyncStrictBodyMetrics();
        bodyScroll.SizeChanged += (_, _) => SyncStrictBodyMetrics();

        dlg.Controls.Add(bodyScroll);
        dlg.Controls.Add(footer);
        dlg.CancelButton = btnCancel;
        SyncStrictBodyMetrics();
        return dlg.ShowDialog(this) == DialogResult.OK;
    }

    private void ShowSiteProtectionDialog()
    {
        if (_isTransferring || _engine.IsConfigured) return;
        string bmLabel = !string.IsNullOrWhiteSpace(_cmbBookmarks.Text) ? _cmbBookmarks.Text.Trim() : _txtHost.Text.Trim();
        if (string.IsNullOrWhiteSpace(bmLabel)) bmLabel = "(New Bookmark)";
        bool isS3Selected = GetSelectedEncryptionOption().IsS3();

        using var dlg = new Form
        {
            Text = T("site_dlg.title"),
            AutoScaleMode = AutoScaleMode.Dpi,
            ClientSize = new Size(ScaleDpi(640), ScaleDpi(500)),
            MinimumSize = new Size(ScaleDpi(560), ScaleDpi(440)),
            FormBorderStyle = FormBorderStyle.Sizable,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = _theme.BgPanel,
            ForeColor = _theme.TextPrimary,
            Font = Font,
            Padding = new Padding(ScaleDpi(12))
        };
        if (_appIcon != null) dlg.Icon = _appIcon;
        ApplyResponsiveDialogBounds(dlg, 640, 500, 440, 340);

        var lblHdr = new Label { Text = T("site_dlg.header", bmLabel), Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(Math.Max(ScaleDpi(320), dlg.ClientSize.Width - dlg.Padding.Horizontal - ScaleDpi(4)), 0), Font = new Font(Font, FontStyle.Bold), Padding = new Padding(0, 0, 0, ScaleDpi(8)) };
        dlg.SizeChanged += (_, _) => lblHdr.MaximumSize = new Size(Math.Max(ScaleDpi(260), dlg.ClientSize.Width - dlg.Padding.Horizontal - ScaleDpi(4)), 0);
        var tabs = new TabControl { Dock = DockStyle.Fill };

        var tabEnv = new TabPage(T("site_dlg.tab_env")) { BackColor = _theme.BgPanel, ForeColor = _theme.TextPrimary, Padding = new Padding(12) };
        var tblEnv = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = true };
        tblEnv.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); tblEnv.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var cmbEnv = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, BackColor = _theme.BgInput, ForeColor = _theme.TextPrimary };
        cmbEnv.Items.AddRange(new object[] { T("env.unset"), T("env.production"), T("env.staging"), T("env.development"), T("env.other") });
        cmbEnv.SelectedIndex = Math.Clamp((int)_editEnv, 0, 4);
        tblEnv.Controls.Add(CreateLabel(T("site_dlg.env_label")), 0, 0); tblEnv.Controls.Add(cmbEnv, 1, 0);

        var colorPanel = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        var txtColor = new TextBox { Width = 110, Text = _editAccentColorHex, BackColor = _theme.BgInput, ForeColor = _theme.TextPrimary };
        var colorSwatch = new Panel { Width = 24, Height = 24, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(4, 2, 4, 2) };
        void RefreshSwatch()
        {
            string eff = ServerProtectionHelper.ResolveEffectiveAccentColorHex((ServerEnvironmentKind)Math.Clamp(cmbEnv.SelectedIndex, 0, 4), txtColor.Text);
            colorSwatch.BackColor = ServerProtectionHelper.IsValidHexColor(eff) ? ColorTranslator.FromHtml(eff) : _theme.BgSubPanel;
        }
        var btnPickColor = CreateButton("...", padH: 8); var btnResetColor = CreateButton(T("site_dlg.color_reset"), padH: 8);
        ThemeManager.StyleButton(btnPickColor, _theme); ThemeManager.StyleButton(btnResetColor, _theme);
        btnPickColor.Click += (_, _) =>
        {
            using var cd = new ColorDialog();
            if (ServerProtectionHelper.IsValidHexColor(txtColor.Text)) cd.Color = ColorTranslator.FromHtml(txtColor.Text.Trim());
            if (cd.ShowDialog(dlg) == DialogResult.OK) { txtColor.Text = $"#{cd.Color.R:X2}{cd.Color.G:X2}{cd.Color.B:X2}"; RefreshSwatch(); }
        };
        btnResetColor.Click += (_, _) => { txtColor.Text = ServerProtectionHelper.GetDefaultAccentColorHex((ServerEnvironmentKind)Math.Clamp(cmbEnv.SelectedIndex, 0, 4)); RefreshSwatch(); };
        txtColor.TextChanged += (_, _) => RefreshSwatch();
        cmbEnv.SelectedIndexChanged += (_, _) =>
        {
            var chosenEnv = (ServerEnvironmentKind)Math.Clamp(cmbEnv.SelectedIndex, 0, 4);
            if (string.IsNullOrWhiteSpace(txtColor.Text) || Enum.GetValues<ServerEnvironmentKind>().Any(e => string.Equals(ServerProtectionHelper.GetDefaultAccentColorHex(e), txtColor.Text.Trim(), StringComparison.OrdinalIgnoreCase)))
                txtColor.Text = ServerProtectionHelper.GetDefaultAccentColorHex(chosenEnv);
            RefreshSwatch();
        };
        RefreshSwatch();
        colorPanel.Controls.AddRange(new Control[] { txtColor, colorSwatch, btnPickColor, btnResetColor });
        tblEnv.Controls.Add(CreateLabel(T("site_dlg.color_label")), 0, 1); tblEnv.Controls.Add(colorPanel, 1, 1);
        tabEnv.Controls.Add(tblEnv);

        var tabProtect = new TabPage(T("site_dlg.tab_protect")) { BackColor = _theme.BgPanel, ForeColor = _theme.TextPrimary, Padding = new Padding(12) };
        var tblProt = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = true };
        tblProt.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); tblProt.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var cmbProtect = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, BackColor = _theme.BgInput, ForeColor = _theme.TextPrimary };
        cmbProtect.Items.AddRange(new object[] { T("protect.normal"), T("protect.strict_confirm"), T("protect.read_only") });
        cmbProtect.SelectedIndex = Math.Clamp((int)_editProtectionLevel, 0, 2);
        tblProt.Controls.Add(CreateLabel(T("site_dlg.protect_label")), 0, 0); tblProt.Controls.Add(cmbProtect, 1, 0);
        var chkReqBk = new CheckBox { Text = T("site_dlg.require_backup"), AutoSize = true, Checked = _editRequireBackupOnOverwrite, Margin = new Padding(0, 10, 0, 8) };
        tblProt.Controls.Add(chkReqBk, 0, 1); tblProt.SetColumnSpan(chkReqBk, 2);
        var cmbUploadMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, BackColor = _theme.BgInput, ForeColor = _theme.TextPrimary };
        cmbUploadMode.Items.AddRange(new object[] { T("upload_mode.standard_safe"), T("upload_mode.strict_safe"), T("upload_mode.direct_overwrite_fast") });
        cmbUploadMode.SelectedIndex = Math.Clamp((int)_editUploadTransferMode, 0, 2);
        tblProt.Controls.Add(CreateLabel(T("site_dlg.upload_mode_label")), 0, 2); tblProt.Controls.Add(cmbUploadMode, 1, 2);
        var lblDirectWarn = new Label { Text = T("site_dlg.direct_overwrite_warn"), AutoSize = true, MaximumSize = new Size(ScaleDpi(540), 0), ForeColor = _theme.AccentWarning, Margin = new Padding(0, 4, 0, 4), Visible = cmbUploadMode.SelectedIndex == 2 };
        tblProt.Controls.Add(lblDirectWarn, 0, 3); tblProt.SetColumnSpan(lblDirectWarn, 2);
        void SyncDirectModeUi()
        {
            bool allowDirect = cmbProtect.SelectedIndex == 0;
            if (!allowDirect && cmbUploadMode.SelectedIndex == 2) cmbUploadMode.SelectedIndex = 1;
            cmbUploadMode.Enabled = true;
            lblDirectWarn.Visible = allowDirect && cmbUploadMode.SelectedIndex == 2;
        }
        cmbProtect.SelectedIndexChanged += (_, _) => SyncDirectModeUi();
        cmbUploadMode.SelectedIndexChanged += (_, _) => SyncDirectModeUi();
        SyncDirectModeUi();
        var lblProtNote = new Label { Text = T("site_dlg.protect_notice"), AutoSize = true, MaximumSize = new Size(ScaleDpi(540), 0), ForeColor = _theme.TextSecondary, Margin = new Padding(0, 6, 0, 0) };
        tblProt.Controls.Add(lblProtNote, 0, 4); tblProt.SetColumnSpan(lblProtNote, 2);
        tabProtect.Controls.Add(tblProt);
        AttachDialogWrapTracking(dlg, tabProtect, chkReqBk, lblDirectWarn, lblProtNote);

        var tabWs = new TabPage(T("site_dlg.tab_workspace")) { BackColor = _theme.BgPanel, ForeColor = _theme.TextPrimary, Padding = new Padding(12) };
        var tblWs = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = true };
        tblWs.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); tblWs.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var cmbLocalWs = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, BackColor = _theme.BgInput, ForeColor = _theme.TextPrimary };
        cmbLocalWs.Items.AddRange(new object[] { T("ws.unrestricted"), T("ws.warn"), T("ws.block") });
        cmbLocalWs.SelectedIndex = Math.Clamp((int)_editLocalWorkspaceMode, 0, 2);
        tblWs.Controls.Add(CreateLabel(T("site_dlg.local_ws_mode")), 0, 0); tblWs.Controls.Add(cmbLocalWs, 1, 0);

        var lstLocalDirs = new ListBox { Height = 92, Dock = DockStyle.Fill, BackColor = _theme.BgList, ForeColor = _theme.TextPrimary };
        foreach (var d in _editAllowedLocalWorkspaceDirs) if (!string.IsNullOrWhiteSpace(d)) lstLocalDirs.Items.Add(d.Trim());
        var lblWsDirs = CreateLabel(T("site_dlg.local_ws_extra"));
        tblWs.Controls.Add(lblWsDirs, 0, 1); tblWs.SetColumnSpan(lblWsDirs, 2);
        tblWs.Controls.Add(lstLocalDirs, 0, 2); tblWs.SetColumnSpan(lstLocalDirs, 2);

        var wsBtnBar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        var btnAddCurrentLocal = CreateButton(T("site_dlg.add_current_local_btn"), padH: 8);
        var btnAddWsDir = CreateButton(T("site_dlg.add_folder_btn"), padH: 8);
        var btnRemWsDir = CreateButton(T("site_dlg.remove_folder_btn"), padH: 8);
        ThemeManager.StyleButton(btnAddCurrentLocal, _theme); ThemeManager.StyleButton(btnAddWsDir, _theme); ThemeManager.StyleButton(btnRemWsDir, _theme);
        btnAddCurrentLocal.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_currentLocalPath))
            {
                string curL = _currentLocalPath.Trim();
                if (!lstLocalDirs.Items.Cast<string>().Any(x => string.Equals(x, curL, StringComparison.OrdinalIgnoreCase)))
                    lstLocalDirs.Items.Add(curL);
            }
        };
        btnAddWsDir.Click += (_, _) =>
        {
            using var fbd = new FolderBrowserDialog { SelectedPath = Directory.Exists(_currentLocalPath) ? _currentLocalPath : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
            if (fbd.ShowDialog(dlg) == DialogResult.OK && !string.IsNullOrWhiteSpace(fbd.SelectedPath))
            {
                string picked = fbd.SelectedPath.Trim();
                if (!lstLocalDirs.Items.Cast<string>().Any(x => string.Equals(x, picked, StringComparison.OrdinalIgnoreCase)))
                    lstLocalDirs.Items.Add(picked);
            }
        };
        btnRemWsDir.Click += (_, _) => { if (lstLocalDirs.SelectedIndex >= 0) lstLocalDirs.Items.RemoveAt(lstLocalDirs.SelectedIndex); };
        wsBtnBar.Controls.AddRange(new Control[] { btnAddCurrentLocal, btnAddWsDir, btnRemWsDir });
        tblWs.Controls.Add(wsBtnBar, 0, 3); tblWs.SetColumnSpan(wsBtnBar, 2);

        var cmbRemoteWs = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, BackColor = _theme.BgInput, ForeColor = _theme.TextPrimary };
        cmbRemoteWs.Items.AddRange(new object[] { T("ws.unrestricted"), T("ws.warn"), T("ws.block") });
        cmbRemoteWs.SelectedIndex = Math.Clamp((int)_editRemoteWorkspaceMode, 0, 2);
        tblWs.Controls.Add(CreateLabel(T("site_dlg.remote_ws_mode")), 0, 4); tblWs.Controls.Add(cmbRemoteWs, 1, 4);

        var lblRemRoot = CreateLabel(T("site_dlg.remote_ws_root_label"));
        tblWs.Controls.Add(lblRemRoot, 0, 5); tblWs.SetColumnSpan(lblRemRoot, 2);
        var remRootRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, RowCount = 1 };
        remRootRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); remRootRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        remRootRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var txtRemoteWsRoot = new TextBox { Dock = DockStyle.Fill, Text = _editRemoteWorkspaceRoot, BackColor = _theme.BgInput, ForeColor = _theme.TextPrimary };
        var btnSetCurRem = CreateButton(T("site_dlg.set_current_remote_btn"), padH: 8);
        ThemeManager.StyleButton(btnSetCurRem, _theme);
        btnSetCurRem.Click += (_, _) =>
        {
            string curR = string.IsNullOrWhiteSpace(_txtRemotePath.Text) ? "/" : _txtRemotePath.Text.Trim();
            txtRemoteWsRoot.Text = FtpTransferEngine.NormalizeRemotePath(curR);
        };
        remRootRow.Controls.Add(txtRemoteWsRoot, 0, 0); remRootRow.Controls.Add(btnSetCurRem, 1, 0);
        tblWs.Controls.Add(remRootRow, 0, 6); tblWs.SetColumnSpan(remRootRow, 2);
        tabWs.Controls.Add(tblWs);

        var tabCmp = new TabPage(T("site_dlg.tab_compare")) { BackColor = _theme.BgPanel, ForeColor = _theme.TextPrimary, Padding = new Padding(12) };
        var tblCmp = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = true };
        tblCmp.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); tblCmp.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var chkSyncDef = new CheckBox { Text = T("site_dlg.sync_default"), AutoSize = true, Checked = _editEnableSyncBrowsing, Margin = new Padding(0, 4, 0, 10) };
        tblCmp.Controls.Add(chkSyncDef, 0, 0); tblCmp.SetColumnSpan(chkSyncDef, 2);

        var cmbCaseMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, Enabled = !isS3Selected, BackColor = _theme.BgInput, ForeColor = _theme.TextPrimary };
        cmbCaseMode.Items.AddRange(new object[] { T("case_mode.auto"), T("case_mode.sensitive"), T("case_mode.insensitive") });
        cmbCaseMode.SelectedIndex = isS3Selected ? (int)FilenameCaseSensitivityMode.CaseSensitive : Math.Clamp((int)_editFilenameCaseSensitivity, 0, 2);
        tblCmp.Controls.Add(CreateLabel(T("site_dlg.case_mode_label")), 0, 1); tblCmp.Controls.Add(cmbCaseMode, 1, 1);
        if (isS3Selected)
        {
            var lblS3Note = new Label { Text = T("site_dlg.s3_case_locked_note"), AutoSize = true, MaximumSize = new Size(ScaleDpi(540), 0), ForeColor = _theme.AccentWarning, Margin = new Padding(0, 6, 0, 0) };
            tblCmp.Controls.Add(lblS3Note, 0, 2); tblCmp.SetColumnSpan(lblS3Note, 2);
        }
        tabCmp.Controls.Add(tblCmp);
        AttachDialogWrapTracking(dlg, tabCmp, chkSyncDef);

        tabs.TabPages.AddRange(new[] { tabEnv, tabProtect, tabWs, tabCmp });

        var footer = CreateDialogButtonPanel(new Padding(0, ScaleDpi(10), 0, ScaleDpi(2)), _theme.BgPanel);
        var btnCancel = CreateDialogButton(T("common.cancel"), padH: 14); btnCancel.DialogResult = DialogResult.Cancel; ThemeManager.StyleButton(btnCancel, _theme);
        var btnApplyOnly = CreateDialogButton(T("site_dlg.apply_unsaved_btn"), padH: 12); ThemeManager.StyleButton(btnApplyOnly, _theme);
        var btnApplySave = CreateDialogButton(T("site_dlg.apply_and_save_btn"), bold: true, padH: 14); ThemeManager.StyleButton(btnApplySave, _theme, _theme.AccentPrimary);

        bool TryValidateAndCommit(bool saveNow)
        {
            string cText = txtColor.Text.Trim();
            if (!string.IsNullOrEmpty(cText) && !ServerProtectionHelper.IsValidHexColor(cText))
            {
                tabs.SelectedTab = tabEnv;
                MessageBox.Show(dlg, T("site_dlg.invalid_color"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            var chosenLocalWsMode = (WorkspaceBoundaryMode)Math.Clamp(cmbLocalWs.SelectedIndex, 0, 2);
            var chosenRemoteWsMode = (WorkspaceBoundaryMode)Math.Clamp(cmbRemoteWs.SelectedIndex, 0, 2);
            var parsedDirs = lstLocalDirs.Items.Cast<string>().Select(x => x.Trim()).Where(x => !string.IsNullOrEmpty(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            string enteredRemoteWsRoot = txtRemoteWsRoot.Text.Trim();
            if (chosenLocalWsMode != WorkspaceBoundaryMode.Unrestricted && !ServerProtectionHelper.HasValidLocalWorkspaceRoots(parsedDirs))
            {
                tabs.SelectedTab = tabWs;
                MessageBox.Show(dlg, T("site_dlg.workspace_root_required"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            if (chosenRemoteWsMode != WorkspaceBoundaryMode.Unrestricted && string.IsNullOrWhiteSpace(enteredRemoteWsRoot))
            {
                tabs.SelectedTab = tabWs;
                MessageBox.Show(dlg, T("site_dlg.remote_ws_root_required"), "FTPDX", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            _editEnv = (ServerEnvironmentKind)Math.Clamp(cmbEnv.SelectedIndex, 0, 4);
            _editAccentColorHex = string.IsNullOrEmpty(cText) ? "" : cText.ToUpperInvariant();
            _editProtectionLevel = (ServerProtectionLevel)Math.Clamp(cmbProtect.SelectedIndex, 0, 2);
            _editRequireBackupOnOverwrite = chkReqBk.Checked;
            var chosenUploadMode = (UploadTransferMode)Math.Clamp(cmbUploadMode.SelectedIndex, 0, 2);
            _editUploadTransferMode = (cmbProtect.SelectedIndex != 0 && chosenUploadMode == UploadTransferMode.DirectOverwriteFast)
                ? UploadTransferMode.StandardSafe
                : chosenUploadMode;
            _editEnableSyncBrowsing = chkSyncDef.Checked;
            _editLocalWorkspaceMode = chosenLocalWsMode;
            _editAllowedLocalWorkspaceDirs = parsedDirs;
            _editRemoteWorkspaceMode = chosenRemoteWsMode;
            _editRemoteWorkspaceRoot = string.IsNullOrWhiteSpace(enteredRemoteWsRoot) ? "" : FtpTransferEngine.NormalizeRemotePath(enteredRemoteWsRoot);
            _editFilenameCaseSensitivity = isS3Selected ? FilenameCaseSensitivityMode.CaseSensitive : (FilenameCaseSensitivityMode)Math.Clamp(cmbCaseMode.SelectedIndex, 0, 2);
            _hasUnsavedSiteProtectionChanges = true;
            UpdateSiteProtectionButtonLabel();
            dlg.DialogResult = DialogResult.OK;
            dlg.Close();
            if (saveNow) SaveCurrentBookmark();
            return true;
        }

        btnApplyOnly.Click += (_, _) => TryValidateAndCommit(saveNow: false);
        btnApplySave.Click += (_, _) => TryValidateAndCommit(saveNow: true);
        footer.Controls.Add(btnCancel); footer.Controls.Add(btnApplyOnly); footer.Controls.Add(btnApplySave);
        dlg.Controls.Add(tabs); dlg.Controls.Add(footer); dlg.Controls.Add(lblHdr); dlg.CancelButton = btnCancel;
        dlg.ShowDialog(this);
    }
}

