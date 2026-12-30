using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FluentFTP;
using FTPDX.Desktop.Models;

namespace FTPDX.Desktop;

public sealed class MainWindow : Window
{
    private const string AppVersion = "2.7.40";

    private readonly FtpTransferEngine _engine = new();
    private readonly AppSettings _settings;
    private DesktopTheme _theme;
    private List<FtpBookmark> _bookmarks = new();
    private List<FtpBookmark> _filteredBookmarks = new();
    private List<FailedTransferItem> _failedItems = new();
    private FtpListItem[] _cachedRemoteItems = Array.Empty<FtpListItem>();

    private readonly ObservableCollection<LocalPaneItem> _localItems = new();
    private readonly ObservableCollection<RemotePaneItem> _remoteItems = new();
    private readonly ObservableCollection<FailedPaneItem> _failedViewItems = new();

    private string _currentLocalDir = "";
    private string _currentRemotePath = "/";
    private bool _remoteListValid;
    private string _remoteLoadedSessionId = "";
    private string _remoteLoadedPath = "";
    private bool _isConnecting;
    private bool _isDisconnecting;
    private MenuItem? _miConnect;
    private MenuItem? _miDisconnect;
    private NativeMenuItem? _nativeConnect;
    private NativeMenuItem? _nativeDisconnect;
    private bool _isTransferring;
    private bool _isRemoteMutationRunning;
    private bool _isRecoveryOperationRunning;
    private CancellationTokenSource? _onDemandRecoveryCts;
    private bool _suppressBookmarkSelect;
    private bool _suppressLanguageSelect;
    private bool _suppressItemCheckEvents;
    private string _loadedBookmarkName = "";
    private string _loadedBookmarkPlainPassword = "";
    private string _loadedBookmarkEncryptedPassword = "";
    private bool _loadedBookmarkPasswordDecryptOk = true;
    private string _loadedBookmarkPlainS3Token = "";
    private string _loadedBookmarkEncryptedS3Token = "";
    private bool _loadedBookmarkS3TokenDecryptOk = true;
    private int _remoteLoadSeq;
    private int _connectOpSeq;

    private bool IsConnectionTransitioning => _isConnecting || _isDisconnecting;

    private bool _isLocalZipExtracting;
    private bool IsAnyOperationBusy
        => _isConnecting || _isDisconnecting || _isTransferring || _isRemoteMutationRunning || _isRecoveryOperationRunning || _isLocalZipExtracting;

    private bool IsRemoteViewBoundToActiveSession()
        => _engine.IsConfigured &&
           !IsConnectionTransitioning &&
           _remoteListValid &&
           !string.IsNullOrEmpty(_remoteLoadedSessionId) &&
           !string.IsNullOrEmpty(_remoteLoadedPath) &&
           string.Equals(_remoteLoadedSessionId, _engine.ActiveSessionId, StringComparison.Ordinal);

    private bool CanStartRemoteTransferOrMutation()
        => TransferSessionGuard.CanStartRemoteOperation(
            _engine.IsConfigured,
            _isConnecting,
            _isDisconnecting,
            _remoteListValid,
            _remoteLoadedSessionId,
            _engine.ActiveSessionId,
            _remoteLoadedPath,
            _isTransferring,
            _isRemoteMutationRunning,
            _isRecoveryOperationRunning);

    private void InvalidateRemoteView(bool resetPathInput = false)
    {
        Interlocked.Increment(ref _remoteLoadSeq);
        _remoteListValid = false;
        _remoteLoadedSessionId = "";
        _remoteLoadedPath = "";
        _cachedRemoteItems = Array.Empty<FtpListItem>();
        _remoteItems.Clear();
        if (resetPathInput)
        {
            _currentRemotePath = "/";
            _txtRemotePath.Text = "/";
        }
        UpdateRemoteSummary();
    }
    private CancellationTokenSource? _transferCts;
    private CancellationTokenSource? _remoteMutationCts;
    private DateTime _transferStartedUtc;
    private ProtocolAdvancedOptions _advancedOptions = new("", "/", "", "ap-northeast-1", false, false, "");
    // v2.7.40 (P1-01): Windows / macOS・Linux 共通の明示設定状態管理（ポート・WebDAVベースパス・S3 HTTP）
    private readonly FtpTransferEngine.ConnectionUiExplicitState _connExplicitState = new();
    private bool _suppressPortExplicitTracking;
    private string _localSortColumn = "modified";
    private bool _localSortAsc = false;
    private bool _suppressAutoCheckFromCheckboxClick;
    private bool _isApplyingAutoSelectionCheck;
    private readonly HashSet<string> _autoCheckedLocalPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _autoCheckedRemotePaths = new(StringComparer.Ordinal);
    private string _remoteSortColumn = "name";
    private bool _remoteSortAsc = true;
    private bool _passwordVisible;

    // Top controls
    private readonly DockPanel _rootDock = new();
    private Menu _menuBar = null!;
    private Border _bookmarkBar = null!;
    private Border _connBar = null!;
    private Border _actionBar = null!;
    private Border _statusBar = null!;
    private Border _localBannerBorder = null!;
    private Border _remoteBannerBorder = null!;

    private ComboBox _cmbBookmarks = null!;
    private TextBox _txtBookmarkSearch = null!;
    private TextBlock _lblBookmarkCount = null!;
    private ComboBox _cmbProtocol = null!;
    private TextBox _txtHost = null!;
    private NumericUpDown _nudPort = null!;
    private TextBox _txtUser = null!;
    private TextBox _txtPass = null!;
    private Button _btnPassToggle = null!;
    private CheckBox _chkAllowInvalidCert = null!;
    private Button _btnProtoAdvanced = null!;
    private Button _btnConnect = null!;
    private Button _btnDisconnect = null!;
    private TextBlock _lblConnBadge = null!;
    private Button _btnThemeLight = null!;
    private Button _btnThemeDark = null!;
    private ComboBox _cmbLanguage = null!;

    private readonly PaneColumnWidthsState _localColWidths = new();
    private readonly PaneColumnWidthsState _remoteColWidths = new();
    private readonly List<(Button Btn, string Key)> _columnHeaderButtons = new();
    private MenuItem _ctxLocalUpload = null!;
    private MenuItem _ctxLocalClearSel = null!;
    private MenuItem _ctxLocalExtractZip = null!;
    private MenuItem _ctxLocalDelete = null!;
    private MenuItem _ctxLocalMkdir = null!;
    private MenuItem _ctxLocalExplorer = null!;
    private MenuItem _ctxLocalRefresh = null!;
    private MenuItem _ctxRemoteDownload = null!;
    private MenuItem _ctxRemoteClearSel = null!;
    private MenuItem _ctxRemoteRename = null!;
    private MenuItem _ctxRemoteChmod = null!;
    private MenuItem _ctxRemoteDelete = null!;
    private MenuItem _ctxRemoteCopyPath = null!;
    private MenuItem _ctxRemoteMkdir = null!;
    private MenuItem _ctxRemoteRefresh = null!;

    // Local pane controls
    private TextBlock _lblLocalBanner = null!;
    private TextBox _txtLocalPath = null!;
    private Button _btnLocalSelAll = null!;
    private Button _btnLocalClearSel = null!;
    private ListBox _lvLocal = null!;
    private TextBlock _lblLocalSummary = null!;

    // Remote pane controls
    private TextBlock _lblRemoteBanner = null!;
    private TextBox _txtRemotePath = null!;
    private TextBox _txtLocalSearch = null!;
    private TextBox _txtRemoteSearch = null!;
    private Button _btnSiteProtection = null!;
    private CheckBox _chkDiffHighlight = null!;
    private ComboBox _cmbDiffFilter = null!;
    private CheckBox _chkSyncBrowse = null!;
    private CheckBox _chkShowHidden = null!;
    private Border _diffLegendBorder = null!;
    private WrapPanel _diffLegendPanel = null!;

    private List<LocalPaneItem> _cachedLocalItems = new();
    private readonly HashSet<string> _checkedLocalPaths = new(StringComparer.Ordinal);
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

    private Button _btnBookmarkManage = null!;
    private MenuItem _miBmManageDelete = null!;
    private MenuItem _miBmManageImport = null!;
    private MenuItem _miBmManageExport = null!;
    private TextBlock _lblSecurityFlags = null!;
    private Border _sessionStripBorder = null!;
    private Border _sessionAccentDot = null!;
    private TextBlock _lblSessionStripMain = null!;
    private Button _btnSessionPendingRecovery = null!;
    private PendingRecoveryBadgeState _cachedPendingRecoveryState = new(PendingRecoveryCheckStatus.Unknown, 0);
    private int _pendingRecoveryCheckSeq = 0;
    private Button _btnTransferSettingsToggle = null!;
    private TextBlock _lblTransferSummary = null!;
    private Border _transferSettingsBorder = null!;
    private Border _viewCompareBar = null!;
    private Button _btnDiffLegendToggle = null!;
    private TextBlock _lblDiffCompactSummary = null!;
    private Grid _mainVerticalGrid = null!;
    private GridSplitter _bottomRowSplitter = null!;
    private TabControl _bottomTabs = null!;
    private Button _btnToggleBottomLog = null!;
    private Button _btnFailedAlertBadge = null!;
    private bool _isBottomLogCollapsed = false;
    private double _savedBottomPanelHeight = AppSettings.DefaultBottomPanelHeight;
    private Button _btnRemoteSelAll = null!;
    private Button _btnRemoteClearSel = null!;
    private ListBox _lvRemote = null!;
    private TextBlock _lblRemoteSummary = null!;

    // Action bar controls
    private Button _btnUpload = null!;
    private Button _btnDownload = null!;
    private Button _btnPreview = null!;
    private Button _btnCancel = null!;
    private CheckBox _chkAutoTurbo = null!;
    private CheckBox _chkAutoCompression = null!;
    private CheckBox _chkAutoPipeline = null!;
    private CheckBox _chkAutoCommand2 = null!;
    private CheckBox _chkConfirmBeforeUpload = null!;
    private CheckBox _chkAutoRecoveryStrict = null!;
    private NumericUpDown _nudWorkers = null!;
    private int _lastConfirmedWorkers = TransferConcurrencyPolicy.DefaultWorkers;
    private bool _suppressWorkersWarn = false;
    private CheckBox _chkFilter = null!;
    private TextBox _txtFilter = null!;
    private CheckBox _chkSkipSame = null!;
    private CheckBox _chkUploadBackup = null!;
    private TextBox _txtUploadBackupDir = null!;
    private Button _btnRemoteArchive = null!;
    private Button _btnOpenBackupDir = null!;
    private Button _btnOpenTrashDir = null!;
    private Button _btnPendingRecovery = null!;

    // Bottom log / failed / progress / status controls
    private ProgressBar _progressBar = null!;
    private TextBlock _lblProgress = null!;
    private TextBox _txtLog = null!;
    private TabItem _tabLog = null!;
    private TabItem _tabFailed = null!;
    private ListBox _lvFailed = null!;
    private Button _btnRetryFailed = null!;
    private TextBlock _lblStatusConn = null!;
    private TextBlock _lblStatusHost = null!;
    private TextBlock _lblStatusHint = null!;

    private readonly StringBuilder _logBuffer = new();
    private bool _closingConfirmed;
    private bool _keyFileNoticeShown;

    private static string T(string key) => LocalizationManager.T(key);
    private static string T(string key, params object[] args) => LocalizationManager.T(key, args);

    public MainWindow(AppSettings settings)
    {
        _settings = settings;
        _engine.EnableDetailedPerformanceLog = _settings.EnableDetailedPerformanceLog;
        _engine.ApplyTransferSettings(_settings);
        _engine.AutoRecoveryMode = _settings.AutoRecoveryMode;
        _engine.EnableAutoRecoveryCircuitBreaker = _settings.EnableAutoRecoveryCircuitBreaker;
        _engine.EnableAutoReevaluateManualReview = _settings.EnableAutoReevaluateManualReview;
        _theme = DesktopTheme.FromName(settings.ThemeName);
        _theme.ApplyToApplication();

        Width = Math.Clamp(settings.WindowWidth, 960, 2560);
        Height = Math.Clamp(settings.WindowHeight, 640, 1600);
        MinWidth = 960;
        MinHeight = 620;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var appIcon = DesktopBranding.LoadWindowIcon();
        if (appIcon != null) Icon = appIcon;

        _engine.ConnectionStateChanged += state => Dispatcher.UIThread.Post(() => UpdateConnectionBadge(state));

        BuildLayout();
        ApplyTheme();
        ApplyLocalizedTexts();
        LoadInitialState();
        LogActiveCredentialStorageLocation();

        Closing += OnWindowClosing;
    }

    private void BuildLayout()
    {
        _rootDock.LastChildFill = true;

        // 1. Menu Bar (+ macOS NativeMenu)
        _menuBar = BuildMenuBar();
        DockPanel.SetDock(_menuBar, Dock.Top);
        _rootDock.Children.Add(_menuBar);
        InstallNativeMenuIfMacOs();

        // 2. Bookmark Bar
        _bookmarkBar = BuildBookmarkBar();
        DockPanel.SetDock(_bookmarkBar, Dock.Top);
        _rootDock.Children.Add(_bookmarkBar);

        _isBottomLogCollapsed = _settings.CollapseBottomLogPanel;
        _savedBottomPanelHeight = AppSettings.NormalizeBottomPanelHeight(_settings.BottomPanelHeight);

        _connBar = BuildConnectionBar();
        DockPanel.SetDock(_connBar, Dock.Top);
        _rootDock.Children.Add(_connBar);

        _sessionStripBorder = BuildSessionStrip();
        DockPanel.SetDock(_sessionStripBorder, Dock.Top);
        _rootDock.Children.Add(_sessionStripBorder);

        _actionBar = BuildActionBar();
        DockPanel.SetDock(_actionBar, Dock.Top);
        _rootDock.Children.Add(_actionBar);

        _statusBar = BuildStatusBar();
        DockPanel.SetDock(_statusBar, Dock.Bottom);
        _rootDock.Children.Add(_statusBar);

        _mainVerticalGrid = new Grid
        {
            RowDefinitions = RowDefinitions.Parse(_isBottomLogCollapsed ? "*,0,Auto" : $"*,6,{(int)_savedBottomPanelHeight}"),
            Margin = new Thickness(8, 5, 8, 4)
        };

        var dualPanes = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,6,*") };
        var localPane = BuildLocalPane();
        var paneSplitter = new GridSplitter { ResizeDirection = GridResizeDirection.Columns, Background = Brushes.Transparent };
        var remotePane = BuildRemotePane();
        Grid.SetColumn(localPane, 0); Grid.SetColumn(paneSplitter, 1); Grid.SetColumn(remotePane, 2);
        dualPanes.Children.Add(localPane); dualPanes.Children.Add(paneSplitter); dualPanes.Children.Add(remotePane);

        _bottomRowSplitter = new GridSplitter { ResizeDirection = GridResizeDirection.Rows, Background = Brushes.Transparent, IsVisible = !_isBottomLogCollapsed };
        var bottomPanel = BuildBottomPanel();
        Grid.SetRow(dualPanes, 0); Grid.SetRow(_bottomRowSplitter, 1); Grid.SetRow(bottomPanel, 2);
        _mainVerticalGrid.Children.Add(dualPanes); _mainVerticalGrid.Children.Add(_bottomRowSplitter); _mainVerticalGrid.Children.Add(bottomPanel);
        _rootDock.Children.Add(_mainVerticalGrid);
        Content = _rootDock;

        // Global shortcuts
        KeyDown += OnGlobalKeyDown;
    }

    private Menu BuildMenuBar()
    {
        var menu = new Menu();
        PopulateMenuItems(menu);
        return menu;
    }

    private void PopulateMenuItems(Menu menu)
    {
        menu.Items.Clear();

        var mConn = new MenuItem { Header = CleanMnemonic(T("menu.conn")) };
        _miConnect = MakeMenuItem("menu.conn.connect", async () => await ConnectAsync());
        _miDisconnect = MakeMenuItem("menu.conn.disconnect", async () => await DisconnectAsync());
        mConn.Items.Add(_miConnect);
        mConn.Items.Add(_miDisconnect);
        mConn.Items.Add(new Separator());
        mConn.Items.Add(MakeMenuItem("menu.conn.save_bm", async () => await SaveCurrentBookmarkAsync()));
        mConn.Items.Add(MakeMenuItem("menu.conn.del_bm", async () => await DeleteSelectedBookmarkAsync()));
        mConn.Items.Add(new Separator());
        mConn.Items.Add(MakeMenuItem("menu.conn.import_ini", async () => await ImportIniWorkflowAsync()));
        mConn.Items.Add(MakeMenuItem("menu.conn.export_ini", async () => await ExportIniWorkflowAsync()));
        mConn.Items.Add(new Separator());
        mConn.Items.Add(MakeMenuItem("menu.conn.sftp_known_hosts", async () => await DesktopDialogs.ShowSftpKnownHostsDialogAsync(this, _theme)));
        mConn.Items.Add(new Separator());
        mConn.Items.Add(MakeMenuItem("menu.conn.exit", () => Close()));

        var mCmd = new MenuItem { Header = CleanMnemonic(T("menu.cmd")) };
        mCmd.Items.Add(MakeMenuItem("menu.cmd.upload", async () => await StartUploadAsync()));
        mCmd.Items.Add(MakeMenuItem("menu.cmd.download", async () => await StartDownloadAsync()));
        mCmd.Items.Add(MakeMenuItem("menu.cmd.preview", async () => await StartPreviewAsync()));
        mCmd.Items.Add(MakeMenuItem("menu.cmd.cancel", CancelTransfer));
        mCmd.Items.Add(new Separator());
        mCmd.Items.Add(MakeMenuItem("menu.cmd.retry", async () => await RetryFailedAsync()));
        mCmd.Items.Add(MakeMenuItem("menu.cmd.mkdir", async () => await CreateRemoteFolderAsync()));
        mCmd.Items.Add(new Separator());
        string overwriteConfirmPrefix = !_settings.AlwaysOverwriteOnUpload ? "✓ " : "";
        var miConfirmOverwrite = new MenuItem { Header = overwriteConfirmPrefix + CleanMnemonic(T("menu.cmd.confirm_overwrite")) };
        miConfirmOverwrite.Click += (_, _) => ToggleConfirmOverwriteOnUpload();
        mCmd.Items.Add(miConfirmOverwrite);
        mCmd.Items.Add(new Separator());
        mCmd.Items.Add(MakeMenuItem("menu.cmd.open_backup_dir", OpenUploadBackupFolder));
        mCmd.Items.Add(MakeMenuItem("menu.cmd.remote_archive_settings", async () => await OpenRemoteArchiveSettingsAsync()));
        mCmd.Items.Add(MakeMenuItem("menu.cmd.remote_archive_open_trash", async () => await OpenRemoteArchiveTrashFolderAsync()));
        mCmd.Items.Add(MakeMenuItem("menu.cmd.pending_recovery", async () => await OpenPendingRecoveryAsync()));
        mCmd.Items.Add(MakeMenuItem("menu.cmd.run_auto_recovery", async () => await RunOnDemandAutoRecoveryFromUiAsync()));
        mCmd.Items.Add(new Separator());
        mCmd.Items.Add(MakeMenuItem("menu.cmd.reset_auto_turbo_cap", () =>
        {
            _engine.ResetLearnedConcurrencyCaps();
            EnqueueLog("[⚡ Auto-Turbo] サーバー別の学習済み並列上限キャッシュをリセットしました。");
            UpdateProgressText(T("status.auto_turbo_cap_reset"));
        }));
        mCmd.Items.Add(MakeMenuItem("menu.cmd.export_perf_report", async () => await ExportLastPerformanceReportAsync()));

        var mView = new MenuItem { Header = CleanMnemonic(T("menu.view")) };
        mView.Items.Add(MakeMenuItem("menu.view.refresh_all", async () => await RefreshAllAsync()));
        mView.Items.Add(MakeMenuItem("menu.view.open_explorer", () => OpenInOsFileManager(_currentLocalDir)));
        mView.Items.Add(new Separator());
        mView.Items.Add(MakeMenuItem("menu.view.theme_light", () => SwitchTheme("Light")));
        mView.Items.Add(MakeMenuItem("menu.view.theme_dark", () => SwitchTheme("Dark")));
        mView.Items.Add(new Separator());
        mView.Items.Add(MakeMenuItem("lang.add_file", async () => await ImportLanguageWorkflowAsync()));
        mView.Items.Add(MakeMenuItem("lang.export_template", async () => await ExportLanguageTemplateWorkflowAsync()));
        mView.Items.Add(new Separator());
        string startupPrefix = StartupManager.IsStartupEnabled() ? "✓ " : "";
        var miStartup = new MenuItem { Header = startupPrefix + CleanMnemonic(T("menu.view.run_at_startup")) };
        miStartup.Click += async (_, _) => await ToggleStartupAsync();
        mView.Items.Add(miStartup);
        mView.Items.Add(MakeMenuItem("menu.view.transfer_settings", () => SetTransferSettingsExpanded(!_settings.ExpandTransferSettings, persist: true)));
        mView.Items.Add(MakeMenuItem("menu.view.bottom_log", () => SetBottomLogCollapsed(!_isBottomLogCollapsed, persist: true)));
        mView.Items.Add(new Separator());
        string perfLogPrefix = _settings.EnableDetailedPerformanceLog ? "✓ " : "";
        var miDetailedPerf = new MenuItem { Header = perfLogPrefix + CleanMnemonic(T("menu.view.detailed_perf_log")) };
        miDetailedPerf.Click += (_, _) =>
        {
            _settings.EnableDetailedPerformanceLog = !_settings.EnableDetailedPerformanceLog;
            _engine.EnableDetailedPerformanceLog = _settings.EnableDetailedPerformanceLog;
            AppSettingsManager.Save(_settings);
            PopulateMenuItems(_menuBar);
            UpdateProgressText(T("status.detailed_perf_log_changed", _settings.EnableDetailedPerformanceLog ? "ON" : "OFF"));
        };
        mView.Items.Add(miDetailedPerf);
        mView.Items.Add(MakeMenuItem("menu.view.clear_log", ClearLog));

        var mHelp = new MenuItem { Header = CleanMnemonic(T("menu.help")) };
        mHelp.Items.Add(MakeMenuItem("menu.help.guide", async () => await DesktopDialogs.ShowBrandedInfoDialogAsync(this, T("help.title"), T("help.body"), _theme, width: 620, height: 460)));
        mHelp.Items.Add(MakeMenuItem("menu.help.about", async () => await DesktopDialogs.ShowBrandedInfoDialogAsync(this, T("app.about_title"), T("app.about_body", $"v{AppVersion}"), _theme, width: 540, height: 340)));

        menu.Items.Add(mConn);
        menu.Items.Add(mCmd);
        menu.Items.Add(mView);
        menu.Items.Add(mHelp);
    }

    private void InstallNativeMenuIfMacOs()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var nm = new NativeMenu();
        var mFile = new NativeMenuItem(CleanMnemonic(T("menu.conn"))) { Menu = new NativeMenu() };
        _nativeConnect = new NativeMenuItem(T("menu.conn.connect")); _nativeConnect.Click += async (_, _) => await ConnectAsync();
        _nativeDisconnect = new NativeMenuItem(T("menu.conn.disconnect")); _nativeDisconnect.Click += async (_, _) => await DisconnectAsync();
        var iConn = _nativeConnect;
        var iDisc = _nativeDisconnect;
        var iImp = new NativeMenuItem(T("menu.conn.import_ini")); iImp.Click += async (_, _) => await ImportIniWorkflowAsync();
        var iExp = new NativeMenuItem(T("menu.conn.export_ini")); iExp.Click += async (_, _) => await ExportIniWorkflowAsync();
        var iSsh = new NativeMenuItem(CleanMnemonic(T("menu.conn.sftp_known_hosts"))); iSsh.Click += async (_, _) => await DesktopDialogs.ShowSftpKnownHostsDialogAsync(this, _theme);
        mFile.Menu.Items.Add(iConn);
        mFile.Menu.Items.Add(iDisc);
        mFile.Menu.Items.Add(new NativeMenuItemSeparator());
        mFile.Menu.Items.Add(iImp);
        mFile.Menu.Items.Add(iExp);
        mFile.Menu.Items.Add(new NativeMenuItemSeparator());
        mFile.Menu.Items.Add(iSsh);
        nm.Items.Add(mFile);

        var mCmd = new NativeMenuItem(CleanMnemonic(T("menu.cmd"))) { Menu = new NativeMenu() };
        var iUp = new NativeMenuItem(T("menu.cmd.upload")); iUp.Click += async (_, _) => await StartUploadAsync();
        var iDl = new NativeMenuItem(T("menu.cmd.download")); iDl.Click += async (_, _) => await StartDownloadAsync();
        var iPr = new NativeMenuItem(T("menu.cmd.preview")); iPr.Click += async (_, _) => await StartPreviewAsync();
        var iRec = new NativeMenuItem(T("menu.cmd.pending_recovery")); iRec.Click += async (_, _) => await OpenPendingRecoveryAsync();
        mCmd.Menu.Items.Add(iUp);
        mCmd.Menu.Items.Add(iDl);
        mCmd.Menu.Items.Add(iPr);
        mCmd.Menu.Items.Add(new NativeMenuItemSeparator());
        var iResetTurbo = new NativeMenuItem(CleanMnemonic(T("menu.cmd.reset_auto_turbo_cap")));
        iResetTurbo.Click += (_, _) =>
        {
            _engine.ResetLearnedConcurrencyCaps();
            EnqueueLog("[⚡ Auto-Turbo] サーバー別の学習済み並列上限キャッシュをリセットしました。");
            UpdateProgressText(T("status.auto_turbo_cap_reset"));
        };
        mCmd.Menu.Items.Add(iRec);
        mCmd.Menu.Items.Add(new NativeMenuItemSeparator());
        var iExportPerf = new NativeMenuItem(CleanMnemonic(T("menu.cmd.export_perf_report")));
        iExportPerf.Click += async (_, _) => await ExportLastPerformanceReportAsync();
        mCmd.Menu.Items.Add(iResetTurbo);
        mCmd.Menu.Items.Add(iExportPerf);
        nm.Items.Add(mCmd);

        NativeMenu.SetMenu(this, nm);
    }

    private MenuItem MakeMenuItem(string key, Action action)
    {
        var mi = new MenuItem { Header = CleanMnemonic(key == "menu.help.about" ? T(key, $"v{AppVersion}") : T(key)) };
        mi.Click += (_, _) => action();
        return mi;
    }

    private static string CleanMnemonic(string s)
        => s.Replace("(&C)", "").Replace("(&M)", "").Replace("(&V)", "").Replace("(&H)", "")
            .Replace("(&X)", "").Replace("(&K)", "").Replace("(&S)", "").Replace("(&T)", "")
            .Replace("(&R)", "").Replace("(&P)", "").Replace("&", "");

    private Border BuildBookmarkBar()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };

        panel.Children.Add(new TextBlock { Text = T("bar.bookmark"), VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold });

        _txtBookmarkSearch = new TextBox { Width = 150, Watermark = T("bar.bookmark_search_ph") };
        _txtBookmarkSearch.TextChanged += (_, _) => ApplyBookmarkFilter();
        panel.Children.Add(_txtBookmarkSearch);

        _cmbBookmarks = new ComboBox { Width = 220 };
        _cmbBookmarks.SelectionChanged += (_, _) => OnBookmarkSelected();
        panel.Children.Add(_cmbBookmarks);

        _lblBookmarkCount = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 11 };
        panel.Children.Add(_lblBookmarkCount);

        var btnSave = CreateToolbarBtn(T("bar.save"), async () => await SaveCurrentBookmarkAsync());
        _btnSiteProtection = CreateToolbarBtn(T("action.site_protection"), async () => await OpenSiteProtectionDialogAsync());
        var manageMenu = new MenuFlyout();
        _miBmManageDelete = MakeMenuItem("bar.delete", async () => await DeleteSelectedBookmarkAsync());
        _miBmManageImport = MakeMenuItem("bar.import_ini", async () => await ImportIniWorkflowAsync());
        _miBmManageExport = MakeMenuItem("bar.export_ini", async () => await ExportIniWorkflowAsync());
        manageMenu.Items.Add(_miBmManageDelete);
        manageMenu.Items.Add(new Separator());
        manageMenu.Items.Add(_miBmManageImport);
        manageMenu.Items.Add(_miBmManageExport);
        _btnBookmarkManage = new Button { Content = T("ui.bm_manage"), Padding = new Thickness(8, 4), Flyout = manageMenu };
        panel.Children.Add(btnSave);
        panel.Children.Add(_btnSiteProtection);
        panel.Children.Add(_btnBookmarkManage);

        // Right-aligned theme & language controls
        _btnThemeLight = CreateToolbarBtn("☀", () => SwitchTheme("Light"));
        ToolTip.SetTip(_btnThemeLight, T("theme.light_tip"));
        _btnThemeDark = CreateToolbarBtn("🌙", () => SwitchTheme("Dark"));
        ToolTip.SetTip(_btnThemeDark, T("theme.dark_tip"));

        _cmbLanguage = new ComboBox { Width = 120 };
        _cmbLanguage.SelectionChanged += (_, _) => OnLanguageSelected();

        var rightPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        rightPanel.Children.Add(_btnThemeLight);
        rightPanel.Children.Add(_btnThemeDark);
        rightPanel.Children.Add(_cmbLanguage);

        var dock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(rightPanel, Dock.Right);
        dock.Children.Add(rightPanel);
        dock.Children.Add(panel);

        return new Border { Padding = new Thickness(10, 6), BorderThickness = new Thickness(0, 0, 0, 1), Child = dock };
    }

    private Border BuildConnectionBar()
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };

        _cmbProtocol = new ComboBox
        {
            Width = 155,
            Margin = new Thickness(0, 0, 6, 4),
            ItemsSource = new[]
            {
                T("bar.enc_auto"),
                T("bar.enc_plain"),
                T("bar.enc_ftpes"),
                T("bar.enc_ftpis"),
                T("bar.enc_sftp"),
                T("bar.enc_webdav_https"),
                T("bar.enc_webdav_http"),
                T("bar.enc_s3")
            },
            SelectedIndex = 0
        };
        _cmbProtocol.SelectionChanged += (_, _) => OnProtocolChanged();

        _txtHost = new TextBox { Width = 190, Watermark = T("bar.host_ph"), Margin = new Thickness(0, 0, 6, 4) };
        _txtHost.TextChanged += (_, _) => UpdateConnectionSecurityFlagsUi();
        _nudPort = new NumericUpDown { Width = 86, Minimum = 1, Maximum = 65535, Value = 21, Increment = 1, FormatString = "0", Margin = new Thickness(0, 0, 6, 4) };
        _nudPort.ValueChanged += (_, _) => { if (!_suppressPortExplicitTracking) _connExplicitState.OnPortEditedByUser(); UpdateConnectionSecurityFlagsUi(); };
        _txtUser = new TextBox { Width = 120, Watermark = T("bar.user_ph"), Margin = new Thickness(0, 0, 6, 4) };
        _txtPass = new TextBox { Width = 120, Watermark = T("bar.pass_ph"), PasswordChar = '●', Margin = new Thickness(0, 0, 4, 4) };
        _btnPassToggle = CreateToolbarBtn(T("bar.pass_show"), TogglePasswordVisibility);
        _btnPassToggle.Margin = new Thickness(0, 0, 6, 4);
        _chkAllowInvalidCert = new CheckBox { Content = T("bar.allow_cert"), Margin = new Thickness(0, 0, 8, 4), VerticalAlignment = VerticalAlignment.Center };
        _chkAllowInvalidCert.IsCheckedChanged += (_, _) => UpdateConnectionSecurityFlagsUi();
        _lblSecurityFlags = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 11, Margin = new Thickness(6, 0, 0, 4), IsVisible = false };

        _btnProtoAdvanced = CreateToolbarBtn(T("action.remote_archive_settings"), async () => await OpenProtocolAdvancedAsync());
        _btnProtoAdvanced.Margin = new Thickness(0, 0, 6, 4);

        _btnConnect = CreateToolbarBtn(T("bar.connect"), async () => await ConnectAsync());
        _btnConnect.Margin = new Thickness(0, 0, 6, 4);
        _btnDisconnect = CreateToolbarBtn(T("bar.disconnect"), async () => await DisconnectAsync());
        _btnDisconnect.Margin = new Thickness(0, 0, 8, 4);
        _btnDisconnect.IsEnabled = false;

        _lblConnBadge = new TextBlock { Text = T("conn.disconnected"), VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold, Margin = new Thickness(4, 0, 0, 4) };

        wrap.Children.Add(_cmbProtocol);
        wrap.Children.Add(_txtHost);
        wrap.Children.Add(_nudPort);
        wrap.Children.Add(_txtUser);
        wrap.Children.Add(_txtPass);
        wrap.Children.Add(_btnPassToggle);
        wrap.Children.Add(_chkAllowInvalidCert);
        wrap.Children.Add(_btnProtoAdvanced);
        wrap.Children.Add(_btnConnect);
        wrap.Children.Add(_btnDisconnect);
        wrap.Children.Add(_lblConnBadge);
        wrap.Children.Add(_lblSecurityFlags);

        return new Border { Padding = new Thickness(10, 5), BorderThickness = new Thickness(0, 0, 0, 1), Child = wrap };
    }

    private Border BuildSessionStrip()
    {
        var dock = new DockPanel { LastChildFill = true };
        _sessionAccentDot = new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        DockPanel.SetDock(_sessionAccentDot, Dock.Left);

        _btnSessionPendingRecovery = CreateToolbarBtn("", async () => await OpenPendingRecoveryAsync());
        _btnSessionPendingRecovery.IsVisible = false;
        _btnSessionPendingRecovery.Margin = new Thickness(10, 0, 0, 0);
        DockPanel.SetDock(_btnSessionPendingRecovery, Dock.Right);

        _lblSessionStripMain = new TextBlock { FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

        dock.Children.Add(_sessionAccentDot);
        dock.Children.Add(_btnSessionPendingRecovery);
        dock.Children.Add(_lblSessionStripMain);
        return new Border { Padding = new Thickness(10, 4), BorderThickness = new Thickness(5, 0, 0, 1), IsVisible = false, Child = dock };
    }

    private Border BuildActionBar()
    {
        var primaryWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        _btnUpload = CreateToolbarBtn(T("action.upload"), async () => await StartUploadAsync());
        _btnDownload = CreateToolbarBtn(T("action.download"), async () => await StartDownloadAsync());
        _btnPreview = CreateToolbarBtn(T("action.preview"), async () => await StartPreviewAsync());
        _btnCancel = CreateToolbarBtn(T("action.cancel"), CancelTransfer);
        _btnCancel.IsEnabled = false;
        foreach (var b in new[] { _btnUpload, _btnDownload, _btnPreview, _btnCancel }) { b.Margin = new Thickness(0, 0, 6, 3); primaryWrap.Children.Add(b); }

        _btnTransferSettingsToggle = CreateToolbarBtn(_settings.ExpandTransferSettings ? T("ui.transfer_settings_hide") : T("ui.transfer_settings_show"), () => SetTransferSettingsExpanded(!_settings.ExpandTransferSettings, persist: true));
        _btnTransferSettingsToggle.Margin = new Thickness(8, 0, 8, 3);
        primaryWrap.Children.Add(_btnTransferSettingsToggle);

        _lblTransferSummary = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 11, Margin = new Thickness(2, 0, 6, 3) };
        var summaryBtn = new Button { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(2, 1), Content = _lblTransferSummary };
        summaryBtn.Click += (_, _) => SetTransferSettingsExpanded(!_settings.ExpandTransferSettings, persist: true);
        primaryWrap.Children.Add(summaryBtn);

        var settingsWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        _chkAutoTurbo = new CheckBox { Content = T("action.auto_turbo"), IsChecked = _settings.EnableAutoTurboConcurrency, Margin = new Thickness(0, 0, 8, 3), VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(_chkAutoTurbo, T("tip.auto_turbo"));
        settingsWrap.Children.Add(_chkAutoTurbo);

        _chkAutoCompression = new CheckBox { Content = T("action.auto_compression"), IsChecked = _settings.EnableAutoCompression, Margin = new Thickness(0, 0, 8, 3), VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(_chkAutoCompression, T("tip.auto_compression"));
        settingsWrap.Children.Add(_chkAutoCompression);

        _chkAutoPipeline = new CheckBox { Content = T("action.auto_pipeline"), IsChecked = _settings.EnableAutoPipeline, Margin = new Thickness(0, 0, 8, 3), VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(_chkAutoPipeline, T("tip.auto_pipeline"));
        settingsWrap.Children.Add(_chkAutoPipeline);

        _chkAutoCommand2 = new CheckBox { Content = T("action.auto_command2"), IsChecked = _settings.EnableAutoCommand2, Margin = new Thickness(0, 0, 8, 3), VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(_chkAutoCommand2, T("tip.auto_command2"));
        settingsWrap.Children.Add(_chkAutoCommand2);

        _chkAutoRecoveryStrict = new CheckBox { Content = T("action.auto_recovery_strict"), IsChecked = _settings.AutoRecoveryMode == AutoRecoveryMode.Strict, Margin = new Thickness(0, 0, 8, 3), VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(_chkAutoRecoveryStrict, T("tip.auto_recovery_strict"));
        settingsWrap.Children.Add(_chkAutoRecoveryStrict);

        settingsWrap.Children.Add(new TextBlock { Text = T("action.workers"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 3) });
        int initMaxW = TransferConcurrencyPolicy.GetMaxWorkersForProtocol(GetSelectedProtocol());
        int initValW = Math.Clamp(_settings.DefaultWorkers, 1, initMaxW);
        _lastConfirmedWorkers = initValW;
        _nudWorkers = new NumericUpDown
        {
            Width = 70,
            Minimum = 1,
            Maximum = initMaxW,
            Value = initValW,
            Increment = 1,
            FormatString = "0",
            IsEnabled = !_settings.EnableAutoTurboConcurrency,
            Margin = new Thickness(0, 0, 8, 3)
        };
        ToolTip.SetTip(_nudWorkers, T("tip.workers_dynamic"));
        _chkAutoTurbo.IsCheckedChanged += (_, _) =>
        {
            bool turboOn = _chkAutoTurbo.IsChecked == true;
            _settings.EnableAutoTurboConcurrency = turboOn;
            _settings.UserExplicitlyConfiguredAutoTurbo = true;
            _nudWorkers.IsEnabled = !turboOn && !_isTransferring;
            AppSettingsManager.Save(_settings);
            UpdateTransferSettingsSummary();
        };
        _chkAutoCompression.IsCheckedChanged += (_, _) =>
        {
            bool compOn = _chkAutoCompression.IsChecked == true;
            _settings.EnableAutoCompression = compOn;
            _settings.UserExplicitlyConfiguredAutoCompression = true;
            _engine.EnableAutoCompression = compOn;
            AppSettingsManager.Save(_settings);
        };
        _chkAutoPipeline.IsCheckedChanged += (_, _) =>
        {
            bool pipeOn = _chkAutoPipeline.IsChecked == true;
            _settings.EnableAutoPipeline = pipeOn;
            _settings.UserExplicitlyConfiguredAutoPipeline = true;
            _engine.EnableAutoPipeline = pipeOn;
            AppSettingsManager.Save(_settings);
        };
        _chkAutoCommand2.IsCheckedChanged += (_, _) =>
        {
            bool ac2On = _chkAutoCommand2.IsChecked == true;
            _settings.EnableAutoCommand2 = ac2On;
            _settings.UserExplicitlyConfiguredAutoCommand2 = true;
            _engine.EnableAutoCommand2 = ac2On;
            AppSettingsManager.Save(_settings);
        };
        _chkAutoRecoveryStrict.IsCheckedChanged += (_, _) =>
        {
            var mode = _chkAutoRecoveryStrict.IsChecked == true ? AutoRecoveryMode.Strict : AutoRecoveryMode.Standard;
            _settings.AutoRecoveryMode = mode;
            _settings.UserExplicitlyConfiguredAutoRecoveryMode = true;
            _engine.AutoRecoveryMode = mode;
            AppSettingsManager.Save(_settings);
        };
        _nudWorkers.ValueChanged += async (_, _) =>
        {
            if (_suppressWorkersWarn) return;
            int requested = (int)(_nudWorkers.Value ?? TransferConcurrencyPolicy.DefaultWorkers);
            var proto = GetSelectedProtocol();
            if (requested >= TransferConcurrencyPolicy.HighConcurrencyWarningThreshold &&
                _lastConfirmedWorkers < TransferConcurrencyPolicy.HighConcurrencyWarningThreshold)
            {
                string warnKey = TransferConcurrencyPolicy.IsHttpHighConcurrencyProtocol(proto)
                    ? "warn.high_workers_http"
                    : "warn.high_workers_ftp";
                bool ok = await DesktopDialogs.ShowConfirmAsync(this, T("warn.high_workers_title"), T(warnKey, requested), _theme, dangerAccent: true);
                if (!ok)
                {
                    _suppressWorkersWarn = true;
                    try { _nudWorkers.Value = Math.Clamp(_lastConfirmedWorkers, 1, (int)_nudWorkers.Maximum); }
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
            Dispatcher.UIThread.Post(() =>
            {
                if (_lblStatusHint == null) return;
                if (bgProg.IsCompleted)
                {
                    string detail = (bgProg.ManualReviewCount > 0 || bgProg.InProgressOtherProcessCount > 0 || bgProg.PreservationProtectedCount > 0)
                        ? $" (再検証={bgProg.AutoReverifiableCount:N0}, 手動={bgProg.ManualReviewCount:N0}, 他プロセス={bgProg.InProgressOtherProcessCount:N0}, 保全={bgProg.PreservationProtectedCount:N0})"
                        : "";
                    _lblStatusHint.Text = T("status.bg_recovery_done", bgProg.AutoResolvedCount, bgProg.TotalUnresolvedCount) + detail;
                    if (_engine.IsConfigured) _ = RefreshPendingRecoveryBadgeAsync();
                }
                else
                {
                    _lblStatusHint.Text = T("status.bg_recovery_progress", bgProg.ProcessedCount, bgProg.TotalCount, bgProg.AutoResolvedCount);
                }
            });
        };
        _engine.AutoTurboStatusChanged += statusText =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_lblStatusHint != null)
                    _lblStatusHint.Text = !string.IsNullOrEmpty(statusText) ? statusText : T("status.hint");
            });
        };
        _engine.LivePerformanceMetricsUpdated += snap =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_lblStatusHint != null && _isTransferring)
                    _lblStatusHint.Text = $"⚡ {snap.TurboState} | {snap.ActiveWorkers}/{snap.TargetWorkers}x | {snap.MovingAverageMBps:0.00} MB/s | {snap.InstantFilesPerSec:0.0} files/s";
            });
        };
        settingsWrap.Children.Add(_nudWorkers);

        _chkFilter = new CheckBox { Content = T("action.filter_check"), IsChecked = _settings.EnableFolderFilter, Margin = new Thickness(0, 0, 4, 3) };
        _txtFilter = new TextBox { Width = 130, Text = _settings.LastFilterFolders, Watermark = T("action.filter_ph"), Margin = new Thickness(0, 0, 8, 3) };
        _chkFilter.IsCheckedChanged += (_, _) => { UpdateActionButtons(); UpdateTransferSettingsSummary(); };
        _txtFilter.TextChanged += (_, _) => { UpdateActionButtons(); UpdateTransferSettingsSummary(); };
        settingsWrap.Children.Add(_chkFilter); settingsWrap.Children.Add(_txtFilter);

        _chkSkipSame = new CheckBox { Content = T("action.skip_same_size"), IsChecked = _settings.SkipSameSize, Margin = new Thickness(0, 0, 8, 3) };
        _chkSkipSame.IsCheckedChanged += (_, _) => UpdateTransferSettingsSummary();
        settingsWrap.Children.Add(_chkSkipSame);

        _chkConfirmBeforeUpload = new CheckBox { Content = T("action.confirm_before_upload"), IsChecked = _settings.ConfirmBeforeUpload, Margin = new Thickness(0, 0, 8, 3) };
        ToolTip.SetTip(_chkConfirmBeforeUpload, T("tip.confirm_before_upload"));
        _chkConfirmBeforeUpload.IsCheckedChanged += (_, _) =>
        {
            _settings.ConfirmBeforeUpload = _chkConfirmBeforeUpload.IsChecked == true;
            AppSettingsManager.Save(_settings);
        };
        settingsWrap.Children.Add(_chkConfirmBeforeUpload);

        _chkUploadBackup = new CheckBox { Content = T("action.backup_check"), IsChecked = _settings.EnableUploadBackup, Margin = new Thickness(0, 0, 4, 3) };
        _txtUploadBackupDir = new TextBox { Width = 140, Text = _settings.UploadBackupDir, Watermark = T("action.backup_ph"), Margin = new Thickness(0, 0, 4, 3) };
        _chkUploadBackup.IsCheckedChanged += (_, _) => UpdateTransferSettingsSummary();
        _txtUploadBackupDir.TextChanged += (_, _) => { UpdateActionButtons(); UpdateTransferSettingsSummary(); };
        var btnBrowseBackup = CreateToolbarBtn(T("action.backup_browse"), async () => await BrowseUploadBackupDirAsync()); btnBrowseBackup.Margin = new Thickness(0, 0, 4, 3);
        _btnOpenBackupDir = CreateToolbarBtn(T("action.backup_open"), OpenUploadBackupFolder); _btnOpenBackupDir.Margin = new Thickness(0, 0, 8, 3);
        settingsWrap.Children.Add(_chkUploadBackup); settingsWrap.Children.Add(_txtUploadBackupDir); settingsWrap.Children.Add(btnBrowseBackup); settingsWrap.Children.Add(_btnOpenBackupDir);

        _btnRemoteArchive = CreateToolbarBtn(T("action.remote_archive_label") + " " + FormatArchiveModeShort(), async () => await OpenRemoteArchiveSettingsAsync()); _btnRemoteArchive.Margin = new Thickness(0, 0, 4, 3);
        _btnOpenTrashDir = CreateToolbarBtn(T("action.remote_archive_open_trash"), async () => await OpenRemoteArchiveTrashFolderAsync()); _btnOpenTrashDir.Margin = new Thickness(0, 0, 6, 3);
        _btnPendingRecovery = CreateToolbarBtn(T("menu.cmd.pending_recovery"), async () => await OpenPendingRecoveryAsync()); _btnPendingRecovery.Margin = new Thickness(0, 0, 0, 3);
        settingsWrap.Children.Add(_btnRemoteArchive); settingsWrap.Children.Add(_btnOpenTrashDir); settingsWrap.Children.Add(_btnPendingRecovery);

        _transferSettingsBorder = new Border { Padding = new Thickness(6, 4), Margin = new Thickness(0, 3, 0, 2), CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), IsVisible = _settings.ExpandTransferSettings, Child = settingsWrap };

        var viewWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        _chkDiffHighlight = new CheckBox { Content = T("action.diff_toggle"), IsChecked = _settings.EnableDiffHighlight, Margin = new Thickness(0, 0, 4, 2) };
        _cmbDiffFilter = new ComboBox { Width = 120, ItemsSource = new[] { T("action.diff_filter_all"), T("action.diff_filter_diff"), T("action.diff_filter_local"), T("action.diff_filter_remote"), T("action.diff_filter_updated"), T("action.diff_filter_incomparable") }, SelectedIndex = 0, IsEnabled = _settings.EnableDiffHighlight, IsVisible = _settings.EnableDiffHighlight, Margin = new Thickness(0, 0, 6, 2) };
        _chkSyncBrowse = new CheckBox { Content = T("action.sync_browse"), IsChecked = false, Margin = new Thickness(0, 0, 6, 2) };
        _chkShowHidden = new CheckBox { Content = T("action.show_hidden"), IsChecked = _settings.ShowHiddenFiles, Margin = new Thickness(0, 0, 6, 2) };
        _btnDiffLegendToggle = CreateToolbarBtn(_settings.ExpandDiffLegendDetails ? T("ui.legend_toggle_hide") : T("ui.legend_toggle_show"), () => SetDiffLegendDetailsExpanded(!_settings.ExpandDiffLegendDetails, persist: true));
        _btnDiffLegendToggle.IsVisible = _settings.EnableDiffHighlight; _btnDiffLegendToggle.Margin = new Thickness(0, 0, 6, 2);
        _lblDiffCompactSummary = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 11, Margin = new Thickness(4, 0, 0, 2) };

        _chkDiffHighlight.IsCheckedChanged += async (_, _) =>
        {
            if (_suppressDiffEvents) return;
            bool on = _chkDiffHighlight.IsChecked == true;
            _settings.EnableDiffHighlight = on;
            _cmbDiffFilter.IsEnabled = on; _cmbDiffFilter.IsVisible = on;
            _btnDiffLegendToggle.IsVisible = on;
            _diffLegendBorder.IsVisible = on && _settings.ExpandDiffLegendDetails;
            AppSettingsManager.Save(_settings);
            await RefreshDiffComparisonAsync();
        };
        _cmbDiffFilter.SelectionChanged += (_, _) => { if (_suppressDiffEvents) return; RenderLocalItems(); RenderRemoteItems(); };
        _chkSyncBrowse.IsCheckedChanged += (_, _) => { if (_suppressSyncToggleEvent) return; OnSyncBrowseToggled(_chkSyncBrowse.IsChecked == true); };
        _chkShowHidden.IsCheckedChanged += async (_, _) =>
        {
            _settings.ShowHiddenFiles = _chkShowHidden.IsChecked == true;
            AppSettingsManager.Save(_settings);
            RenderLocalItems(); RenderRemoteItems();
            await RefreshDiffComparisonAsync();
        };

        viewWrap.Children.Add(_chkDiffHighlight); viewWrap.Children.Add(_cmbDiffFilter); viewWrap.Children.Add(_chkSyncBrowse); viewWrap.Children.Add(_chkShowHidden); viewWrap.Children.Add(_btnDiffLegendToggle); viewWrap.Children.Add(_lblDiffCompactSummary);
        _viewCompareBar = new Border { Padding = new Thickness(0, 3, 0, 0), Child = viewWrap };

        _diffLegendPanel = new WrapPanel { Orientation = Orientation.Horizontal };
        _diffLegendBorder = new Border { Padding = new Thickness(4, 2), Margin = new Thickness(0, 2, 0, 0), IsVisible = _settings.EnableDiffHighlight && _settings.ExpandDiffLegendDetails, Child = _diffLegendPanel };
        var barStack = new StackPanel();
        barStack.Children.Add(primaryWrap); barStack.Children.Add(_transferSettingsBorder); barStack.Children.Add(_viewCompareBar); barStack.Children.Add(_diffLegendBorder);
        return new Border { Padding = new Thickness(10, 5), BorderThickness = new Thickness(0, 0, 0, 1), Child = barStack };
    }

    private Border BuildLocalPane()
    {
        var dock = new DockPanel { LastChildFill = true };

        _lblLocalBanner = new TextBlock { Text = $"{T("pane.local_title")} {T("pane.local_sub")}", FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        _localBannerBorder = new Border { Padding = new Thickness(8, 5), Background = _theme.BgPaneBanner, Child = _lblLocalBanner };
        DockPanel.SetDock(_localBannerBorder, Dock.Top);
        dock.Children.Add(_localBannerBorder);

        var navStack = new StackPanel { Spacing = 3, Margin = new Thickness(4) };
        var pathRow = new DockPanel { LastChildFill = true };
        var btnUp = CreateToolbarBtn(T("pane.up"), NavigateLocalUp); btnUp.Margin = new Thickness(0, 0, 4, 0); DockPanel.SetDock(btnUp, Dock.Left);
        var btnBrowse = CreateToolbarBtn(T("pane.browse"), async () => await BrowseLocalDirAsync());
        var btnMkdir = CreateToolbarBtn(T("pane.new_folder"), async () => await CreateLocalFolderAsync());
        var btnRef = CreateToolbarBtn(T("pane.refresh"), () => LoadLocalDirectory(_currentLocalDir));
        var btnOpen = CreateToolbarBtn("📂", () => OpenInOsFileManager(_currentLocalDir)); ToolTip.SetTip(btnOpen, T("menu.view.open_explorer"));
        var pathRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(4, 0, 0, 0) };
        pathRight.Children.Add(btnBrowse); pathRight.Children.Add(btnMkdir); pathRight.Children.Add(btnRef); pathRight.Children.Add(btnOpen);
        DockPanel.SetDock(pathRight, Dock.Right);
        _txtLocalPath = new TextBox();
        _txtLocalPath.KeyDown += (_, e) => { if (e.Key == Key.Enter && !string.IsNullOrWhiteSpace(_txtLocalPath.Text)) LoadLocalDirectory(_txtLocalPath.Text.Trim()); };
        pathRow.Children.Add(btnUp); pathRow.Children.Add(pathRight); pathRow.Children.Add(_txtLocalPath);

        var searchRow = new DockPanel { LastChildFill = true };
        _btnLocalSelAll = CreateToolbarBtn(T("pane.select_all"), ToggleSelectAllLocal);
        _btnLocalClearSel = CreateToolbarBtn(T("pane.clear_selection"), ClearLocalSelection);
        var btnLocalSearchClr = CreateToolbarBtn(T("pane.search_clear"), () => _txtLocalSearch.Text = "");
        var searchRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(4, 0, 0, 0) };
        searchRight.Children.Add(btnLocalSearchClr); searchRight.Children.Add(_btnLocalSelAll); searchRight.Children.Add(_btnLocalClearSel);
        DockPanel.SetDock(searchRight, Dock.Right);
        _txtLocalSearch = new TextBox { Watermark = T("pane.local_search_ph") };
        _txtLocalSearch.TextChanged += (_, _) => RenderLocalItems();
        searchRow.Children.Add(searchRight); searchRow.Children.Add(_txtLocalSearch);

        navStack.Children.Add(pathRow); navStack.Children.Add(searchRow);
        DockPanel.SetDock(navStack, Dock.Top); dock.Children.Add(navStack);

        var colHdr = BuildColumnHeaderRow(col => SortLocalBy(col), _localColWidths);

        _lblLocalSummary = new TextBlock { Margin = new Thickness(8, 4), FontSize = 11 };
        DockPanel.SetDock(_lblLocalSummary, Dock.Bottom);
        dock.Children.Add(_lblLocalSummary);

        _lvLocal = new ListBox
        {
            ItemsSource = _localItems,
            ItemTemplate = new FuncDataTemplate<LocalPaneItem>((item, _) =>
            {
                if (item == null) return new TextBlock();
                var g = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("28,*,Auto,Auto,Auto") };
                var chk = new CheckBox
                {
                    IsVisible = item.CanCheck,
                    VerticalAlignment = VerticalAlignment.Center,
                    [!ToggleButton.IsCheckedProperty] = new Binding(nameof(LocalPaneItem.IsChecked), BindingMode.TwoWay)
                };
                chk.AddHandler(InputElement.PointerPressedEvent, (_, _) =>
                {
                    _suppressAutoCheckFromCheckboxClick = true;
                    Dispatcher.UIThread.Post(() => _suppressAutoCheckFromCheckboxClick = false, DispatcherPriority.Background);
                }, RoutingStrategies.Tunnel);
                IBrush rowFg = !string.IsNullOrEmpty(item.DiffForegroundHex) ? new SolidColorBrush(Color.Parse(item.DiffForegroundHex)) : _theme.TextPrimary;
                if (!string.IsNullOrEmpty(item.DiffBackgroundHex))
                {
                    g.Background = new SolidColorBrush(Color.Parse(item.DiffBackgroundHex));
                }
                var name = new TextBlock { Text = $"{item.IconGlyph} {item.Name}", Foreground = rowFg, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                ToolTip.SetTip(g, item.EffectiveTooltip);
                var type = new TextBlock
                {
                    Text = item.DisplayTypeLabel,
                    Foreground = rowFg,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 11,
                    Margin = new Thickness(4, 0),
                    [!Layoutable.WidthProperty] = new Binding(nameof(PaneColumnWidthsState.TypeWidth)) { Source = _localColWidths }
                };
                var size = new TextBlock
                {
                    Text = item.SizeText,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextAlignment = TextAlignment.Right,
                    FontSize = 11,
                    Margin = new Thickness(4, 0),
                    [!Layoutable.WidthProperty] = new Binding(nameof(PaneColumnWidthsState.SizeWidth)) { Source = _localColWidths }
                };
                var mod = new TextBlock
                {
                    Text = item.ModifiedText,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 11,
                    Margin = new Thickness(6, 0, 2, 0),
                    [!Layoutable.WidthProperty] = new Binding(nameof(PaneColumnWidthsState.ModifiedWidth)) { Source = _localColWidths }
                };
                Grid.SetColumn(chk, 0); Grid.SetColumn(name, 1); Grid.SetColumn(type, 2); Grid.SetColumn(size, 3); Grid.SetColumn(mod, 4);
                g.Children.Add(chk); g.Children.Add(name); g.Children.Add(type); g.Children.Add(size); g.Children.Add(mod);
                return g;
            })
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_lvLocal, ScrollBarVisibility.Disabled);
        _lvLocal.SelectionChanged += (_, e) =>
        {
            if (!_suppressItemCheckEvents && !_suppressAutoCheckFromCheckboxClick && e != null)
            {
                _isApplyingAutoSelectionCheck = true;
                try
                {
                    if (e.RemovedItems != null)
                    {
                        foreach (var obj in e.RemovedItems)
                        {
                            if (obj is LocalPaneItem li && _autoCheckedLocalPaths.Remove(li.FullPath) && li.IsChecked)
                            {
                                li.IsChecked = false;
                            }
                        }
                    }
                    if (e.AddedItems != null)
                    {
                        foreach (var obj in e.AddedItems)
                        {
                            if (obj is LocalPaneItem li && li.CanCheck && !li.IsChecked)
                            {
                                _autoCheckedLocalPaths.Add(li.FullPath);
                                li.IsChecked = true;
                            }
                        }
                    }
                }
                finally
                {
                    _isApplyingAutoSelectionCheck = false;
                }
            }
            UpdateActionButtons();
        };
        _lvLocal.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                ClearLocalSelection();
            }
            else if (e.Key == Key.Delete)
            {
                e.Handled = true;
                await DeleteSelectedLocalItemsToRecycleBinAsync();
            }
        };
        _lvLocal.DoubleTapped += (_, _) =>
        {
            if (_lvLocal.SelectedItem is LocalPaneItem item && (item.IsParent || item.IsDirectory))
            {
                LoadLocalDirectory(item.FullPath);
            }
        };

        var localCtx = new ContextMenu();
        _ctxLocalUpload = MakeMenuItem("ctx.local.upload", async () => await StartUploadAsync());
        _ctxLocalExtractZip = MakeMenuItem("ctx.local.extract_zip", async () => await ExtractSelectedLocalZipAsync());
        _ctxLocalClearSel = MakeMenuItem("ctx.clear_selection", ClearLocalSelection);
        _ctxLocalDelete = MakeMenuItem("ctx.local.delete", async () => await DeleteSelectedLocalItemsToRecycleBinAsync());
        _ctxLocalMkdir = MakeMenuItem("ctx.local.mkdir", async () => await CreateLocalFolderAsync());
        _ctxLocalExplorer = MakeMenuItem("ctx.local.explorer", () => OpenInOsFileManager(_currentLocalDir));
        _ctxLocalRefresh = MakeMenuItem("ctx.refresh", () => LoadLocalDirectory(_currentLocalDir));
        localCtx.Opening += (_, _) => UpdateContextMenuStates();
        localCtx.Items.Add(_ctxLocalUpload);
        localCtx.Items.Add(_ctxLocalExtractZip);
        localCtx.Items.Add(_ctxLocalClearSel);
        localCtx.Items.Add(new Separator());
        localCtx.Items.Add(_ctxLocalDelete);
        localCtx.Items.Add(new Separator());
        localCtx.Items.Add(_ctxLocalMkdir);
        localCtx.Items.Add(_ctxLocalExplorer);
        localCtx.Items.Add(_ctxLocalRefresh);
        _lvLocal.ContextMenu = localCtx;

        DragDrop.SetAllowDrop(_lvLocal, true);
        _lvLocal.AddHandler(DragDrop.DragOverEvent, OnLocalPaneDragOver);
        _lvLocal.AddHandler(DragDrop.DropEvent, OnLocalPaneDrop);

        var localListContainer = new DockPanel
        {
            LastChildFill = true,
            [!Layoutable.WidthProperty] = new Binding(nameof(PaneColumnWidthsState.ContentWidth)) { Source = _localColWidths }
        };
        DockPanel.SetDock(colHdr, Dock.Top);
        localListContainer.Children.Add(colHdr);
        localListContainer.Children.Add(_lvLocal);

        var localScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = localListContainer
        };
        localScroll.SizeChanged += (_, e) => _localColWidths.UpdateViewportWidth(e.NewSize.Width);

        dock.Children.Add(localScroll);
        return new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Child = dock };
    }

    private Border BuildRemotePane()
    {
        var dock = new DockPanel { LastChildFill = true };

        _lblRemoteBanner = new TextBlock { Text = $"{T("pane.remote_title")} {T("pane.remote_sub")}", FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        _remoteBannerBorder = new Border { Padding = new Thickness(8, 5), Background = _theme.BgPaneBanner, Child = _lblRemoteBanner };
        DockPanel.SetDock(_remoteBannerBorder, Dock.Top);
        dock.Children.Add(_remoteBannerBorder);

        var navStack = new StackPanel { Spacing = 3, Margin = new Thickness(4) };
        var pathRow = new DockPanel { LastChildFill = true };
        var btnUp = CreateToolbarBtn(T("pane.up"), async () => await NavigateRemoteUpAsync()); btnUp.Margin = new Thickness(0, 0, 4, 0); DockPanel.SetDock(btnUp, Dock.Left);
        var btnMkdir = CreateToolbarBtn(T("pane.new_folder"), async () => await CreateRemoteFolderAsync());
        var btnRef = CreateToolbarBtn(T("pane.refresh"), async () => await LoadRemoteDirectoryAsync(_currentRemotePath));
        var pathRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(4, 0, 0, 0) };
        pathRight.Children.Add(btnMkdir); pathRight.Children.Add(btnRef);
        DockPanel.SetDock(pathRight, Dock.Right);
        _txtRemotePath = new TextBox { Text = "/" };
        _txtRemotePath.KeyDown += async (_, e) => { if (e.Key == Key.Enter && !string.IsNullOrWhiteSpace(_txtRemotePath.Text)) await LoadRemoteDirectoryAsync(_txtRemotePath.Text.Trim(), fromUserInput: true); };
        pathRow.Children.Add(btnUp); pathRow.Children.Add(pathRight); pathRow.Children.Add(_txtRemotePath);

        var searchRow = new DockPanel { LastChildFill = true };
        _btnRemoteSelAll = CreateToolbarBtn(T("pane.select_all"), ToggleSelectAllRemote);
        _btnRemoteClearSel = CreateToolbarBtn(T("pane.clear_selection"), ClearRemoteSelection);
        var btnRemoteSearchClr = CreateToolbarBtn(T("pane.search_clear"), () => _txtRemoteSearch.Text = "");
        var searchRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(4, 0, 0, 0) };
        searchRight.Children.Add(btnRemoteSearchClr); searchRight.Children.Add(_btnRemoteSelAll); searchRight.Children.Add(_btnRemoteClearSel);
        DockPanel.SetDock(searchRight, Dock.Right);
        _txtRemoteSearch = new TextBox { Watermark = T("pane.remote_search_ph") };
        _txtRemoteSearch.TextChanged += (_, _) => RenderRemoteItems();
        searchRow.Children.Add(searchRight); searchRow.Children.Add(_txtRemoteSearch);

        navStack.Children.Add(pathRow); navStack.Children.Add(searchRow);
        DockPanel.SetDock(navStack, Dock.Top); dock.Children.Add(navStack);

        var colHdr = BuildColumnHeaderRow(col => SortRemoteBy(col), _remoteColWidths, includePermissionsColumn: true);

        _lblRemoteSummary = new TextBlock { Text = T("summary.not_connected"), Margin = new Thickness(8, 4), FontSize = 11 };
        DockPanel.SetDock(_lblRemoteSummary, Dock.Bottom);
        dock.Children.Add(_lblRemoteSummary);

        _lvRemote = new ListBox
        {
            ItemsSource = _remoteItems,
            ItemTemplate = new FuncDataTemplate<RemotePaneItem>((item, _) =>
            {
                if (item == null) return new TextBlock();
                var g = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("28,*,Auto,Auto,Auto,Auto") };
                var chk = new CheckBox
                {
                    IsVisible = item.CanCheck,
                    VerticalAlignment = VerticalAlignment.Center,
                    [!ToggleButton.IsCheckedProperty] = new Binding(nameof(RemotePaneItem.IsChecked), BindingMode.TwoWay)
                };
                chk.AddHandler(InputElement.PointerPressedEvent, (_, _) =>
                {
                    _suppressAutoCheckFromCheckboxClick = true;
                    Dispatcher.UIThread.Post(() => _suppressAutoCheckFromCheckboxClick = false, DispatcherPriority.Background);
                }, RoutingStrategies.Tunnel);
                IBrush rowFg = !string.IsNullOrEmpty(item.DiffForegroundHex) ? new SolidColorBrush(Color.Parse(item.DiffForegroundHex)) : _theme.TextPrimary;
                if (!string.IsNullOrEmpty(item.DiffBackgroundHex))
                {
                    g.Background = new SolidColorBrush(Color.Parse(item.DiffBackgroundHex));
                }
                var name = new TextBlock { Text = $"{item.IconGlyph} {item.Name}", Foreground = rowFg, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                ToolTip.SetTip(g, item.EffectiveTooltip);
                var type = new TextBlock
                {
                    Text = item.DisplayTypeLabel,
                    Foreground = rowFg,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 11,
                    Margin = new Thickness(4, 0),
                    [!Layoutable.WidthProperty] = new Binding(nameof(PaneColumnWidthsState.TypeWidth)) { Source = _remoteColWidths }
                };
                var size = new TextBlock
                {
                    Text = item.SizeText,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextAlignment = TextAlignment.Right,
                    FontSize = 11,
                    Margin = new Thickness(4, 0),
                    [!Layoutable.WidthProperty] = new Binding(nameof(PaneColumnWidthsState.SizeWidth)) { Source = _remoteColWidths }
                };
                var mod = new TextBlock
                {
                    Text = item.ModifiedText,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 11,
                    Margin = new Thickness(6, 0, 2, 0),
                    [!Layoutable.WidthProperty] = new Binding(nameof(PaneColumnWidthsState.ModifiedWidth)) { Source = _remoteColWidths }
                };
                var perm = new TextBlock
                {
                    Text = item.PermissionsText,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontFamily = new FontFamily("Consolas, Menlo, monospace"),
                    FontSize = 11,
                    Margin = new Thickness(6, 0, 2, 0),
                    [!Layoutable.WidthProperty] = new Binding(nameof(PaneColumnWidthsState.PermissionsWidth)) { Source = _remoteColWidths }
                };
                Grid.SetColumn(chk, 0); Grid.SetColumn(name, 1); Grid.SetColumn(type, 2); Grid.SetColumn(size, 3); Grid.SetColumn(mod, 4); Grid.SetColumn(perm, 5);
                g.Children.Add(chk); g.Children.Add(name); g.Children.Add(type); g.Children.Add(size); g.Children.Add(mod); g.Children.Add(perm);
                return g;
            })
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_lvRemote, ScrollBarVisibility.Disabled);
        _lvRemote.SelectionChanged += (_, e) =>
        {
            if (!_suppressItemCheckEvents && !_suppressAutoCheckFromCheckboxClick && e != null)
            {
                _isApplyingAutoSelectionCheck = true;
                try
                {
                    if (e.RemovedItems != null)
                    {
                        foreach (var obj in e.RemovedItems)
                        {
                            if (obj is RemotePaneItem ri && _autoCheckedRemotePaths.Remove(ri.FullName) && ri.IsChecked)
                            {
                                ri.IsChecked = false;
                            }
                        }
                    }
                    if (e.AddedItems != null)
                    {
                        foreach (var obj in e.AddedItems)
                        {
                            if (obj is RemotePaneItem ri && ri.CanCheck && !ri.IsChecked)
                            {
                                _autoCheckedRemotePaths.Add(ri.FullName);
                                ri.IsChecked = true;
                            }
                        }
                    }
                }
                finally
                {
                    _isApplyingAutoSelectionCheck = false;
                }
            }
            UpdateActionButtons();
        };
        _lvRemote.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                ClearRemoteSelection();
            }
            else if (e.Key == Key.Delete)
            {
                e.Handled = true;
                await DeleteSelectedRemoteItemAsync();
            }
        };
        _lvRemote.DoubleTapped += async (_, _) =>
        {
            if (_lvRemote.SelectedItem is RemotePaneItem item && (item.IsParent || item.IsDirectory))
            {
                await LoadRemoteDirectoryAsync(item.FullName);
            }
        };

        var remoteCtx = new ContextMenu();
        _ctxRemoteDownload = MakeMenuItem("ctx.remote.download", async () => await StartDownloadAsync());
        _ctxRemoteClearSel = MakeMenuItem("ctx.clear_selection", ClearRemoteSelection);
        _ctxRemoteRename = MakeMenuItem("ctx.remote.rename", async () => await RenameSelectedRemoteItemAsync());
        _ctxRemoteChmod = MakeMenuItem("ctx.remote.chmod", async () => await ChangeSelectedRemotePermissionsAsync());
        _ctxRemoteDelete = MakeMenuItem("ctx.remote.delete", async () => await DeleteSelectedRemoteItemAsync());
        _ctxRemoteCopyPath = MakeMenuItem("ctx.remote.copy_path", async () => await CopySelectedRemotePathAsync());
        _ctxRemoteMkdir = MakeMenuItem("ctx.remote.mkdir", async () => await CreateRemoteFolderAsync());
        _ctxRemoteRefresh = MakeMenuItem("ctx.refresh", async () => await LoadRemoteDirectoryAsync(_currentRemotePath));
        remoteCtx.Opening += (_, _) => UpdateContextMenuStates();
        remoteCtx.Items.Add(_ctxRemoteDownload);
        remoteCtx.Items.Add(_ctxRemoteClearSel);
        remoteCtx.Items.Add(new Separator());
        remoteCtx.Items.Add(_ctxRemoteRename);
        remoteCtx.Items.Add(_ctxRemoteChmod);
        remoteCtx.Items.Add(_ctxRemoteDelete);
        remoteCtx.Items.Add(_ctxRemoteCopyPath);
        remoteCtx.Items.Add(new Separator());
        remoteCtx.Items.Add(_ctxRemoteMkdir);
        remoteCtx.Items.Add(_ctxRemoteRefresh);
        _lvRemote.ContextMenu = remoteCtx;

        DragDrop.SetAllowDrop(_lvRemote, true);
        _lvRemote.AddHandler(DragDrop.DragOverEvent, OnRemotePaneDragOver);
        _lvRemote.AddHandler(DragDrop.DropEvent, OnRemotePaneDrop);

        var remoteListContainer = new DockPanel
        {
            LastChildFill = true,
            [!Layoutable.WidthProperty] = new Binding(nameof(PaneColumnWidthsState.ContentWidth)) { Source = _remoteColWidths }
        };
        DockPanel.SetDock(colHdr, Dock.Top);
        remoteListContainer.Children.Add(colHdr);
        remoteListContainer.Children.Add(_lvRemote);

        var remoteScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = remoteListContainer
        };
        remoteScroll.SizeChanged += (_, e) => _remoteColWidths.UpdateViewportWidth(e.NewSize.Width);

        dock.Children.Add(remoteScroll);
        var remoteBorder = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Child = dock };
        DragDrop.SetAllowDrop(remoteBorder, true);
        remoteBorder.AddHandler(DragDrop.DragOverEvent, OnRemotePaneDragOver);
        remoteBorder.AddHandler(DragDrop.DropEvent, OnRemotePaneDrop);
        return remoteBorder;
    }

    private Border BuildColumnHeaderRow(Action<string> onSortColumn, PaneColumnWidthsState widths, bool includePermissionsColumn = false)
    {
        Button MakeHeaderBtn(string text, string colKey, HorizontalAlignment align = HorizontalAlignment.Left)
        {
            var b = new Button
            {
                Content = text,
                FontWeight = FontWeight.SemiBold,
                FontSize = 11,
                Padding = new Thickness(4, 1),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                HorizontalAlignment = align
            };
            b.Click += (_, _) => onSortColumn(colKey);
            return b;
        }

        var g = new Grid
        {
            ColumnDefinitions = ColumnDefinitions.Parse(includePermissionsColumn ? "28,*,Auto,Auto,Auto,Auto" : "28,*,Auto,Auto,Auto")
        };
        var h1 = MakeHeaderBtn(T("col.name"), "name");
        var h2 = MakeHeaderBtn(T("col.type"), "type");
        h2.Margin = new Thickness(4, 0);
        h2[!Layoutable.WidthProperty] = new Binding(nameof(PaneColumnWidthsState.TypeWidth)) { Source = widths };
        var h3 = MakeHeaderBtn(T("col.size"), "size", HorizontalAlignment.Right);
        h3.Margin = new Thickness(4, 0);
        h3[!Layoutable.WidthProperty] = new Binding(nameof(PaneColumnWidthsState.SizeWidth)) { Source = widths };
        var h4 = MakeHeaderBtn(T("col.modified"), "modified");
        _columnHeaderButtons.Add((h1, "col.name"));
        _columnHeaderButtons.Add((h2, "col.type"));
        _columnHeaderButtons.Add((h3, "col.size"));
        _columnHeaderButtons.Add((h4, "col.modified"));
        h4.Margin = new Thickness(6, 0, 2, 0);
        h4[!Layoutable.WidthProperty] = new Binding(nameof(PaneColumnWidthsState.ModifiedWidth)) { Source = widths };
        Grid.SetColumn(h1, 1); Grid.SetColumn(h2, 2); Grid.SetColumn(h3, 3); Grid.SetColumn(h4, 4);
        g.Children.Add(h1); g.Children.Add(h2); g.Children.Add(h3); g.Children.Add(h4);

        if (includePermissionsColumn)
        {
            var h5 = MakeHeaderBtn(T("col.permissions"), "permissions");
            h5.Margin = new Thickness(6, 0, 2, 0);
            h5[!Layoutable.WidthProperty] = new Binding(nameof(PaneColumnWidthsState.PermissionsWidth)) { Source = widths };
            _columnHeaderButtons.Add((h5, "col.permissions"));
            Grid.SetColumn(h5, 5);
            g.Children.Add(h5);
        }

        return new Border { Padding = new Thickness(8, 2), BorderThickness = new Thickness(0, 1, 0, 1), Child = g };
    }

    private Border BuildBottomPanel()
    {
        var dock = new DockPanel { LastChildFill = true };

        var progRow = new DockPanel { LastChildFill = true, Margin = new Thickness(6, 4) };
        _progressBar = new ProgressBar { Minimum = 0, Maximum = 100, Value = 0, Width = 200, Height = 14, Margin = new Thickness(0, 0, 10, 0) };
        _lblProgress = new TextBlock { Text = T("status.ready"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        _btnFailedAlertBadge = CreateToolbarBtn("", () => { SetBottomLogCollapsed(false, persist: true); _bottomTabs.SelectedItem = _tabFailed; });
        _btnFailedAlertBadge.IsVisible = false;
        _btnToggleBottomLog = CreateToolbarBtn(_isBottomLogCollapsed ? T("ui.log_toggle_show") : T("ui.log_toggle_hide"), () => SetBottomLogCollapsed(!_isBottomLogCollapsed, persist: true));
        var progRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(6, 0, 0, 0) };
        progRight.Children.Add(_btnFailedAlertBadge); progRight.Children.Add(_btnToggleBottomLog);
        DockPanel.SetDock(_progressBar, Dock.Left); DockPanel.SetDock(progRight, Dock.Right);
        progRow.Children.Add(_progressBar); progRow.Children.Add(progRight); progRow.Children.Add(_lblProgress);
        DockPanel.SetDock(progRow, Dock.Top); dock.Children.Add(progRow);

        var logDock = new DockPanel { LastChildFill = true };
        var btnClearLog = CreateToolbarBtn(T("btn.clear_log"), ClearLog);
        btnClearLog.Margin = new Thickness(4);
        btnClearLog.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(btnClearLog, Dock.Right);
        _txtLog = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Consolas, Menlo, monospace"),
            FontSize = 11
        };
        ScrollViewer.SetVerticalScrollBarVisibility(_txtLog, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(_txtLog, ScrollBarVisibility.Auto);
        logDock.Children.Add(btnClearLog);
        logDock.Children.Add(_txtLog);

        var failDock = new DockPanel { LastChildFill = true };
        _btnRetryFailed = CreateToolbarBtn(T("btn.retry_failed"), async () => await RetryFailedAsync());
        _btnRetryFailed.Margin = new Thickness(4);
        _btnRetryFailed.IsEnabled = false;
        DockPanel.SetDock(_btnRetryFailed, Dock.Right);
        var failHdrGrid = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("56,2*,3*,72"), Margin = new Thickness(10, 2, 10, 2) };
        var fh0 = new TextBlock { Text = T("col.fail_dir"), FontWeight = FontWeight.SemiBold, FontSize = 11 };
        var fh1 = new TextBlock { Text = T("col.fail_path"), FontWeight = FontWeight.SemiBold, FontSize = 11, Margin = new Thickness(4, 0) };
        var fh2 = new TextBlock { Text = T("col.fail_err"), FontWeight = FontWeight.SemiBold, FontSize = 11, Margin = new Thickness(4, 0) };
        var fh3 = new TextBlock { Text = T("col.fail_time"), FontWeight = FontWeight.SemiBold, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(fh0, 0); Grid.SetColumn(fh1, 1); Grid.SetColumn(fh2, 2); Grid.SetColumn(fh3, 3);
        failHdrGrid.Children.Add(fh0); failHdrGrid.Children.Add(fh1); failHdrGrid.Children.Add(fh2); failHdrGrid.Children.Add(fh3);

        var failBodyDock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(failHdrGrid, Dock.Top);

        _lvFailed = new ListBox
        {
            ItemsSource = _failedViewItems,
            ItemTemplate = new FuncDataTemplate<FailedPaneItem>((f, _) =>
            {
                if (f == null) return new TextBlock();
                var g = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("56,2*,3*,72") };
                var c0 = new TextBlock { Text = f.DirectionTag, FontWeight = FontWeight.Bold, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
                var c1 = new TextBlock { Text = f.RemotePath, Margin = new Thickness(4, 0), TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
                var c2 = new TextBlock { Text = f.ErrorMessage, Margin = new Thickness(4, 0), TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
                var c3 = new TextBlock { Text = f.TimeText, HorizontalAlignment = HorizontalAlignment.Right, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(c0, 0); Grid.SetColumn(c1, 1); Grid.SetColumn(c2, 2); Grid.SetColumn(c3, 3);
                g.Children.Add(c0); g.Children.Add(c1); g.Children.Add(c2); g.Children.Add(c3);
                ToolTip.SetTip(g, $"[{f.DirectionTag}] {f.TimeText}\n{f.RemotePath}\n\n{f.ErrorMessage}");
                return g;
            })
        };
        _lvFailed.DoubleTapped += async (_, _) =>
        {
            if (_lvFailed.SelectedItem is not FailedPaneItem f) return;
            string detail = $"Direction : {f.DirectionTag} ({f.JobKind})\n" +
                            $"Time      : {f.FullTimeText}\n" +
                            $"Local     : {f.LocalPath}\n" +
                            $"Remote    : {f.RemotePath}\n\n" +
                            $"Error:\n{f.ErrorMessage}";
            await DesktopDialogs.ShowTransferFailureDetailDialogAsync(this, detail, _theme, () => _lblProgress.Text = T("fail.copied_status"));
        };
        failBodyDock.Children.Add(failHdrGrid);
        failBodyDock.Children.Add(_lvFailed);
        failDock.Children.Add(_btnRetryFailed);
        failDock.Children.Add(failBodyDock);

        _bottomTabs = new TabControl { IsVisible = !_isBottomLogCollapsed };
        _tabLog = new TabItem { Header = T("tab.log"), Content = logDock };
        _tabFailed = new TabItem { Header = T("tab.failed", 0), Content = failDock };
        _bottomTabs.Items.Add(_tabLog);
        _bottomTabs.Items.Add(_tabFailed);

        dock.Children.Add(_bottomTabs);
        return new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Child = dock };
    }

    private Border BuildStatusBar()
    {
        var g = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("180,260,*") };
        _lblStatusConn = new TextBlock { Text = T("conn.ssl_disconnected"), FontSize = 11 };
        _lblStatusHost = new TextBlock { Text = "", FontSize = 11, Margin = new Thickness(8, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        _lblStatusHint = new TextBlock { Text = T("status.hint"), FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(_lblStatusConn, 0); Grid.SetColumn(_lblStatusHost, 1); Grid.SetColumn(_lblStatusHint, 2);
        g.Children.Add(_lblStatusConn); g.Children.Add(_lblStatusHost); g.Children.Add(_lblStatusHint);
        return new Border { Padding = new Thickness(10, 4), BorderThickness = new Thickness(0, 1, 0, 0), Child = g };
    }

    private Button CreateToolbarBtn(string text, Action onClick)
    {
        var btn = new Button { Content = text, Padding = new Thickness(10, 4) };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void LoadInitialState()
    {
        PopulateLanguages();
        _bookmarks = BookmarkManager.Load();
        ApplyBookmarkFilter();

        string startDir = !string.IsNullOrWhiteSpace(_settings.LastLocalDir) && Directory.Exists(_settings.LastLocalDir)
            ? _settings.LastLocalDir
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(startDir) || !Directory.Exists(startDir))
        {
            startDir = Directory.GetCurrentDirectory();
        }
        LoadLocalDirectory(startDir);
        UpdateActionButtons();
    }

    private void PopulateLanguages()
    {
        _suppressLanguageSelect = true;
        try
        {
            var langs = LocalizationManager.GetAvailableLanguages().ToList();
            _cmbLanguage.ItemsSource = langs.Select(l => $"{l.DisplayName} ({l.Code})").ToList();
            int idx = langs.FindIndex(l => string.Equals(l.Code, LocalizationManager.CurrentCode, StringComparison.OrdinalIgnoreCase));
            _cmbLanguage.SelectedIndex = idx >= 0 ? idx : 0;
        }
        finally
        {
            _suppressLanguageSelect = false;
        }
    }

    private void OnLanguageSelected()
    {
        if (_suppressLanguageSelect) return;
        var langs = LocalizationManager.GetAvailableLanguages();
        int idx = _cmbLanguage.SelectedIndex;
        if (idx < 0 || idx >= langs.Count) return;
        string code = langs[idx].Code;
        if (string.Equals(code, LocalizationManager.CurrentCode, StringComparison.OrdinalIgnoreCase)) return;

        if (LocalizationManager.SetLanguage(code))
        {
            _settings.LanguageCode = LocalizationManager.CurrentCode;
            AppSettingsManager.Save(_settings);
            ApplyLocalizedTexts();
        }
    }

    private void ApplyLocalizedTexts()
    {
        Title = T("app.title", $"v{AppVersion}");
        PopulateMenuItems(_menuBar);
        InstallNativeMenuIfMacOs();
        _lblLocalBanner.Text = $"{T("pane.local_title")} {T("pane.local_sub")}";
        _lblRemoteBanner.Text = $"{T("pane.remote_title")} {T("pane.remote_sub")}";
        _tabLog.Header = T("tab.log");
        _tabFailed.Header = T("tab.failed", _failedItems.Count);
        _btnUpload.Content = T("action.upload");
        _btnPreview.Content = T("action.preview");
        _btnCancel.Content = T("action.cancel");
        _btnConnect.Content = T("bar.connect");
        _btnDisconnect.Content = T("bar.disconnect");
        _btnPassToggle.Content = _passwordVisible ? T("bar.pass_hide") : T("bar.pass_show");
        _btnOpenBackupDir.Content = T("action.backup_open");
        _btnOpenTrashDir.Content = T("action.remote_archive_open_trash");
        _btnRemoteArchive.Content = T("action.remote_archive_label") + " " + FormatArchiveModeShort();
        _btnPendingRecovery.Content = T("menu.cmd.pending_recovery");
        _btnRetryFailed.Content = T("btn.retry_failed");
        _lblStatusHint.Text = T("status.hint");
        if (_btnLocalSelAll != null) _btnLocalSelAll.Content = T("pane.select_all");
        if (_btnLocalClearSel != null) _btnLocalClearSel.Content = T("pane.clear_selection");
        if (_btnRemoteSelAll != null) _btnRemoteSelAll.Content = T("pane.select_all");
        if (_btnRemoteClearSel != null) _btnRemoteClearSel.Content = T("pane.clear_selection");
        foreach (var (hdrBtn, key) in _columnHeaderButtons) hdrBtn.Content = T(key);
        if (_ctxLocalUpload != null) _ctxLocalUpload.Header = T("ctx.local.upload");
        if (_ctxLocalClearSel != null) _ctxLocalClearSel.Header = T("ctx.clear_selection");
        if (_ctxLocalExtractZip != null) _ctxLocalExtractZip.Header = T("ctx.local.extract_zip");
        if (_ctxLocalDelete != null) _ctxLocalDelete.Header = T("ctx.local.delete");
        if (_chkConfirmBeforeUpload != null) { _chkConfirmBeforeUpload.Content = T("action.confirm_before_upload"); ToolTip.SetTip(_chkConfirmBeforeUpload, T("tip.confirm_before_upload")); }
        if (_ctxLocalMkdir != null) _ctxLocalMkdir.Header = T("ctx.local.mkdir");
        if (_ctxLocalExplorer != null) _ctxLocalExplorer.Header = T("ctx.local.explorer");
        if (_ctxLocalRefresh != null) _ctxLocalRefresh.Header = T("ctx.refresh");
        if (_ctxRemoteDownload != null) _ctxRemoteDownload.Header = T("ctx.remote.download");
        if (_ctxRemoteClearSel != null) _ctxRemoteClearSel.Header = T("ctx.clear_selection");
        if (_ctxRemoteRename != null) _ctxRemoteRename.Header = T("ctx.remote.rename");
        if (_ctxRemoteChmod != null) _ctxRemoteChmod.Header = T("ctx.remote.chmod");
        if (_ctxRemoteDelete != null) _ctxRemoteDelete.Header = T("ctx.remote.delete");
        if (_ctxRemoteCopyPath != null) _ctxRemoteCopyPath.Header = T("ctx.remote.copy_path");
        if (_ctxRemoteMkdir != null) _ctxRemoteMkdir.Header = T("ctx.remote.mkdir");
        if (_ctxRemoteRefresh != null) _ctxRemoteRefresh.Header = T("ctx.refresh");
        UpdateSiteProtectionButtonLabel();
        if (_btnBookmarkManage != null) _btnBookmarkManage.Content = T("ui.bm_manage");
        if (_miBmManageDelete != null) _miBmManageDelete.Header = CleanMnemonic(T("bar.delete"));
        if (_miBmManageImport != null) _miBmManageImport.Header = CleanMnemonic(T("bar.import_ini"));
        if (_miBmManageExport != null) _miBmManageExport.Header = CleanMnemonic(T("bar.export_ini"));
        if (_btnTransferSettingsToggle != null) _btnTransferSettingsToggle.Content = _settings.ExpandTransferSettings ? T("ui.transfer_settings_hide") : T("ui.transfer_settings_show");
        if (_btnDiffLegendToggle != null) _btnDiffLegendToggle.Content = _settings.ExpandDiffLegendDetails ? T("ui.legend_toggle_hide") : T("ui.legend_toggle_show");
        if (_btnToggleBottomLog != null) _btnToggleBottomLog.Content = _isBottomLogCollapsed ? T("ui.log_toggle_show") : T("ui.log_toggle_hide");
        if (_chkAutoTurbo != null)
        {
            _chkAutoTurbo.Content = T("action.auto_turbo");
            ToolTip.SetTip(_chkAutoTurbo, T("tip.auto_turbo"));
        }
        if (_chkAutoCompression != null)
        {
            _chkAutoCompression.Content = T("action.auto_compression");
            ToolTip.SetTip(_chkAutoCompression, T("tip.auto_compression"));
        }
        if (_chkAutoPipeline != null)
        {
            _chkAutoPipeline.Content = T("action.auto_pipeline");
            ToolTip.SetTip(_chkAutoPipeline, T("tip.auto_pipeline"));
        }
        if (_chkAutoCommand2 != null)
        {
            _chkAutoCommand2.Content = T("action.auto_command2");
            ToolTip.SetTip(_chkAutoCommand2, T("tip.auto_command2"));
        }
        if (_chkAutoRecoveryStrict != null)
        {
            _chkAutoRecoveryStrict.Content = T("action.auto_recovery_strict");
            ToolTip.SetTip(_chkAutoRecoveryStrict, T("tip.auto_recovery_strict"));
        }
        if (_nudWorkers != null) ToolTip.SetTip(_nudWorkers, T("tip.workers_dynamic"));
        UpdateTransferSettingsSummary();
        UpdateConnectionSecurityFlagsUi();
        if (_chkDiffHighlight != null) _chkDiffHighlight.Content = T("action.diff_toggle");
        if (_chkSyncBrowse != null) _chkSyncBrowse.Content = T("action.sync_browse");
        if (_chkShowHidden != null) _chkShowHidden.Content = T("action.show_hidden");
        if (_txtLocalSearch != null) _txtLocalSearch.Watermark = T("pane.local_search_ph");
        if (_txtRemoteSearch != null) _txtRemoteSearch.Watermark = T("pane.remote_search_ph");
        if (_cmbDiffFilter != null)
        {
            int prevDf = Math.Max(0, _cmbDiffFilter.SelectedIndex);
            _suppressDiffEvents = true;
            try
            {
                _cmbDiffFilter.ItemsSource = new[]
                {
                    T("action.diff_filter_all"), T("action.diff_filter_diff"), T("action.diff_filter_local"),
                    T("action.diff_filter_remote"), T("action.diff_filter_updated"), T("action.diff_filter_incomparable")
                };
                _cmbDiffFilter.SelectedIndex = Math.Clamp(prevDf, 0, 5);
            }
            finally { _suppressDiffEvents = false; }
        }
        RefreshDiffLegendUi();
        UpdateActiveServerVisualIdentity();
        RecalculateLocalColumnWidths();
        RecalculateRemoteColumnWidths();
        OnProtocolChanged();
        UpdateActionButtons();
        UpdateLocalSummary();
        UpdateRemoteSummary();
    }

    private void SwitchTheme(string themeName)
    {
        _settings.ThemeName = themeName;
        AppSettingsManager.Save(_settings);
        _theme = DesktopTheme.FromName(themeName);
        _theme.ApplyToApplication();
        ApplyTheme();
    }

    private void ApplyTheme()
    {
        Background = _theme.BgWindow;
        Foreground = _theme.TextPrimary;
        _bookmarkBar.Background = _theme.BgPanel;
        _bookmarkBar.BorderBrush = _theme.BorderBrush;
        _connBar.Background = _theme.BgSubPanel;
        _connBar.BorderBrush = _theme.BorderBrush;
        _actionBar.Background = _theme.BgPanel;
        _actionBar.BorderBrush = _theme.BorderBrush;
        _statusBar.Background = _theme.BgSubPanel;
        _statusBar.BorderBrush = _theme.BorderBrush;
        _localBannerBorder.Background = _theme.BgPaneBanner;
        _remoteBannerBorder.Background = _theme.BgPaneBanner;

        _lvLocal.Background = _theme.BgList;
        _lvRemote.Background = _theme.BgList;
        _lvFailed.Background = _theme.BgList;
        _txtLog.Background = _theme.BgList;
        _txtLog.Foreground = _theme.TextPrimary;

        _theme.StyleButton(_btnConnect, _theme.AccentPrimary);
        _theme.StyleButton(_btnDisconnect);
        _theme.StyleButton(_btnUpload, _theme.AccentPrimary);
        _theme.StyleButton(_btnDownload, _theme.AccentSuccess);
        _theme.StyleButton(_btnPreview);
        _theme.StyleButton(_btnCancel, _theme.AccentDanger);
        _theme.StyleButton(_btnPassToggle);
        _theme.StyleButton(_btnProtoAdvanced);
        _theme.StyleButton(_btnOpenBackupDir);
        _theme.StyleButton(_btnOpenTrashDir);
        _theme.StyleButton(_btnRemoteArchive);
        _theme.StyleButton(_btnPendingRecovery);
        _theme.StyleButton(_btnRetryFailed, _theme.AccentWarning);
        _theme.StyleButton(_btnThemeLight, !_theme.IsDark ? _theme.AccentWarning : null);
        _theme.StyleButton(_btnThemeDark, _theme.IsDark ? _theme.AccentPrimary : null);
        if (_btnSiteProtection != null) _theme.StyleButton(_btnSiteProtection);
        if (_btnBookmarkManage != null) _theme.StyleButton(_btnBookmarkManage);
        if (_btnTransferSettingsToggle != null) _theme.StyleButton(_btnTransferSettingsToggle);
        if (_btnDiffLegendToggle != null) _theme.StyleButton(_btnDiffLegendToggle);
        if (_btnToggleBottomLog != null) _theme.StyleButton(_btnToggleBottomLog);
        if (_transferSettingsBorder != null) { _transferSettingsBorder.Background = _theme.BgSubPanel; _transferSettingsBorder.BorderBrush = _theme.BorderBrush; }
        if (_sessionStripBorder != null) _sessionStripBorder.Background = _theme.BgPaneBanner;
        UpdateTransferSettingsSummary();
        UpdateConnectionSecurityFlagsUi();
        UpdateFailedAlertBadgeUi();
        RefreshDiffLegendUi();
        UpdateActiveServerVisualIdentity();
        RenderLocalItems();
        RenderRemoteItems();
    }

    private EncryptionOption GetSelectedProtocol()
        => _cmbProtocol.SelectedIndex switch
        {
            1 => EncryptionOption.PlainFtp,
            2 => EncryptionOption.ExplicitFtps,
            3 => EncryptionOption.ImplicitFtps,
            4 => EncryptionOption.Sftp,
            5 => EncryptionOption.WebDavHttps,
            6 => EncryptionOption.WebDavHttp,
            7 => EncryptionOption.AmazonS3,
            _ => EncryptionOption.Auto
        };

    private void OnProtocolChanged()
    {
        var proto = GetSelectedProtocol();
        int curPort = (int)(_nudPort.Value ?? 21);
        if (EncryptionOptionExtensions.IsStandardDefaultPort(curPort))
        {
            _suppressPortExplicitTracking = true;
            try
            {
                _nudPort.Value = proto.GetDefaultPort(_advancedOptions.S3UseHttp);
                _connExplicitState.OnPortResetToDefault();
            }
            finally { _suppressPortExplicitTracking = false; }
        }

        _txtHost.Watermark = proto switch
        {
            EncryptionOption.Sftp => T("bar.host_sftp_ph"),
            EncryptionOption.WebDavHttps or EncryptionOption.WebDavHttp => T("bar.host_webdav_ph"),
            EncryptionOption.AmazonS3 => T("bar.host_s3_ph"),
            _ => T("bar.host_ph")
        };
        _txtUser.Watermark = proto == EncryptionOption.AmazonS3 ? T("bar.user_s3_ph") : T("bar.user_ph");
        _txtPass.Watermark = proto switch
        {
            EncryptionOption.AmazonS3 => T("bar.pass_s3_ph"),
            EncryptionOption.Sftp => T("bar.pass_sftp_ph"),
            _ => T("bar.pass_ph")
        };
        _chkAllowInvalidCert.Content = proto == EncryptionOption.Sftp ? T("bar.allow_sftp_hostkey") : T("bar.allow_cert");
        SyncWorkersMaxForProtocol(proto);
        UpdateConnectionSecurityFlagsUi();
        UpdateTransferSettingsSummary();
    }

    private void SyncWorkersMaxForProtocol(EncryptionOption proto)
    {
        if (_nudWorkers == null) return;
        int newMax = TransferConcurrencyPolicy.GetMaxWorkersForProtocol(proto);
        _suppressWorkersWarn = true;
        try
        {
            if ((int)(_nudWorkers.Value ?? 5) > newMax) _nudWorkers.Value = newMax;
            _nudWorkers.Maximum = newMax;
            _lastConfirmedWorkers = Math.Min(_lastConfirmedWorkers, newMax);
            _nudWorkers.IsEnabled = (_chkAutoTurbo?.IsChecked != true) && !_isTransferring;
        }
        finally { _suppressWorkersWarn = false; }
    }

    private FtpTransferEngine.ConnectionResolutionResult BuildConnectionResolutionFromUi()
    {
        var proto = GetSelectedProtocol();
        return _connExplicitState.Resolve(
            rawHost: _txtHost.Text,
            port: (int)(_nudPort.Value ?? proto.GetDefaultPort(_advancedOptions.S3UseHttp)),
            user: _txtUser.Text,
            password: _txtPass.Text,
            encryption: proto,
            allowInvalidCert: _chkAllowInvalidCert.IsChecked == true,
            sftpPrivateKeyPath: _advancedOptions.SftpPrivateKeyPath,
            webDavBasePath: _advancedOptions.WebDavBasePath,
            s3Bucket: _advancedOptions.S3Bucket,
            s3Region: _advancedOptions.S3Region,
            s3ForcePathStyle: _advancedOptions.S3ForcePathStyle,
            s3UseHttp: _advancedOptions.S3UseHttp,
            s3SessionToken: _advancedOptions.S3SessionToken);
    }

    private FtpConnectionInfo BuildConnectionInfoFromUi()
        => BuildConnectionResolutionFromUi().Info;

    private void ApplyBookmarkFilter()
    {
        _suppressBookmarkSelect = true;
        try
        {
            string q = (_txtBookmarkSearch.Text ?? "").Trim();
            _filteredBookmarks = BookmarkManager.FilterByPrefix(_bookmarks, q);
            _cmbBookmarks.ItemsSource = _filteredBookmarks.Select(b => b.ToString()).ToList();
            _lblBookmarkCount.Text = string.IsNullOrEmpty(q)
                ? T("bm.count", _bookmarks.Count)
                : T("bm.count_filtered", _filteredBookmarks.Count, _bookmarks.Count);
        }
        finally
        {
            _suppressBookmarkSelect = false;
        }
    }

    private void LogActiveCredentialStorageLocation()
    {
        try
        {
            var status = PlatformServices.SecretProtector.GetCredentialStorageStatus();
            if (status.IsFileFallback)
            {
                EnqueueLog(T("bm.keyfile_location_log", status.KeyLocationDescription));
            }
            else if (!string.IsNullOrWhiteSpace(status.KeyLocationDescription))
            {
                EnqueueLog($"Credential key storage: {status.KeyLocationDescription}");
            }
        }
        catch { }
    }

    private void OnBookmarkSelected()
    {
        if (_suppressBookmarkSelect) return;
        int idx = _cmbBookmarks.SelectedIndex;
        if (idx < 0 || idx >= _filteredBookmarks.Count) return;

        var bm = _filteredBookmarks[idx];
        var uiEnc = BookmarkManager.ResolveEffectiveUiEncryption(bm);
        _cmbProtocol.SelectedIndex = uiEnc switch
        {
            EncryptionOption.PlainFtp => 1,
            EncryptionOption.ExplicitFtps => 2,
            EncryptionOption.ImplicitFtps => 3,
            EncryptionOption.Sftp => 4,
            EncryptionOption.WebDavHttps => 5,
            EncryptionOption.WebDavHttp => 6,
            EncryptionOption.AmazonS3 => 7,
            _ => 0
        };
        _txtHost.Text = bm.Host;
        _suppressPortExplicitTracking = true;
        try { _nudPort.Value = Math.Clamp(bm.Port, 1, 65535); }
        finally { _suppressPortExplicitTracking = false; }
        _txtUser.Text = bm.User;

        bool pwDecryptOk = BookmarkManager.TryUnprotect(bm.EncryptedPassword, out string decPw);
        bool tokDecryptOk = BookmarkManager.TryUnprotect(bm.EncryptedS3SessionToken, out string decTok);
        _loadedBookmarkName = bm.Name;
        _loadedBookmarkPlainPassword = decPw;
        _loadedBookmarkEncryptedPassword = bm.EncryptedPassword ?? "";
        _loadedBookmarkPasswordDecryptOk = pwDecryptOk;
        _loadedBookmarkPlainS3Token = decTok;
        _loadedBookmarkEncryptedS3Token = bm.EncryptedS3SessionToken ?? "";
        _loadedBookmarkS3TokenDecryptOk = tokDecryptOk;

        _txtPass.Text = decPw;
        _chkAllowInvalidCert.IsChecked = bm.AllowInvalidCert;
        SyncWorkersMaxForProtocol(bm.Encryption);
        _suppressWorkersWarn = true;
        try
        {
            int wVal = TransferConcurrencyPolicy.ClampWorkersForProtocol(bm.Workers, bm.Encryption);
            _nudWorkers.Value = wVal;
            _lastConfirmedWorkers = wVal;
        }
        finally { _suppressWorkersWarn = false; }
        _chkFilter.IsChecked = bm.EnableFolderFilter;
        _txtFilter.Text = bm.FilterFolder;
        if (bm.EnableUploadBackup.HasValue) _chkUploadBackup.IsChecked = bm.EnableUploadBackup.Value;
        if (!string.IsNullOrWhiteSpace(bm.UploadBackupDir)) _txtUploadBackupDir.Text = bm.UploadBackupDir;
        if (bm.RemoteOldFileArchiveMode.HasValue) _settings.RemoteOldFileArchiveMode = bm.RemoteOldFileArchiveMode.Value;
        if (!string.IsNullOrWhiteSpace(bm.RemoteArchiveTrashDir)) _settings.RemoteArchiveTrashDir = bm.RemoteArchiveTrashDir;

        string loadedDavBase = string.IsNullOrWhiteSpace(bm.WebDavBasePath) ? "/" : bm.WebDavBasePath;
        _advancedOptions = new ProtocolAdvancedOptions(
            bm.SftpPrivateKeyPath,
            loadedDavBase,
            bm.S3Bucket,
            string.IsNullOrWhiteSpace(bm.S3Region) ? "ap-northeast-1" : bm.S3Region,
            bm.S3ForcePathStyle,
            bm.S3UseHttp,
            decTok);
        _connExplicitState.ApplyLoadedBookmark(bm);

        if (!string.IsNullOrWhiteSpace(bm.LocalDir) && Directory.Exists(bm.LocalDir))
        {
            LoadLocalDirectory(bm.LocalDir);
        }

        // P2-03 (v1.1.2): ブックマーク保存済みの初期リモートフォルダを反映（接続直後に開く）
        _txtRemotePath.Text = string.IsNullOrWhiteSpace(bm.InitialRemoteDir) ? "/" : bm.InitialRemoteDir;
        _editEnv = bm.Environment;
        _editAccentColorHex = bm.AccentColorHex ?? "";
        _editProtectionLevel = bm.ProtectionLevel;
        _editRequireBackupOnOverwrite = bm.RequireUploadBackupOnOverwrite;
        _editUploadTransferMode = bm.UploadTransferMode;
        _editEnableSyncBrowsing = bm.EnableSyncBrowsing;
        _editLocalWorkspaceMode = bm.LocalWorkspaceMode;
        _editAllowedLocalWorkspaceDirs = bm.AllowedLocalWorkspaceDirs != null ? new List<string>(bm.AllowedLocalWorkspaceDirs) : new List<string>();
        _editRemoteWorkspaceMode = bm.RemoteWorkspaceMode;
        _editRemoteWorkspaceRoot = bm.RemoteWorkspaceRoot ?? "";
        _editFilenameCaseSensitivity = bm.FilenameCaseSensitivity;
        _hasUnsavedSiteProtectionChanges = false;
        UpdateSiteProtectionButtonLabel();
        UpdateConnectionSecurityFlagsUi();
        UpdateTransferSettingsSummary();
        _btnRemoteArchive.Content = T("action.remote_archive_label") + " " + FormatArchiveModeShort();

        if (!pwDecryptOk || !tokDecryptOk)
        {
            string warn = T("bm.decrypt_failed_warn", bm.Name);
            EnqueueLog($"[Credential Decrypt Warning] {bm.Name}: failed to decrypt saved credentials; preserving ciphertext.");
            _ = DesktopDialogs.ShowMessageAsync(this, T("app.err_title"), warn, _theme, isError: true);
        }
    }

    private async Task SaveCurrentBookmarkAsync()
    {
        var resolved = BuildConnectionResolutionFromUi();
        if (!string.IsNullOrWhiteSpace(resolved.ConflictMessage))
        {
            await DesktopDialogs.ShowMessageAsync(this, T("msg.conn_settings_conflict_title"), resolved.ConflictMessage, _theme, isError: true);
            return;
        }
        var info = resolved.Info;
        if (string.IsNullOrWhiteSpace(info.Host))
        {
            await DesktopDialogs.ShowMessageAsync(this, T("bm.save_err_title"), T("bar.host_ph"), _theme, isError: true);
            return;
        }

        string defaultName = _cmbBookmarks.SelectedIndex >= 0 && _cmbBookmarks.SelectedIndex < _filteredBookmarks.Count
            ? _filteredBookmarks[_cmbBookmarks.SelectedIndex].Name
            : info.Host;
        string? name = await DesktopDialogs.ShowInputAsync(this, T("menu.conn.save_bm"), T("bar.bookmark"), defaultName, _theme);
        if (string.IsNullOrWhiteSpace(name)) return;

        var bm = new FtpBookmark
        {
            Name = name.Trim(),
            Host = info.Host,
            Port = info.Port,
            User = info.User,
            Encryption = info.Encryption,
            LockFtpEncryption = info.Encryption.IsFtpFamily() && info.Encryption != EncryptionOption.Auto,
            AllowInvalidCert = info.AllowInvalidCert,
            EnableFolderFilter = _chkFilter.IsChecked == true,
            FilterFolder = (_txtFilter.Text ?? "").Trim(),
            Workers = (int)(_nudWorkers.Value ?? 5),
            LocalDir = _currentLocalDir,
            InitialRemoteDir = FtpTransferEngine.NormalizeRemotePath(
                string.IsNullOrWhiteSpace(_txtRemotePath.Text) ? _currentRemotePath : _txtRemotePath.Text),
            EnableUploadBackup = _chkUploadBackup.IsChecked == true,
            UploadBackupDir = (_txtUploadBackupDir.Text ?? "").Trim(),
            RemoteOldFileArchiveMode = _settings.RemoteOldFileArchiveMode,
            RemoteArchiveTrashDir = _settings.RemoteArchiveTrashDir,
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
        FtpTransferEngine.ApplyNormalizedConnectionInfoToBookmark(bm, info, _connExplicitState, resolved);
        try
        {
            // P2-03 (v1.1.3) / P2-01 (v1.1.10): 認証情報を変更していない場合は元の暗号文を引き継ぎ、
            // 不要な再暗号化を回避しつつ暗号化例外も try ブロック内で安全に捕捉する
            bm.EncryptedPassword = BookmarkManager.ResolveEncryptedSecretForSave(
                bm.Name,
                _loadedBookmarkName,
                info.Password,
                _loadedBookmarkPlainPassword,
                _loadedBookmarkEncryptedPassword,
                _loadedBookmarkPasswordDecryptOk);

            bm.EncryptedS3SessionToken = BookmarkManager.ResolveEncryptedSecretForSave(
                bm.Name,
                _loadedBookmarkName,
                info.S3SessionToken,
                _loadedBookmarkPlainS3Token,
                _loadedBookmarkEncryptedS3Token,
                _loadedBookmarkS3TokenDecryptOk);

            _bookmarks = BookmarkManager.UpsertAtomic(bm);
            _hasUnsavedSiteProtectionChanges = false;
            UpdateSiteProtectionButtonLabel();
            UpdateConnectionSecurityFlagsUi();
            bool keptUndecryptedPw = !_loadedBookmarkPasswordDecryptOk &&
                                     string.IsNullOrEmpty(info.Password) &&
                                     string.Equals(bm.EncryptedPassword, _loadedBookmarkEncryptedPassword, StringComparison.Ordinal);
            bool keptUndecryptedTok = !_loadedBookmarkS3TokenDecryptOk &&
                                      string.IsNullOrEmpty(info.S3SessionToken) &&
                                      string.Equals(bm.EncryptedS3SessionToken, _loadedBookmarkEncryptedS3Token, StringComparison.Ordinal);
            _loadedBookmarkName = bm.Name;
            _loadedBookmarkPlainPassword = info.Password;
            _loadedBookmarkEncryptedPassword = bm.EncryptedPassword;
            _loadedBookmarkPasswordDecryptOk = !keptUndecryptedPw;
            _loadedBookmarkPlainS3Token = info.S3SessionToken;
            _loadedBookmarkEncryptedS3Token = bm.EncryptedS3SessionToken;
            _loadedBookmarkS3TokenDecryptOk = !keptUndecryptedTok;

            ApplyBookmarkFilter();
            EnqueueLog($"Bookmark saved: {bm.Name}");

            // P2-05 (v1.1.10): ローカル鍵ファイル (.master.key) を使用して認証情報を保存した場合は保存先パスを明示通知
            if (!string.IsNullOrEmpty(bm.EncryptedPassword) || !string.IsNullOrEmpty(bm.EncryptedS3SessionToken))
            {
                var keyStatus = PlatformServices.SecretProtector.GetCredentialStorageStatus();
                if (keyStatus.IsFileFallback && !_keyFileNoticeShown)
                {
                    _keyFileNoticeShown = true;
                    EnqueueLog(T("bm.keyfile_location_log", keyStatus.KeyLocationDescription));
                    await DesktopDialogs.ShowMessageAsync(
                        this,
                        "FTPDX",
                        T("bm.keyfile_location_notice", keyStatus.KeyLocationDescription),
                        _theme,
                        isError: false);
                }
            }
        }
        catch (Exception ex)
        {
            EnqueueLog($"[Bookmark Save Error] {ex.Message}");
            await DesktopDialogs.ShowMessageAsync(this, T("bm.save_err_title"), T("bm.save_failed", ex.Message), _theme, isError: true);
        }
    }

    private async Task DeleteSelectedBookmarkAsync()
    {
        int idx = _cmbBookmarks.SelectedIndex;
        if (idx < 0 || idx >= _filteredBookmarks.Count) return;
        var bm = _filteredBookmarks[idx];
        if (!await DesktopDialogs.ShowConfirmAsync(this, T("bm.del_confirm_title"), T("bm.del_confirm", bm.Name), _theme, dangerAccent: true)) return;

        try
        {
            _bookmarks = BookmarkManager.DeleteAtomic(bm.Name);
            if (string.Equals(bm.Name, _loadedBookmarkName, StringComparison.OrdinalIgnoreCase))
            {
                _loadedBookmarkName = "";
                _loadedBookmarkPlainPassword = "";
                _loadedBookmarkEncryptedPassword = "";
                _loadedBookmarkPasswordDecryptOk = true;
                _loadedBookmarkPlainS3Token = "";
                _loadedBookmarkEncryptedS3Token = "";
                _loadedBookmarkS3TokenDecryptOk = true;
            }
            ResetEditSiteProtectionFields();
            ApplyBookmarkFilter();
            EnqueueLog($"Bookmark deleted: {bm.Name}");
        }
        catch (Exception ex)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("bm.del_err_title"), T("bm.del_failed", ex.Message), _theme, isError: true);
        }
    }

    private async Task OpenProtocolAdvancedAsync()
    {
        var updated = await DesktopDialogs.ShowProtocolAdvancedDialogAsync(this, GetSelectedProtocol(), _advancedOptions, _theme);
        if (updated != null)
        {
            var curProto = GetSelectedProtocol();
            _advancedOptions = updated;
            if (curProto.IsWebDav()) _connExplicitState.OnWebDavBasePathExplicitlySet();
            if (curProto.IsS3()) _connExplicitState.OnS3UseHttpExplicitlySet();
            OnProtocolChanged();
        }
    }

    private async Task ConnectAsync()
    {
        // P2-05 (v1.1.3): メニュー／ツールバー双方からの接続・切断重複実行を入口で厳格排他
        if (_isConnecting || _isDisconnecting || _isTransferring || _isRemoteMutationRunning || _isRecoveryOperationRunning) return;
        var resolved = BuildConnectionResolutionFromUi();
        if (!string.IsNullOrWhiteSpace(resolved.ConflictMessage))
        {
            await DesktopDialogs.ShowMessageAsync(this, T("msg.conn_settings_conflict_title"), resolved.ConflictMessage, _theme, isError: true);
            return;
        }
        var info = resolved.Info;
        if (string.IsNullOrWhiteSpace(info.Host))
        {
            await DesktopDialogs.ShowMessageAsync(this, T("msg.connect_err_title"), T("bar.host_ph"), _theme, isError: true);
            return;
        }

        int myConnectOp = Interlocked.Increment(ref _connectOpSeq);
        _isConnecting = true;
        bool connectedAndListed = false;
        InvalidateRemoteView(resetPathInput: false);
        UpdateActionButtons();
        UpdateConnectionBadge("Connecting");
        try
        {
            Func<SftpHostKeyPromptInfo, bool>? confirmSftp = info.Encryption.IsSftp()
                ? prompt =>
                {
                    if (Dispatcher.UIThread.CheckAccess()) return false;
                    return Dispatcher.UIThread.InvokeAsync(() => DesktopDialogs.ShowSftpHostKeyPromptAsync(this, prompt, _theme)).GetAwaiter().GetResult();
                }
                : null;

            Func<AutoFtpPlaintextFallbackPromptInfo, Task<bool>> confirmPlaintextFallback = async prompt =>
                await Dispatcher.UIThread.InvokeAsync(() =>
                    DesktopDialogs.ShowConfirmAsync(
                        this,
                        T("msg.auto_plaintext_fallback_title"),
                        T("msg.auto_plaintext_fallback_body", prompt.LastEncryptedMethod, prompt.Host, prompt.Port, prompt.EncryptedFailureReason),
                        _theme,
                        dangerAccent: true));

            var draftBm = BuildCurrentBookmarkDraftForContext(info);
            await _engine.ConnectAsync(info, EnqueueLog, CancellationToken.None, confirmSftp, confirmPlaintextFallback, activeBookmark: draftBm);
            var serverCtx = _engine.ActiveServerContext ?? ServerProtectionHelper.BuildActiveServerContext(_engine.ActiveSessionId, info, draftBm);
            UpdateConnectionBadge("Connected");
            UpdateActiveServerVisualIdentity();
            _lblStatusHost.Text = T("conn.ssl_host", _engine.ActiveConnectionDisplay);

            // P2-02 (v1.1.6) & v1.3.1: 初回フォルダ一覧の取得完了後に左右連動起点を確定し、イベント暴発を防止
            string initPath = string.IsNullOrWhiteSpace(_txtRemotePath.Text) ? "/" : _txtRemotePath.Text.Trim();
            await LoadRemoteDirectoryAsync(initPath, fromUserInput: true, allowDuringInitialConnect: true, triggerSync: false);
            _syncLocalRoot = !string.IsNullOrWhiteSpace(draftBm.LocalDir) && Directory.Exists(draftBm.LocalDir) ? draftBm.LocalDir : _currentLocalDir;
            _syncRemoteRoot = string.IsNullOrWhiteSpace(_currentRemotePath) ? "/" : FtpTransferEngine.NormalizeRemotePath(_currentRemotePath);
            _syncOutOfSync = false;
            _suppressSyncToggleEvent = true;
            try { _chkSyncBrowse.IsChecked = serverCtx.SyncBrowsingDefaultEnabled; }
            finally { _suppressSyncToggleEvent = false; }
            if (serverCtx.SyncBrowsingDefaultEnabled)
            {
                EnqueueLog(T("sync.enabled_roots", _syncLocalRoot, _syncRemoteRoot));
            }
            await RefreshDiffComparisonAsync();
            connectedAndListed = true;
        }
        catch (Exception ex)
        {
            UpdateConnectionBadge("Disconnected");
            EnqueueLog($"[Connect Error] {ex.Message}");
            await DesktopDialogs.ShowMessageAsync(this, T("msg.connect_err_title"), T("msg.connect_err", ex.Message), _theme, isError: true);
        }
        finally
        {
            if (myConnectOp == Volatile.Read(ref _connectOpSeq))
            {
                _isConnecting = false;
            }
            UpdateActionButtons();
        }

        if (connectedAndListed && !IsAnyOperationBusy && _engine.IsConfigured)
        {
            // P2-01 (v1.4.3): 接続後確認とバッジ表示で同一の非同期取得結果を共用し、失敗時も未処理例外にせず Failed バッジ＋ログで通知
            var recState = await RefreshPendingRecoveryBadgeAsync();
            if (recState.Status == PendingRecoveryCheckStatus.Failed)
            {
                EnqueueLog($"[Recovery Check Error] {recState.ErrorMessage}");
            }
            else if (recState.Status == PendingRecoveryCheckStatus.Loaded && recState.Count > 0)
            {
                string recPrompt = _engine.IsReadOnlySession
                    ? T("recovery.connect_readonly_deferred", recState.Count, _engine.ActiveConnectionDisplay)
                    : T("recovery.connect_prompt", recState.Count, _engine.ActiveConnectionDisplay);
                bool openNow = await DesktopDialogs.ShowConfirmAsync(
                    this,
                    T("recovery.title"),
                    recPrompt,
                    _theme);
                if (openNow)
                {
                    await OpenPendingRecoveryAsync();
                }
            }
        }
    }

    private async Task DisconnectAsync()
    {
        if (_isConnecting || _isDisconnecting || _isTransferring || _isRemoteMutationRunning || _isRecoveryOperationRunning) return;
        _isDisconnecting = true;
        UpdateActionButtons();
        try
        {
            await _engine.DisconnectAsync();
            _checkedRemotePaths.Clear(); _autoCheckedRemotePaths.Clear();
            _currentDiffResult = DirectoryDiffResult.Empty;
            Interlocked.Increment(ref _pendingRecoveryCheckSeq);
            _cachedPendingRecoveryState = new PendingRecoveryBadgeState(PendingRecoveryCheckStatus.Unknown, 0);
            _syncOutOfSync = false;
            _suppressSyncToggleEvent = true;
            try { _chkSyncBrowse.IsChecked = false; }
            finally { _suppressSyncToggleEvent = false; }
            InvalidateRemoteView(resetPathInput: true);
            UpdateConnectionBadge("Disconnected");
            UpdateActiveServerVisualIdentity();
            RenderLocalItems();
        }
        finally
        {
            _isDisconnecting = false;
            UpdateActionButtons();
        }
    }

    private void UpdateConnectionBadge(string state)
    {
        switch (state)
        {
            case "Connected":
                _lblConnBadge.Text = T("conn.connected");
                _lblConnBadge.Foreground = _theme.AccentSuccess;
                _lblStatusConn.Text = T("conn.ssl_connected");
                UpdateActionButtons();
                break;
            case "Connecting":
            case "Reconnecting":
                _lblConnBadge.Text = T("conn.connecting");
                _lblConnBadge.Foreground = _theme.AccentWarning;
                _btnDisconnect.IsEnabled = false;
                _lblStatusConn.Text = T("conn.ssl_connecting");
                break;
            default:
                _lblConnBadge.Text = T("conn.disconnected");
                _lblConnBadge.Foreground = _theme.TextSecondary;
                _btnDisconnect.IsEnabled = false;
                _lblStatusConn.Text = T("conn.ssl_disconnected");
                _lblStatusHost.Text = "";
                _lblStatusHint.Text = T("status.hint");
                break;
        }
    }

    private void LoadLocalDirectory(string dirPath, bool triggerSync = true)
    {
        try
        {
            string full = Path.GetFullPath(dirPath);
            if (!Directory.Exists(full)) return;

            bool dirChanged = !string.Equals(_currentLocalDir, full, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            _currentLocalDir = full;
            _txtLocalPath.Text = full;
            _settings.LastLocalDir = full;
            if (dirChanged)
            {
                _checkedLocalPaths.Clear(); _autoCheckedLocalPaths.Clear();
                if (_settings.ClearSearchOnDirectoryChange && _txtLocalSearch != null && !string.IsNullOrEmpty(_txtLocalSearch.Text)) _txtLocalSearch.Text = "";
            }

            var di = new DirectoryInfo(full);
            var enumOpts = new EnumerationOptions { IgnoreInaccessible = true, ReturnSpecialDirectories = false, AttributesToSkip = 0 };
            var cache = new List<LocalPaneItem>();
            foreach (var d in di.EnumerateDirectories("*", enumOpts))
            {
                try { cache.Add(new LocalPaneItem(d.Name, d.FullName, true, false, 0, d.LastWriteTime, T("type.folder"), d.LastWriteTimeUtc, DirectoryDiffEngine.IsHiddenLocalItem(d.Name, d.Attributes))); } catch { }
            }
            foreach (var f in di.EnumerateFiles("*", enumOpts))
            {
                try { cache.Add(new LocalPaneItem(f.Name, f.FullName, false, false, f.Length, f.LastWriteTime, T("type.file"), f.LastWriteTimeUtc, DirectoryDiffEngine.IsHiddenLocalItem(f.Name, f.Attributes))); } catch { }
            }
            _cachedLocalItems = cache;
            if (!dirChanged && _checkedLocalPaths.Count > 0)
            {
                var liveSet = new HashSet<string>(cache.Select(x => x.FullPath), OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                _checkedLocalPaths.IntersectWith(liveSet);
            }
            _localSortColumn = "modified"; _localSortAsc = false;
        RenderLocalItems();

            if (triggerSync && !_suppressSyncNavigation && _chkSyncBrowse?.IsChecked == true && _engine.IsConfigured) _ = TrySyncRemoteFromLocalAsync(full);
            else _ = RefreshDiffComparisonAsync();
        }
        catch (Exception ex) { EnqueueLog($"[Local Error] {ex.Message}"); }
    }

    private DiffFilterMode GetSelectedDiffFilterMode()
    {
        int idx = _cmbDiffFilter?.SelectedIndex ?? 0;
        return Enum.IsDefined(typeof(DiffFilterMode), idx) ? (DiffFilterMode)idx : DiffFilterMode.All;
    }

    private void RenderLocalItems()
    {
        if (string.IsNullOrWhiteSpace(_currentLocalDir)) return;
        _localItems.Clear();

        var parent = Directory.GetParent(_currentLocalDir);
        if (parent != null) _localItems.Add(new LocalPaneItem("..", parent.FullName, true, true, 0, DateTime.MinValue, T("type.parent")));

        string kw = (_txtLocalSearch?.Text ?? "").Trim();
        bool showHidden = _chkShowHidden?.IsChecked ?? _settings.ShowHiddenFiles;
        bool diffActive = (_chkDiffHighlight?.IsChecked == true) && !_syncOutOfSync && IsRemoteViewBoundToActiveSession();
        var diffFilter = GetSelectedDiffFilterMode();

        IEnumerable<LocalPaneItem> SortLocal(IEnumerable<LocalPaneItem> src) => (_localSortColumn, _localSortAsc) switch
        {
            ("size", true) => src.OrderBy(x => x.Size).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase),
            ("size", false) => src.OrderByDescending(x => x.Size).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase),
            ("modified", true) => src.OrderBy(x => x.Modified).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase),
            ("modified", false) => src.OrderByDescending(x => x.Modified).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase),
            ("type", true) => src.OrderBy(x => x.TypeLabel, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase),
            ("type", false) => src.OrderByDescending(x => x.TypeLabel, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase),
            (_, false) => src.OrderByDescending(x => x.Name, StringComparer.OrdinalIgnoreCase),
            _ => src.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
        };

        var filtered = _cachedLocalItems.Where(x => showHidden || !x.IsHidden).Where(x => DirectoryDiffEngine.MatchesNameFilter(x.Name, kw));
        foreach (var src in SortLocal(filtered.Where(x => x.IsDirectory)).Concat(SortLocal(filtered.Where(x => !x.IsDirectory))))
        {
            FileDiffItemResult? diff = null;
            if (diffActive)
            {
                _currentDiffResult.LocalByFullPath.TryGetValue(src.FullPath, out diff);
                if (diff != null && !DirectoryDiffEngine.MatchesDiffFilter(diff.Status, diffFilter)) continue;
            }
            var row = new LocalPaneItem(src.Name, src.FullPath, src.IsDirectory, false, src.Size, src.Modified, src.TypeLabel, src.ModifiedUtc, src.IsHidden);
            if (diffActive && diff != null && diff.Status != FileDiffStatus.Uncompared)
            {
                var st = DirectoryDiffEngine.GetVisualStyle(diff.Status, _theme.IsDark);
                row.DiffBadge = st.BadgeText; row.DiffForegroundHex = st.ForegroundHex; row.DiffBackgroundHex = st.BackgroundHex;
                row.DiffTooltip = DirectoryDiffEngine.FormatDiffTooltip(src.Name, diff, T);
            }
            _suppressItemCheckEvents = true;
            try { row.IsChecked = _checkedLocalPaths.Contains(src.FullPath); }
            finally { _suppressItemCheckEvents = false; }

            row.PropertyChanged += (_, _) =>
            {
                if (_suppressItemCheckEvents) return;
                if (row.IsChecked) { _checkedLocalPaths.Add(row.FullPath); if (!_isApplyingAutoSelectionCheck) _autoCheckedLocalPaths.Remove(row.FullPath); }
                else { _checkedLocalPaths.Remove(row.FullPath); _autoCheckedLocalPaths.Remove(row.FullPath); }
                if (row.IsChecked) { _checkedRemotePaths.Clear(); _autoCheckedRemotePaths.Clear(); UncheckAllRemoteItemsSilently(); }
                UpdateLocalSummary(); UpdateRemoteSummary(); UpdateActionButtons();
            };
            _localItems.Add(row);
        }

        RecalculateLocalColumnWidths();
        UpdateLocalSummary();
        UpdateActionButtons();
    }

    private void NavigateLocalUp()
    {
        if (string.IsNullOrWhiteSpace(_currentLocalDir)) return;
        var parent = Directory.GetParent(_currentLocalDir);
        if (parent != null) LoadLocalDirectory(parent.FullName);
    }

    private async Task BrowseLocalDirAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider == null) return;
        var picked = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = T("pane.local_title"), AllowMultiple = false });
        string? path = picked.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path)) LoadLocalDirectory(path);
    }

    private async Task BrowseUploadBackupDirAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider == null) return;
        var picked = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = T("action.backup_check"), AllowMultiple = false });
        string? path = picked.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path)) _txtUploadBackupDir.Text = path;
    }

    private async Task CreateLocalFolderAsync()
    {
        string? name = await DesktopDialogs.ShowInputAsync(this, T("ctx.local.mkdir"), T("pane.new_folder"), "", _theme);
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            string dest = Path.Combine(_currentLocalDir, name.Trim());
            Directory.CreateDirectory(dest);
            LoadLocalDirectory(_currentLocalDir);
        }
        catch (Exception ex)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("app.err_title"), ex.Message, _theme, isError: true);
        }
    }

    private async Task LoadRemoteDirectoryAsync(string path, bool fromUserInput = false, bool allowDuringInitialConnect = false, bool triggerSync = true)
    {
        if (!_engine.IsConfigured || _isDisconnecting || (_isConnecting && !allowDuringInitialConnect)) return;
        int seq = Interlocked.Increment(ref _remoteLoadSeq);
        string reqSession = _engine.ActiveSessionId;
        _remoteListValid = false;
        UpdateActionButtons();

        try
        {
            string target = fromUserInput
                ? FtpTransferEngine.NormalizeRemotePath(path)
                : FtpTransferEngine.ValidateExactRemotePath(path);
            var items = await _engine.ListDirectoryAsync(target, CancellationToken.None);
            if (seq != Volatile.Read(ref _remoteLoadSeq) || !string.Equals(reqSession, _engine.ActiveSessionId, StringComparison.Ordinal))
            {
                return;
            }

            bool remoteDirChanged = !string.Equals(_remoteLoadedPath, target, StringComparison.Ordinal);
            if (remoteDirChanged)
            {
                _checkedRemotePaths.Clear(); _autoCheckedRemotePaths.Clear();
                if (_settings.ClearSearchOnDirectoryChange && !string.IsNullOrEmpty(_txtRemoteSearch.Text)) _txtRemoteSearch.Text = "";
            }
            _cachedRemoteItems = items;
            if (!remoteDirChanged && _checkedRemotePaths.Count > 0)
            {
                var liveRem = new HashSet<string>(items.Where(x => x.Name is not ("." or "..")).Select(x => x.FullName), StringComparer.Ordinal);
                _checkedRemotePaths.IntersectWith(liveRem);
            }
            _currentRemotePath = target;
            _remoteLoadedPath = target;
            _remoteLoadedSessionId = reqSession;
            _remoteListValid = true;
            _txtRemotePath.Text = target;
            UpdateActiveServerVisualIdentity();
            RenderRemoteItems();
            UpdateActionButtons();
            if (triggerSync && !_suppressSyncNavigation && _chkSyncBrowse?.IsChecked == true) TrySyncLocalFromRemote(target);
            await RefreshDiffComparisonAsync();

            var unsupported = _engine.LastBrowseUnsupportedEntries;
            if (unsupported.Count > 0)
            {
                string sample = string.Join(", ", unsupported.Take(3).Select(u => u.RawKey));
                if (unsupported.Count > 3) sample += $" (+{unsupported.Count - 3})";
                EnqueueLog(T("s3.unsupported_keys_skipped_log", target, unsupported.Count, sample, unsupported[0].Reason));
                _lblStatusHint.Text = T("s3.unsupported_keys_skipped_status", unsupported.Count, sample);
            }
            else
            {
                _lblStatusHint.Text = T("status.hint");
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
                _remoteItems.Clear();
                UpdateRemoteSummary();
                UpdateActionButtons();
                EnqueueLog($"[Listing Error] {ex.Message}");
            }
        }
    }

    private void RenderRemoteItems()
    {
        _remoteItems.Clear();
        if (_currentRemotePath != "/")
        {
            string trimmed = _currentRemotePath.TrimEnd('/');
            int idx = trimmed.LastIndexOf('/');
            string parentPath = idx <= 0 ? "/" : trimmed[..idx];
            _remoteItems.Add(new RemotePaneItem("..", parentPath, FtpObjectType.Directory, isParent: true, 0, DateTime.MinValue, T("type.parent")));
        }

        string kw = (_txtRemoteSearch?.Text ?? "").Trim();
        bool showHidden = _chkShowHidden?.IsChecked ?? _settings.ShowHiddenFiles;
        bool diffActive = (_chkDiffHighlight?.IsChecked == true) && !_syncOutOfSync && IsRemoteViewBoundToActiveSession();
        var diffFilter = GetSelectedDiffFilterMode();
        var filtered = _cachedRemoteItems
            .Where(x => x.Name is not ("." or ".."))
            .Where(x => showHidden || !DirectoryDiffEngine.IsHiddenRemoteItem(x.Name))
            .Where(x => DirectoryDiffEngine.MatchesNameFilter(x.Name, kw));

        IEnumerable<FtpListItem> SortRemote(IEnumerable<FtpListItem> src) => (_remoteSortColumn, _remoteSortAsc) switch
        {
            ("size", true) => src.OrderBy(x => x.Size).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase),
            ("size", false) => src.OrderByDescending(x => x.Size).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase),
            ("modified", true) => src.OrderBy(x => x.Modified).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase),
            ("modified", false) => src.OrderByDescending(x => x.Modified).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase),
            ("type", true) => src.OrderBy(x => x.Type).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase),
            ("type", false) => src.OrderByDescending(x => x.Type).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase),
            ("permissions", true) => src.OrderBy(x => RemotePermissionHelper.GetSortKey(x)).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase),
            ("permissions", false) => src.OrderByDescending(x => RemotePermissionHelper.GetSortKey(x)).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase),
            (_, false) => src.OrderByDescending(x => x.Name, StringComparer.OrdinalIgnoreCase),
            _ => src.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
        };

        var sortedDirs = SortRemote(filtered.Where(x => x.Type == FtpObjectType.Directory));
        var sortedFiles = SortRemote(filtered.Where(x => x.Type != FtpObjectType.Directory));

        foreach (var item in sortedDirs.Concat(sortedFiles))
        {
            FileDiffItemResult? diff = null;
            if (diffActive)
            {
                _currentDiffResult.RemoteByFullPath.TryGetValue(item.FullName, out diff);
                if (diff != null && !DirectoryDiffEngine.MatchesDiffFilter(diff.Status, diffFilter)) continue;
            }
            string typeLabel = item.Type == FtpObjectType.Directory ? T("type.folder") : T("type.file");
            var row = new RemotePaneItem(item.Name, item.FullName, item.Type, isParent: false, item.Size, item.Modified, typeLabel, item);
            if (diffActive && diff != null && diff.Status != FileDiffStatus.Uncompared)
            {
                var st = DirectoryDiffEngine.GetVisualStyle(diff.Status, _theme.IsDark);
                row.DiffBadge = st.BadgeText; row.DiffForegroundHex = st.ForegroundHex; row.DiffBackgroundHex = st.BackgroundHex;
                row.DiffTooltip = DirectoryDiffEngine.FormatDiffTooltip(item.Name, diff, T);
            }
            _suppressItemCheckEvents = true;
            try { row.IsChecked = _checkedRemotePaths.Contains(item.FullName); }
            finally { _suppressItemCheckEvents = false; }

            row.PropertyChanged += (_, _) =>
            {
                if (_suppressItemCheckEvents) return;
                if (row.IsChecked) { _checkedRemotePaths.Add(row.FullName); if (!_isApplyingAutoSelectionCheck) _autoCheckedRemotePaths.Remove(row.FullName); }
                else { _checkedRemotePaths.Remove(row.FullName); _autoCheckedRemotePaths.Remove(row.FullName); }
                if (row.IsChecked) { _checkedLocalPaths.Clear(); _autoCheckedLocalPaths.Clear(); UncheckAllLocalItemsSilently(); }
                UpdateLocalSummary(); UpdateRemoteSummary(); UpdateActionButtons();
            };
            _remoteItems.Add(row);
        }

        RecalculateRemoteColumnWidths();
        UpdateRemoteSummary();
        UpdateActionButtons();
    }

    private async Task NavigateRemoteUpAsync()
    {
        if (!_engine.IsConfigured || IsConnectionTransitioning || _currentRemotePath == "/") return;
        string trimmed = _currentRemotePath.TrimEnd('/');
        int idx = trimmed.LastIndexOf('/');
        string parent = idx <= 0 ? "/" : trimmed[..idx];
        await LoadRemoteDirectoryAsync(parent);
    }

    private async Task CreateRemoteFolderAsync()
    {
        if (!CanStartRemoteTransferOrMutation()) return;
        if (!await EnsureRemoteWriteAllowedAndConfirmAsync(T("pane.new_folder"), _remoteLoadedPath)) return;
        string targetSession = _engine.ActiveSessionId;
        string basePath = _remoteLoadedPath;
        string? name = await DesktopDialogs.ShowInputAsync(this, T("ctx.remote.mkdir"), T("pane.new_folder"), "", _theme);
        if (string.IsNullOrWhiteSpace(name)) return;
        if (!TransferSessionGuard.CanProceedWithConfirmedTarget(IsRemoteViewBoundToActiveSession(), targetSession, _engine.ActiveSessionId, basePath, _remoteLoadedPath))
        {
            await DesktopDialogs.ShowMessageAsync(this, "FTPDX", T("msg.session_changed_abort"), _theme);
            return;
        }
        string target = basePath == "/" ? "/" + name.Trim() : basePath.TrimEnd('/') + "/" + name.Trim();
        _isRemoteMutationRunning = true;
        UpdateActionButtons();
        try
        {
            await _engine.CreateDirectoryAsync(target, CancellationToken.None);
            await LoadRemoteDirectoryAsync(basePath);
        }
        catch (Exception ex)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("app.err_title"), ex.Message, _theme, isError: true);
        }
        finally
        {
            _isRemoteMutationRunning = false;
            UpdateActionButtons();
        }
    }

    private async Task RenameSelectedRemoteItemAsync()
    {
        if (!CanStartRemoteTransferOrMutation()) return;
        if (_lvRemote.SelectedItem is not RemotePaneItem sel || sel.IsParent) return;
        if (!await EnsureRemoteWriteAllowedAndConfirmAsync(T("ctx.remote.rename"), sel.FullName)) return;
        string targetSession = _engine.ActiveSessionId;
        string basePath = _remoteLoadedPath;
        string? newName = await DesktopDialogs.ShowInputAsync(this, T("ctx.remote.rename"), sel.Name, sel.Name, _theme);
        if (string.IsNullOrWhiteSpace(newName) || string.Equals(newName.Trim(), sel.Name, StringComparison.Ordinal)) return;
        if (!TransferSessionGuard.CanProceedWithConfirmedTarget(IsRemoteViewBoundToActiveSession(), targetSession, _engine.ActiveSessionId, basePath, _remoteLoadedPath))
        {
            await DesktopDialogs.ShowMessageAsync(this, "FTPDX", T("msg.session_changed_abort"), _theme);
            return;
        }

        string parent = basePath == "/" ? "" : basePath.TrimEnd('/');
        string destPath = $"{parent}/{newName.Trim()}";
        _isRemoteMutationRunning = true;
        UpdateActionButtons();
        try
        {
            await _engine.RenameAsync(sel.FullName, destPath, CancellationToken.None, isDirectory: sel.IsDirectory);
            await LoadRemoteDirectoryAsync(basePath);
        }
        catch (Exception ex)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("app.err_title"), ex.Message, _theme, isError: true);
        }
        finally
        {
            _isRemoteMutationRunning = false;
            UpdateActionButtons();
        }
    }

    private async Task ChangeSelectedRemotePermissionsAsync()
    {
        if (!CanStartRemoteTransferOrMutation()) return;
        if (!await EnsureRemoteWriteAllowedAndConfirmAsync(T("ctx.remote.chmod"), _remoteLoadedPath)) return;
        if (!_engine.SupportsRemoteChmod)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("chmod.title"), T("chmod.not_supported"), _theme);
            return;
        }

        var checkedRows = _remoteItems.Where(x => x.IsChecked && !x.IsParent).ToList();
        var targetRows = checkedRows.Count > 0
            ? checkedRows
            : (_lvRemote.SelectedItem is RemotePaneItem sel && !sel.IsParent ? new List<RemotePaneItem> { sel } : new List<RemotePaneItem>());
        if (targetRows.Count == 0) return;

        // P2-04 (v1.1.29): 直接選択・チェック混在のシンボリックリンクは安全のため対象外とする
        int preSkippedSymlinks = targetRows.Count(x => x.ObjectType == FtpObjectType.Link);
        var actionableRows = targetRows.Where(x => x.ObjectType != FtpObjectType.Link).ToList();
        if (actionableRows.Count == 0)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("chmod.title"), T("chmod.only_symlinks"), _theme);
            return;
        }

        string targetSession = _engine.ActiveSessionId;
        string basePath = _remoteLoadedPath;
        int directoryTargetCount = actionableRows.Count(x => x.IsDirectory);
        bool hasDir = directoryTargetCount > 0;

        // P2-03 (v1.2.1): 単一選択で一覧情報から属性を取得できない場合（MLSD で 0000 が欠落したフォルダ等）のみ、
        // ダイアログ表示前にサーバーへ 1 回だけ個別照会して正確な現在属性（000 等）を取得する。
        RemotePermissions? probedSinglePerms = null;
        if (actionableRows.Count == 1 && !RemotePermissionHelper.TryExtractFromFtpListItem(actionableRows[0].SourceItem, out _))
        {
            probedSinglePerms = await _engine.TryGetLivePermissionsAsync(
                actionableRows[0].FullName,
                actionableRows[0].IsDirectory,
                CancellationToken.None);
            if (!TransferSessionGuard.CanProceedWithConfirmedTarget(IsRemoteViewBoundToActiveSession(), targetSession, _engine.ActiveSessionId, basePath, _remoteLoadedPath))
            {
                await DesktopDialogs.ShowMessageAsync(this, "FTPDX", T("msg.session_changed_abort"), _theme);
                return;
            }
        }

        var initialState = ChmodDialogInputHelper.ResolveInitialDialogState(actionableRows.Select(x => x.SourceItem).ToList(), probedSinglePerms);
        string targetSummary = actionableRows.Count == 1
            ? T("chmod.target_single", actionableRows[0].FullName)
            : T("chmod.target_multi", actionableRows.Count);
        if (preSkippedSymlinks > 0)
        {
            targetSummary += T("chmod.skipped_symlinks_note", preSkippedSymlinks);
        }

        var choice = await DesktopDialogs.ShowChmodDialogAsync(
            this,
            targetSummary,
            initialState,
            _engine.ActiveConnectionDisplay,
            hasDir,
            directoryTargetCount,
            _theme);
        if (choice == null) return;

        if (!TransferSessionGuard.CanProceedWithConfirmedTarget(IsRemoteViewBoundToActiveSession(), targetSession, _engine.ActiveSessionId, basePath, _remoteLoadedPath))
        {
            await DesktopDialogs.ShowMessageAsync(this, "FTPDX", T("msg.session_changed_abort"), _theme);
            return;
        }

        var targets = targetRows
            .Select(x =>
            {
                bool hasEp = RemotePermissionHelper.TryExtractFromFtpListItem(x.SourceItem, out var ep);
                if (!hasEp && probedSinglePerms.HasValue && actionableRows.Count == 1 &&
                    string.Equals(x.FullName, actionableRows[0].FullName, StringComparison.Ordinal))
                {
                    ep = probedSinglePerms.Value;
                    hasEp = true;
                }
                int? knownSpecial = hasEp ? ep.Special : null;
                int? knownBasic = hasEp ? (ep.Owner * 100 + ep.Group * 10 + ep.Others) : null;
                return new RemoteSelectionTarget(
                    x.FullName,
                    x.Name,
                    x.IsDirectory,
                    x.Size,
                    IsSymlink: x.ObjectType == FtpObjectType.Link,
                    KnownSpecialBits: knownSpecial,
                    KnownBasicMode: knownBasic);
            })
            .ToList();

        _isRemoteMutationRunning = true;
        _remoteMutationCts = new CancellationTokenSource();
        UpdateProgressText(T("chmod.running"));
        UpdateActionButtons();
        try
        {
            var res = await _engine.ChangePermissionsAsync(
                targets,
                choice.Permissions.DecimalOctalMode,
                choice.Recursive,
                choice.ApplyToFiles,
                choice.ApplyToDirectories,
                EnqueueLog,
                _remoteMutationCts.Token,
                applySpecialBits: choice.ApplySpecialBits);

            await LoadRemoteDirectoryAsync(basePath);

            string skipNote = res.SkippedSymlinkCount > 0
                ? T("chmod.skipped_symlinks_note", res.SkippedSymlinkCount)
                : "";
            string warnNote = "";
            if (res.Warnings is { Count: > 0 } warnList)
            {
                string warnPreview = string.Join("\n", warnList.Take(4).Select(w => $"  - {w}"));
                if (warnList.Count > 4) warnPreview += "\n" + T("msg.upload_confirm_more", warnList.Count - 4);
                warnNote = T("chmod.warnings_note", warnList.Count, warnPreview);
            }
            string shownOctal = ChmodDialogInputHelper.FormatEditorText(choice.Permissions, choice.ApplySpecialBits);
            string shownSym = ChmodDialogInputHelper.FormatPreviewSymbolic(choice.Permissions, choice.ApplySpecialBits);

            if (res.IsCanceled)
            {
                string uncertainNote = "";
                if (res.UncertainCount > 0)
                {
                    var uList = res.UncertainPaths ?? new List<string>();
                    string preview = string.Join("\n", uList.Take(5).Select(p => $"  - {p}"));
                    if (uList.Count > 5) preview += "\n" + T("msg.upload_confirm_more", uList.Count - 5);
                    uncertainNote = T("chmod.uncertain_note", res.UncertainCount, preview);
                }
                string errNote = res.Errors.Count > 0
                    ? "\n\n" + string.Join("\n", res.Errors.Take(4))
                    : "";
                string unscannedNote = res.UnscannedDirectoryCount > 0
                    ? T("chmod.unscanned_dirs_note", res.UnscannedDirectoryCount)
                    : "";
                await DesktopDialogs.ShowMessageAsync(
                    this,
                    T("chmod.title"),
                    T("chmod.canceled", res.SucceededCount, res.UncertainCount, res.FailedCount, res.UnprocessedCount) + unscannedNote + skipNote + warnNote + uncertainNote + errNote,
                    _theme,
                    isError: true);
            }
            else if (res.FailedCount == 0)
            {
                EnqueueLog($"CHMOD complete: {shownOctal} ({shownSym}) ({res.SucceededCount} item(s), skipped symlinks={res.SkippedSymlinkCount})");
                await DesktopDialogs.ShowMessageAsync(
                    this,
                    T("chmod.title"),
                    T("chmod.done", shownOctal, shownSym, res.SucceededCount) + skipNote + warnNote,
                    _theme,
                    isError: warnNote.Length > 0);
            }
            else
            {
                string errDetail = string.Join("\n", res.Errors.Take(6));
                if (res.Errors.Count > 6) errDetail += "\n" + T("msg.upload_confirm_more", res.Errors.Count - 6);
                string msg = (res.SucceededCount > 0
                    ? T("chmod.partial", res.SucceededCount, res.FailedCount, errDetail)
                    : T("chmod.failed", errDetail)) + skipNote + warnNote;
                await DesktopDialogs.ShowMessageAsync(this, T("chmod.title"), msg, _theme, isError: true);
            }
        }
        catch (OperationCanceledException)
        {
            var (remConf, remUnsc) = FtpTransferEngine.ComputeCanceledTopTargetCounts(
                targets, choice.Recursive, choice.ApplyToFiles, choice.ApplyToDirectories);
            string unscannedNote = remUnsc > 0 ? T("chmod.unscanned_dirs_note", remUnsc) : "";
            await DesktopDialogs.ShowMessageAsync(this, T("chmod.title"), T("chmod.canceled", 0, 0, 0, remConf) + unscannedNote, _theme, isError: true);
            await LoadRemoteDirectoryAsync(basePath);
        }
        catch (Exception ex)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("chmod.title"), T("chmod.failed", ex.Message), _theme, isError: true);
            await LoadRemoteDirectoryAsync(basePath);
        }
        finally
        {
            _remoteMutationCts?.Dispose();
            _remoteMutationCts = null;
            _isRemoteMutationRunning = false;
            UpdateProgressText(T("status.ready"));
            UpdateActionButtons();
        }
    }

    private async Task DeleteSelectedRemoteItemAsync()
    {
        if (!CanStartRemoteTransferOrMutation()) return;
        if (_lvRemote.SelectedItem is not RemotePaneItem sel || sel.IsParent) return;
        if (!await EnsureRemoteWriteAllowedAndConfirmAsync(T("ctx.remote.delete"), sel.FullName)) return;
        string targetSession = _engine.ActiveSessionId;
        string basePath = _remoteLoadedPath;
        if (!await DesktopDialogs.ShowConfirmAsync(this, T("ctx.remote.delete"), $"{sel.FullName}", _theme, dangerAccent: true)) return;
        if (!TransferSessionGuard.CanProceedWithConfirmedTarget(IsRemoteViewBoundToActiveSession(), targetSession, _engine.ActiveSessionId, basePath, _remoteLoadedPath))
        {
            await DesktopDialogs.ShowMessageAsync(this, "FTPDX", T("msg.session_changed_abort"), _theme);
            return;
        }
        _isRemoteMutationRunning = true;
        UpdateActionButtons();
        try
        {
            await _engine.DeleteItemAsync(sel.FullName, sel.IsDirectory, CancellationToken.None);
            await LoadRemoteDirectoryAsync(basePath);
        }
        catch (Exception ex)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("app.err_title"), ex.Message, _theme, isError: true);
        }
        finally
        {
            _isRemoteMutationRunning = false;
            UpdateActionButtons();
        }
    }

    private async Task CopySelectedRemotePathAsync()
    {
        if (_lvRemote.SelectedItem is not RemotePaneItem sel || sel.IsParent) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard != null)
        {
            await top.Clipboard.SetTextAsync(sel.FullName);
        }
    }

    private List<LocalSelectionTarget> GetCheckedLocalTargets()
        => _cachedLocalItems.Where(x => _checkedLocalPaths.Contains(x.FullPath))
            .Select(x => new LocalSelectionTarget(x.FullPath, x.IsDirectory))
            .ToList();

    private List<RemoteSelectionTarget> GetCheckedRemoteTargets()
        => _cachedRemoteItems.Where(x => x.Name is not ("." or "..") && _checkedRemotePaths.Contains(x.FullName))
            .Select(x => new RemoteSelectionTarget(x.FullName, x.Name, x.Type == FtpObjectType.Directory, x.Size))
            .ToList();

    private async Task<(bool Ok, UploadBackupConfig? Config)> TryPrepareUploadBackupConfigAsync()
    {
        bool enabled = _chkUploadBackup.IsChecked == true;
        if (!enabled) return (true, null);

        string siteLabel = _engine.ActiveConnectionInfo?.Host ?? "site";
        string rawDir = (_txtUploadBackupDir.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(rawDir))
        {
            bool pickNow = await DesktopDialogs.ShowConfirmAsync(this, "FTPDX", T("backup.dir_required"), _theme);
            if (!pickNow) return (false, null);
            await BrowseUploadBackupDirAsync();
            rawDir = (_txtUploadBackupDir.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(rawDir)) return (false, null);
        }

        if (!UploadBackupConfigValidator.TryValidate(true, rawDir, siteLabel, out var cfg, out string err))
        {
            await DesktopDialogs.ShowMessageAsync(this, "FTPDX", T("backup.dir_invalid", err), _theme, isError: true);
            return (false, null);
        }
        return (true, cfg);
    }

    private RemoteOldFileArchiveConfig? BuildRemoteArchiveConfig()
    {
        if (_settings.RemoteOldFileArchiveMode == RemoteOldFileArchiveMode.Off) return null;
        return new RemoteOldFileArchiveConfig(_settings.RemoteOldFileArchiveMode, _settings.RemoteArchiveTrashDir);
    }

    private UploadOverwritePolicy BuildUploadOverwritePolicy()
        => new(_settings.AlwaysOverwriteOnUpload)
        {
            OnAlwaysOverwriteEnabled = () =>
            {
                _settings.AlwaysOverwriteOnUpload = true;
                AppSettingsManager.Save(_settings);
                Dispatcher.UIThread.Post(() => PopulateMenuItems(_menuBar));
            },
            ConfirmOverwriteAsync = info => Dispatcher.UIThread.InvokeAsync(() =>
                DesktopDialogs.ShowUploadOverwriteDialogAsync(this, info, _theme, _engine.ActiveServerContext)),
            ConfirmBatchPreservationReuploadAsync = async (pendingCount, presDir, normalBkOn, tok) =>
            {
                if (tok.IsCancellationRequested) return false;
                string bkLabel = normalBkOn ? "ON" : "OFF (復旧専用保全を実行)";
                return await Dispatcher.UIThread.InvokeAsync(async () =>
                    await DesktopDialogs.ShowConfirmAsync(
                        this,
                        T("recovery.preservation_confirm_title"),
                        T("recovery.preservation_confirm_body", pendingCount, presDir, bkLabel),
                        _theme,
                        dangerAccent: true));
            },
            ConfirmStrictServerMutationAsync = async (req, tok) =>
            {
                if (tok.IsCancellationRequested) return false;
                return await Dispatcher.UIThread.InvokeAsync(async () =>
                    await DesktopDialogs.ShowConfirmAsync(
                        this,
                        T("recovery.strict_confirm_title"),
                        T("recovery.strict_confirm_body", req.OperationKind, req.TargetPath, req.Summary),
                        _theme,
                        dangerAccent: true));
            }
        };

    private async Task<bool> EnsureRemoteArchiveSecurityAcknowledgedAsync(RemoteOldFileArchiveMode mode, string? trashDir)
    {
        if (mode == RemoteOldFileArchiveMode.Off) return true;
        var info = _engine.ActiveConnectionInfo ?? BuildConnectionInfoFromUi();
        string resourceKey = string.IsNullOrWhiteSpace(info.Host) ? "" : FtpTransferEngine.BuildResourceKey(info);
        string? effectiveTrash = trashDir;
        if (mode == RemoteOldFileArchiveMode.MoveToTrashDir && !string.IsNullOrWhiteSpace(trashDir))
        {
            try
            {
                string normTrash = FtpTransferEngine.ValidateAndNormalizeRemoteArchiveTrashDir(trashDir);
                effectiveTrash = FtpTransferEngine.ToCanonicalRemotePath(info, normTrash);
            }
            catch { }
        }

        if (!FtpTransferEngine.RequiresRemoteArchiveSecurityConfirmation(resourceKey, mode, effectiveTrash, _settings.AcknowledgedRemoteArchiveScopes))
        {
            return true;
        }

        string targetDisplay = string.IsNullOrWhiteSpace(info.Host) ? T("remote_archive.risk_target_unset") : FtpTransferEngine.FormatConnectionDisplay(info);
        string prompt = mode == RemoteOldFileArchiveMode.RenameInPlace
            ? T("remote_archive.risk_confirm_rename", targetDisplay)
            : T("remote_archive.risk_confirm_trash", targetDisplay, effectiveTrash ?? FtpTransferEngine.DefaultRemoteArchiveTrashDir);

        bool accepted = await DesktopDialogs.ShowConfirmAsync(this, T("remote_archive.risk_confirm_title"), prompt, _theme, dangerAccent: true);
        if (!accepted) return false;

        string scopeKey = FtpTransferEngine.BuildRemoteArchiveAckScopeKey(resourceKey, mode, effectiveTrash);
        if (!_settings.AcknowledgedRemoteArchiveScopes.Contains(scopeKey, StringComparer.Ordinal))
        {
            _settings.AcknowledgedRemoteArchiveScopes.Add(scopeKey);
            AppSettingsManager.Save(_settings);
        }
        return true;
    }

    private async Task StartUploadAsync(IReadOnlyList<LocalSelectionTarget>? explicitTargets = null)
    {
        if (!CanStartRemoteTransferOrMutation()) return;
        var targets = explicitTargets != null ? explicitTargets.ToList() : GetCheckedLocalTargets();
        if (targets.Count == 0) return;

        // P1-01 (v1.1.2): 確認ダイアログの前に接続セッションと確定済みリモートフォルダを固定
        string confirmedSessionId = _engine.ActiveSessionId;
        string confirmedRemoteTarget = _remoteLoadedPath;

        var (guardOk, backupCfg, planGuard) = await ValidateReadOnlyAndBackupAndWorkspaceForUploadAsync(targets.Select(t => t.LocalPath), confirmedRemoteTarget);
        if (!guardOk) return;

        var archiveCfg = BuildRemoteArchiveConfig();
        if (archiveCfg != null && !await EnsureRemoteArchiveSecurityAcknowledgedAsync(archiveCfg.Mode, archiveCfg.TrashDirectory)) return;

        if (!await ConfirmUploadWithProtectionAsync(targets, confirmedRemoteTarget, backupCfg, previewJobCount: null, previewTotalBytes: null)) return;

        // P1-01 (v1.1.2): 確認後にセッションまたは表示フォルダが変化していたら送信を安全中止
        if (!TransferSessionGuard.CanProceedWithConfirmedTarget(
                IsRemoteViewBoundToActiveSession(),
                confirmedSessionId,
                _engine.ActiveSessionId,
                confirmedRemoteTarget,
                _remoteLoadedPath))
        {
            await DesktopDialogs.ShowMessageAsync(this, "FTPDX", T("msg.session_changed_abort"), _theme);
            return;
        }

        await RunTransferAsync(async ct =>
        {
            int configuredWorkers = (int)(_nudWorkers.Value ?? 5);
            var overwritePol = BuildUploadOverwritePolicy();
            var res = await _engine.UploadPathsAsync(
                targets,
                confirmedRemoteTarget,
                configuredWorkers,
                overwritePol,
                EnqueueLog,
                OnTransferProgress,
                ct,
                backupConfig: backupCfg,
                onBackupProgress: (checkedCount, savedCount, totalCount, cur) => UpdateProgressText(T("status.backing_up", checkedCount, totalCount, savedCount, cur)),
                onScanProgress: (found, cur) => UpdateProgressText(T("status.scanning", found, cur)),
                confirmUnknownTargetsAsync: ConfirmResolvedUnknownTargetsOnUiAsync,
                remoteArchiveConfig: archiveCfg,
                planGuard: planGuard,
                enableAutoTurbo: _chkAutoTurbo?.IsChecked == true);

            // v2.7.40 (P1-02 / P2-01 / P2-02): ホワイトリスト判定＋ジャーナル整合チェックを通過した一時障害のみ 1 回自動リトライ。
            // 待機中・再試行中のキャンセル／例外でも初回転送結果と未解決項目を確実に保持して GUI へ反映する。
            var (autoRetryable, preservedNonRetryable) = FtpTransferEngine.PartitionSafeOneTimeAutoRetryUploadFailures(res, _engine.ActiveResourceKey);
            if (autoRetryable.Count > 0 && !ct.IsCancellationRequested)
            {
                int retryWorkers = Math.Min(2, Math.Max(1, configuredWorkers));
                EnqueueLog(T("log.auto_retry_start", autoRetryable.Count, retryWorkers));
                try
                {
                    await Task.Delay(1500, ct);
                    // v2.7.40 (P1-01): 1.5秒待機完了直後・再実行直前に送信元同一性(サイズ/日時/SHA-256)とジャーナルを再検証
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
                            OnTransferProgress,
                            ct,
                            backupConfig: backupCfg,
                            onBackupProgress: (checkedCount, savedCount, totalCount, cur) => UpdateProgressText(T("status.backing_up", checkedCount, totalCount, savedCount, cur)),
                            onScanProgress: (found, cur) => UpdateProgressText(T("status.scanning", found, cur)),
                            localBaseRootDir: _currentLocalDir,
                            remoteBaseForManifest: confirmedRemoteTarget,
                            confirmUnknownTargetsAsync: ConfirmResolvedUnknownTargetsOnUiAsync,
                            remoteArchiveConfig: archiveCfg,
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
            ApplyTransferResult(res);
            await LoadRemoteDirectoryAsync(confirmedRemoteTarget);
        });
    }

    private async Task StartDownloadAsync()
    {
        if (!CanStartRemoteTransferOrMutation()) return;
        var targets = GetCheckedRemoteTargets();
        if (targets.Count == 0) return;

        string filterCsv = _chkFilter.IsChecked == true ? (_txtFilter.Text ?? "").Trim() : "";
        await RunTransferAsync(async ct =>
        {
            var res = await _engine.DownloadFilteredAsync(
                targets,
                filterCsv,
                _currentLocalDir,
                (int)(_nudWorkers.Value ?? 5),
                _chkSkipSame.IsChecked == true,
                EnqueueLog,
                (found, cur) => UpdateProgressText(T("status.scanning", found, cur)),
                OnTransferProgress,
                ct,
                enableAutoTurbo: _chkAutoTurbo?.IsChecked == true);
            ApplyTransferResult(res);
            LoadLocalDirectory(_currentLocalDir);
        });
    }

    private async Task StartPreviewAsync()
    {
        if (!CanStartRemoteTransferOrMutation()) return;
        var localTargets = GetCheckedLocalTargets();
        var remoteTargets = GetCheckedRemoteTargets();
        if (localTargets.Count == 0 && remoteTargets.Count == 0) return;

        bool isUpload = localTargets.Count > 0 && remoteTargets.Count == 0;
        string previewSessionId = _engine.ActiveSessionId;
        string previewRemoteTarget = _remoteLoadedPath;

        _isTransferring = true;
        _transferCts = new CancellationTokenSource();
        UpdateActionButtons();
        TransferPreviewResult? preview = null;
        try
        {
            if (isUpload)
            {
                preview = await FtpTransferEngine.BuildUploadPreviewAsync(
                    localTargets,
                    previewRemoteTarget,
                    (found, cur) => UpdateProgressText(T("status.preview_scanning", found, cur)),
                    _transferCts.Token,
                    _engine.ActiveConnectionInfo,
                    previewSessionId);
            }
            else
            {
                string filterCsv = _chkFilter.IsChecked == true ? (_txtFilter.Text ?? "").Trim() : "";
                preview = await _engine.BuildDownloadPreviewAsync(
                    remoteTargets,
                    filterCsv,
                    _currentLocalDir,
                    _chkSkipSame.IsChecked == true,
                    EnqueueLog,
                    (found, cur) => UpdateProgressText(T("status.preview_scanning", found, cur)),
                    _transferCts.Token);
            }
        }
        catch (Exception ex)
        {
            EnqueueLog(T("preview.err", ex.Message));
            await DesktopDialogs.ShowMessageAsync(this, T("action.preview"), T("preview.err", ex.Message), _theme, isError: true);
        }
        finally
        {
            _isTransferring = false;
            _transferCts?.Dispose();
            _transferCts = null;
            UpdateActionButtons();
        }

        if (preview == null || preview.WasCanceled) return;

        bool runNow = await DesktopDialogs.ShowTransferPreviewDialogAsync(
            this,
            preview,
            _chkSkipSame.IsChecked == true,
            _engine.ActiveConnectionInfo,
            _theme,
            _engine.ActiveServerContext);
        if (!runNow) return;

        // P1-01 (v1.1.2): プレビュー作成時と実行時で接続セッション・フォルダが一致することを厳密検証
        if (!TransferSessionGuard.CanProceedWithConfirmedTarget(
                IsRemoteViewBoundToActiveSession(),
                previewSessionId,
                _engine.ActiveSessionId,
                previewRemoteTarget,
                _remoteLoadedPath))
        {
            await DesktopDialogs.ShowMessageAsync(this, "FTPDX", T("msg.session_changed_abort"), _theme);
            return;
        }

        UploadBackupConfig? backupCfg = null;
        RemoteOldFileArchiveConfig? archiveCfg = null;
        UploadTransferPlanGuard? previewPlanGuard = null;
        if (preview.IsUpload)
        {
            var (guardOk, validatedBackup, builtGuard) = await ValidateReadOnlyAndBackupAndWorkspaceForUploadAsync(
                preview.Jobs.Select(j => j.LocalPath), preview.DestinationRoot);
            if (!guardOk) return;
            backupCfg = validatedBackup;
            previewPlanGuard = builtGuard;
            if (_engine.ActiveServerContext?.ProtectionLevel == ServerProtectionLevel.StrictConfirm)
            {
                var previewTopTargets = preview.TopEntries.Select(e => new LocalSelectionTarget(e.SourcePath, e.IsDirectory)).ToList();
                if (!await ConfirmUploadWithProtectionAsync(previewTopTargets, preview.DestinationRoot, backupCfg, previewJobCount: preview.TotalFiles, previewTotalBytes: preview.TotalBytes))
                    return;
            }

            archiveCfg = BuildRemoteArchiveConfig();
            if (archiveCfg != null && !await EnsureRemoteArchiveSecurityAcknowledgedAsync(archiveCfg.Mode, archiveCfg.TrashDirectory))
            {
                return;
            }

            if (!TransferSessionGuard.CanProceedWithConfirmedTarget(
                    IsRemoteViewBoundToActiveSession(),
                    previewSessionId,
                    _engine.ActiveSessionId,
                    previewRemoteTarget,
                    _remoteLoadedPath))
            {
                await DesktopDialogs.ShowMessageAsync(this, "FTPDX", T("msg.session_changed_abort"), _theme);
                return;
            }
        }

        await RunTransferAsync(async ct =>
        {
            var res = await _engine.ExecutePreparedJobsAsync(
                preview.Jobs,
                (int)(_nudWorkers.Value ?? 5),
                _chkSkipSame.IsChecked == true,
                preview.IsUpload ? BuildUploadOverwritePolicy() : null,
                EnqueueLog,
                OnTransferProgress,
                ct,
                backupConfig: backupCfg,
                onBackupProgress: (checkedCount, savedCount, totalCount, cur) => UpdateProgressText(T("status.backing_up", checkedCount, totalCount, savedCount, cur)),
                localBaseRootDir: _currentLocalDir,
                remoteBaseForManifest: preview.DestinationRoot,
                priorScanErrors: preview.ScanErrors,
                remoteArchiveConfig: archiveCfg,
                planGuard: previewPlanGuard,
                enableAutoTurbo: _chkAutoTurbo?.IsChecked == true);
            ApplyTransferResult(res);
            if (preview.IsUpload) await LoadRemoteDirectoryAsync(previewRemoteTarget);
            else LoadLocalDirectory(_currentLocalDir);
        });
    }

    private async Task RetryFailedAsync()
    {
        if (!CanStartRemoteTransferOrMutation()) return;
        var preservedNonRetryable = _failedItems.Where(f => f.Job.Kind is TransferJobKind.UnsupportedRemoteEntry or TransferJobKind.UploadConflict).ToList();
        var retryable = _failedItems.Where(f => f.Job.Kind is not (TransferJobKind.UnsupportedRemoteEntry or TransferJobKind.UploadConflict)).ToList();
        if (retryable.Count == 0) return;

        bool hasUploads = retryable.Any(f => f.Job.IsUpload);
        string retrySessionId = _engine.ActiveSessionId;
        string retryRemoteBase = _remoteLoadedPath;

        UploadBackupConfig? backupCfg = null;
        RemoteOldFileArchiveConfig? archiveCfg = null;
        UploadTransferPlanGuard? retryPlanGuard = null;
        if (hasUploads)
        {
            // v2.7.40 (P2-01): 自動リトライで送信元変更により停止した項目等を手動再試行する場合、
            // 古い ExpectedSourceIdentity を自動解除せず、利用者の明示確認・承認後にのみ最新内容へ更新する。
            var changedSourceNotices = FtpTransferEngine.DetectChangedUploadSourcesForManualRetry(retryable);
            if (changedSourceNotices.Count > 0)
            {
                string detailLines = string.Join(
                    "\n",
                    changedSourceNotices.Take(8).Select(n => $"  - {Path.GetFileName(n.Item.Job.LocalPath)} ({n.Reason})"));
                if (changedSourceNotices.Count > 8)
                {
                    detailLines += "\n" + T("msg.upload_confirm_more", changedSourceNotices.Count - 8);
                }
                bool approveChanged = await DesktopDialogs.ShowConfirmAsync(
                    this,
                    T("msg.manual_retry_source_changed_title"),
                    T("msg.manual_retry_source_changed_body", changedSourceNotices.Count, detailLines),
                    _theme,
                    dangerAccent: true);
                if (!approveChanged) return;
                var approvalRes = FtpTransferEngine.ApproveChangedSourcesForManualRetryDetailed(retryable, changedSourceNotices);
                retryable = approvalRes.ApprovedItems;
                if (approvalRes.HeldItems.Count > 0)
                {
                    preservedNonRetryable.AddRange(approvalRes.HeldItems);
                    EnqueueLog($"[手動再試行・再確認保留] 承認時の読取失敗または確認中の再変更を検知した {approvalRes.HeldItems.Count:N0} 件を保護保留しました。");
                    if (retryable.Count == 0)
                    {
                        _failedItems = new List<FailedTransferItem>(preservedNonRetryable);
                        _failedViewItems.Clear();
                        foreach (var f in _failedItems) _failedViewItems.Add(new FailedPaneItem(f));
                        _tabFailed.Header = T("tab.failed", _failedItems.Count);
                        UpdateFailedAlertBadgeUi();
                        return;
                    }
                }
            }

            var retryUploadJobs = retryable.Where(f => f.Job.IsUpload).Select(f => f.Job).ToList();
            var actualRetryRemoteDirs = ServerProtectionHelper.ExtractDistinctRemoteDestinationDirectories(retryUploadJobs);
            var (guardOk, validatedBackup, builtGuard) = await ValidateReadOnlyAndBackupAndWorkspaceForUploadMultiRemoteAsync(
                retryUploadJobs.Select(j => j.LocalPath), actualRetryRemoteDirs);
            if (!guardOk) return;
            backupCfg = validatedBackup;
            retryPlanGuard = builtGuard;
            if (_engine.ActiveServerContext?.ProtectionLevel == ServerProtectionLevel.StrictConfirm)
            {
                var retryUpTargets = retryUploadJobs.Select(j => j.LocalPath)
                    .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                    .Select(p => new LocalSelectionTarget(p, Directory.Exists(p))).ToList();
                string actualDestSummary = ServerProtectionHelper.FormatRetryDestinationsSummary(actualRetryRemoteDirs);
                if (!await ConfirmUploadWithProtectionAsync(retryUpTargets, actualDestSummary, backupCfg, previewJobCount: retryUploadJobs.Count, previewTotalBytes: null))
                    return;
            }

            // P2-04 (v1.1.2): 再試行でもサーバー側旧ファイル退避のセキュリティ確認を必ず通す
            archiveCfg = BuildRemoteArchiveConfig();
            if (archiveCfg != null && !await EnsureRemoteArchiveSecurityAcknowledgedAsync(archiveCfg.Mode, archiveCfg.TrashDirectory))
            {
                return;
            }

            if (!TransferSessionGuard.CanProceedWithConfirmedTarget(
                    IsRemoteViewBoundToActiveSession(),
                    retrySessionId,
                    _engine.ActiveSessionId,
                    retryRemoteBase,
                    _remoteLoadedPath))
            {
                await DesktopDialogs.ShowMessageAsync(this, "FTPDX", T("msg.session_changed_abort"), _theme);
                return;
            }
        }

        await RunTransferAsync(async ct =>
        {
            var res = await _engine.RetryFailedItemsAsync(
                retryable,
                (int)(_nudWorkers.Value ?? 5),
                _chkSkipSame.IsChecked == true,
                BuildUploadOverwritePolicy(),
                EnqueueLog,
                OnTransferProgress,
                ct,
                backupConfig: backupCfg,
                onBackupProgress: (checkedCount, savedCount, totalCount, cur) => UpdateProgressText(T("status.backing_up", checkedCount, totalCount, savedCount, cur)),
                localBaseRootDir: _currentLocalDir,
                remoteBaseForManifest: retryRemoteBase,
                confirmUnknownTargetsAsync: ConfirmResolvedUnknownTargetsOnUiAsync,
                remoteArchiveConfig: archiveCfg,
                planGuard: retryPlanGuard,
                enableAutoTurbo: _chkAutoTurbo?.IsChecked == true,
                retryOrigin: TransferRetryOrigin.ManualUserRetry);
            if (preservedNonRetryable.Count > 0)
            {
                var mergedFailures = FtpTransferEngine.MergePreservedNonRetryableAfterRetry(preservedNonRetryable, res.Failures);
                res = res with { Failures = mergedFailures };
            }
            ApplyTransferResult(res);
            await RefreshAllAsync();
        });
    }

    private async Task RunTransferAsync(Func<CancellationToken, Task> work)
    {
        _isTransferring = true;
        _transferStartedUtc = DateTime.UtcNow;
        _progressBar.Value = 0;
        _transferCts = new CancellationTokenSource();
        UpdateActionButtons();

        try
        {
            await work(_transferCts.Token);
        }
        catch (OperationCanceledException)
        {
            EnqueueLog("[Canceled] Transfer canceled by user.");
        }
        catch (Exception ex)
        {
            EnqueueLog($"[Transfer Error] {ex.Message}");
            await DesktopDialogs.ShowMessageAsync(this, T("app.err_title"), ex.Message, _theme, isError: true);
        }
        finally
        {
            _isTransferring = false;
            _transferCts?.Dispose();
            _transferCts = null;
            UpdateActionButtons();
        }
    }

    private void CancelTransfer()
    {
        if (!_isTransferring && _remoteMutationCts == null) return;
        UpdateProgressText(T("status.canceling"));
        try { _transferCts?.Cancel(); } catch { }
        try { _remoteMutationCts?.Cancel(); } catch { }
    }

    private void OnTransferProgress(int completed, int skipped, int failed, int total, long bytes)
    {
        Dispatcher.UIThread.Post(() =>
        {
            // P2-05 (v1.2.6): Core の通知順 (completed, skipped, failed, total, bytes) と厳密一致させる
            double secs = Math.Max(0.2, (DateTime.UtcNow - _transferStartedUtc).TotalSeconds);
            string speed = T("status.speed", ThemePalette.FormatBytes((long)(bytes / secs)));
            string progTag = ServerProtectionHelper.FormatCompactSessionTag(_engine.ActiveServerContext, T);
            string progPrefix = string.IsNullOrEmpty(progTag) ? "" : progTag + " ";
            if (total <= 0 && (completed > 0 || skipped > 0 || failed > 0 || bytes > 0))
            {
                _progressBar.IsIndeterminate = true;
                _lblProgress.Text = progPrefix + T("status.pipeline_discovering_progress", completed, skipped, failed, ThemePalette.FormatBytes(bytes), speed);
                return;
            }
            _progressBar.IsIndeterminate = false;
            var (done, pct, succeeded, safeSkipped, safeFailed, safeTotal) =
                FtpTransferEngine.ComputeTransferProgressMetrics(completed, skipped, failed, total);
            _progressBar.Value = pct;
            _lblProgress.Text = progPrefix + T("status.progress", done, safeTotal, succeeded, safeSkipped, safeFailed, ThemePalette.FormatBytes(bytes), speed);
        });
    }

    private void UpdateProgressText(string text)
        => Dispatcher.UIThread.Post(() => _lblProgress.Text = text);

    private void ApplyTransferResult(TransferResult res)
    {
        _failedItems = FtpTransferEngine.CombineUnresolvedItemsUnique(res.Failures, res.CanceledItems);
        _failedViewItems.Clear();
        foreach (var f in _failedItems) _failedViewItems.Add(new FailedPaneItem(f));
        _tabFailed.Header = T("tab.failed", _failedItems.Count);
        UpdateFailedAlertBadgeUi();
        _progressBar.IsIndeterminate = false;
        string doneTag = ServerProtectionHelper.FormatCompactSessionTag(_engine.ActiveServerContext, T);
        string donePrefix = string.IsNullOrEmpty(doneTag) ? "" : doneTag + " ";

        if (res.BlockedByJournal)
        {
            int unsentHeld = res.HeldCount;
            int uncertainTotal = res.PublishedPendingVerifyCount + res.PostTransmissionUncertainCount;
            int totalWithHeld = Math.Max(1, res.Completed + res.Skipped + res.Failed + unsentHeld + uncertainTotal);
            _progressBar.Value = Math.Clamp((res.Completed + res.Skipped) * 100.0 / totalWithHeld, 0, 99);
            string reasonSafe = LogSanitizer.Sanitize(!string.IsNullOrWhiteSpace(res.FatalAbortReason)
                ? res.FatalAbortReason
                : res.JournalFailureKind.ToString());
            string heldLine = donePrefix + T("msg.transfer_journal_held", "Transfer", unsentHeld, res.Completed, res.Failed, "-", reasonSafe);
            if (uncertainTotal > 0)
            {
                heldLine += T("msg.transfer_journal_uncertain_suffix", res.PublishedPendingVerifyCount, res.PostTransmissionUncertainCount);
            }
            _lblProgress.Text = heldLine;
            if (_lblStatusHint != null) _lblStatusHint.Text = T("status.hint");
            EnqueueLog($"=== {heldLine} ===");
            if (_engine.IsConfigured) _ = RefreshPendingRecoveryBadgeAsync();
            UpdateActionButtons();
            return;
        }

        if (res.DownloadOwnershipStartFailed)
        {
            int notStartedDl = Math.Max(0, res.Failed + res.CanceledCount);
            _progressBar.Value = 0;
            string dlErrSafe = LogSanitizer.Sanitize(res.DownloadOwnershipFinalizationError ?? res.FatalAbortReason ?? "Unknown error");
            string dlStartLine = donePrefix + T("msg.transfer_download_ownership_start_blocked", "Download", notStartedDl, "-", dlErrSafe);
            _lblProgress.Text = dlStartLine;
            if (_lblStatusHint != null) _lblStatusHint.Text = T("status.hint");
            EnqueueLog($"=== {dlStartLine} ===");
            if (_engine.IsConfigured) _ = RefreshPendingRecoveryBadgeAsync();
            UpdateActionButtons();
            return;
        }

        if (res.DownloadOwnershipFinalizationFailed)
        {
            _progressBar.Value = res.Completed > 0 ? 99 : 0;
            string dlErrSafe = LogSanitizer.Sanitize(res.DownloadOwnershipFinalizationError ?? res.FatalAbortReason ?? "Unknown error");
            string dlWarnLine = donePrefix + T("msg.transfer_download_ownership_warning", "Download", res.Completed, res.Failed, "-", dlErrSafe);
            _lblProgress.Text = dlWarnLine;
            if (_lblStatusHint != null) _lblStatusHint.Text = T("status.hint");
            EnqueueLog($"=== {dlWarnLine} ===");
            if (_engine.IsConfigured) _ = RefreshPendingRecoveryBadgeAsync();
            UpdateActionButtons();
            return;
        }

        _progressBar.Value = res.WasCanceled ? _progressBar.Value : 100;

        // P2-03 (v1.6.0): Windows 版と同様に、事前バックアップ安全中断の理由を明示表示する
        if (res.BackupSummary is { AbortedUpload: true, WasCanceled: false } abortedBackup)
        {
            _progressBar.Value = 0;
            string reasonSafe = LogSanitizer.Sanitize(abortedBackup.AbortReason ?? res.FatalAbortReason ?? "Unknown error");
            string abortLine = $"{donePrefix}{T("backup.aborted_status")} ({reasonSafe})";
            _lblProgress.Text = abortLine;
            if (_lblStatusHint != null) _lblStatusHint.Text = T("status.hint");
            EnqueueLog($"=== {abortLine} ===");
            _ = ShowBackupAbortedAlertSafeAsync(reasonSafe);
            if (_engine.IsConfigured) _ = RefreshPendingRecoveryBadgeAsync();
            UpdateActionButtons();
            return;
        }

        string bkStatusSuffix = ServerProtectionHelper.FormatBackupFinalStatusSuffix(res.BackupSummary, T);
        string abortSuffix = "";
        if (res.SecurityRejected)
        {
            abortSuffix = " | " + T("msg.transfer_security_stopped", "Transfer", res.Failed, LogSanitizer.Sanitize(res.FatalAbortReason ?? ""));
        }
        else if (res.UnexpectedWorkerExceptionCount > 0 || !string.IsNullOrWhiteSpace(res.FatalAbortReason))
        {
            abortSuffix = T("msg.transfer_worker_abort_suffix", LogSanitizer.Sanitize(res.FatalAbortReason ?? $"{res.UnexpectedWorkerExceptionCount} worker error(s)"));
        }
        string unverifiedDirectSuffix = res.DirectOverwriteUnverifiedSizeCount > 0
            ? T("msg.direct_overwrite_unverified_suffix", res.DirectOverwriteUnverifiedSizeCount)
            : "";
        string finishSummary = $"{donePrefix}Transfer finished: Completed={res.Completed}, Skipped={res.Skipped}, Failed={res.Failed}, Canceled={res.CanceledCount}{bkStatusSuffix}{unverifiedDirectSuffix}{abortSuffix}";
        _lblProgress.Text = finishSummary;
        if (_lblStatusHint != null) _lblStatusHint.Text = T("status.hint");
        EnqueueLog(finishSummary);
        if (_engine.IsConfigured) _ = RefreshPendingRecoveryBadgeAsync();
        UpdateActionButtons();
    }

    private async Task ShowBackupAbortedAlertSafeAsync(string reason)
    {
        try
        {
            await DesktopDialogs.ShowMessageAsync(this, T("backup.aborted_title"), T("backup.aborted_body", reason), _theme, isError: true);
        }
        catch { }
    }

    private async Task ExportLastPerformanceReportAsync()
    {
        var report = _engine.LastTransferPerformanceReport;
        if (report == null)
        {
            await DesktopDialogs.ShowMessageAsync(this, "FTPDX", T("perf.export_none"), _theme);
            return;
        }
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider == null) return;
            var savedFile = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = CleanMnemonic(T("menu.cmd.export_perf_report")),
                SuggestedFileName = $"ftpdx_perf_{DateTime.Now:yyyyMMdd_HHmmss}.json",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("JSON") { Patterns = new[] { "*.json" } },
                    new FilePickerFileType("CSV") { Patterns = new[] { "*.csv" } }
                }
            });
            string? path = savedFile?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;
            bool isCsv = path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase);
            File.WriteAllText(path, isCsv ? report.ToCsv() : report.ToJson(), new UTF8Encoding(false));
            UpdateProgressText(T("perf.export_done", path));
            EnqueueLog($"[Performance Report Exported] {path}");
        }
        catch (Exception ex)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("app.err_title"), ex.Message, _theme, isError: true);
        }
    }

    private async Task OpenRemoteArchiveSettingsAsync()
    {
        var updated = await DesktopDialogs.ShowRemoteArchiveSettingsDialogAsync(
            this,
            _settings.RemoteOldFileArchiveMode,
            _settings.RemoteArchiveTrashDir,
            _theme);
        if (updated == null) return;
        if (!await EnsureRemoteArchiveSecurityAcknowledgedAsync(updated.Mode, updated.TrashDir))
        {
            return;
        }
        _settings.RemoteOldFileArchiveMode = updated.Mode;
        _settings.RemoteArchiveTrashDir = updated.TrashDir;
        AppSettingsManager.Save(_settings);
        _btnRemoteArchive.Content = T("action.remote_archive_label") + " " + FormatArchiveModeShort();
        UpdateTransferSettingsSummary();
    }

    private async Task RunOnDemandAutoRecoveryFromUiAsync()
    {
        if (!_engine.IsConnected || !_engine.IsConfigured)
        {
            EnqueueLog("[Auto-Recovery 2.0] サーバーに接続してから実行してください。");
            return;
        }
        // P2-08: 通常転送・接続中・リモート変更中・復旧実行中の二重起動を厳格防止
        if (IsAnyOperationBusy)
        {
            EnqueueLog("[Auto-Recovery 2.0] 他の転送または復旧処理が実行中のためスキップしました。");
            return;
        }

        string boundSessionId = _engine.ActiveSessionId;
        var cts = new CancellationTokenSource();
        _onDemandRecoveryCts = cts;
        _isRecoveryOperationRunning = true;
        UpdateActionButtons();
        try
        {
            // P2-07: Strict モード時はサーバー変更直前に追加承認ダイアログを表示
            Func<StrictRecoveryMutationRequest, CancellationToken, Task<bool>>? strictConfirm =
                _engine.AutoRecoveryMode == AutoRecoveryMode.Strict
                    ? async (req, tok) =>
                    {
                        if (tok.IsCancellationRequested || !string.Equals(_engine.ActiveSessionId, boundSessionId, StringComparison.Ordinal))
                            return false;
                        return await Dispatcher.UIThread.InvokeAsync(async () =>
                        {
                            if (tok.IsCancellationRequested || !string.Equals(_engine.ActiveSessionId, boundSessionId, StringComparison.Ordinal))
                                return false;
                            return await DesktopDialogs.ShowConfirmAsync(
                                this,
                                T("recovery.strict_confirm_title"),
                                T("recovery.strict_confirm_body", req.OperationKind, req.TargetPath, req.Summary),
                                _theme,
                                dangerAccent: true);
                        });
                    }
                    : null;

            var summary = await _engine.RunOnDemandAutoRecoveryAsync(
                reevaluateManualReview: _settings.EnableAutoReevaluateManualReview,
                log: EnqueueLog,
                ct: cts.Token,
                confirmStrictServerMutationAsync: strictConfirm);

            if (string.Equals(_engine.ActiveSessionId, boundSessionId, StringComparison.Ordinal))
            {
                UpdateProgressText(T("status.auto_recovery_done", summary.AutoResolvedCount, summary.StillPendingCount, summary.ManualReviewCount));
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
            UpdateActionButtons();
        }
    }

    private async Task OpenPendingRecoveryAsync()
    {
        if (!_engine.IsConfigured || IsAnyOperationBusy) return;
        _isRecoveryOperationRunning = true;
        UpdateActionButtons();
        try
        {
            await DesktopDialogs.ShowPendingRecoveryDialogAsync(this, _engine, EnqueueLog, _theme);
            if (_engine.IsConfigured)
            {
                await LoadRemoteDirectoryAsync(_currentRemotePath);
            }
        }
        finally
        {
            _isRecoveryOperationRunning = false;
            await RefreshPendingRecoveryBadgeAsync();
            UpdateActiveServerVisualIdentity();
            UpdateActionButtons();
        }
    }

    private async Task ImportIniWorkflowAsync()
    {
        if (_isTransferring)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("ini.dlg_import_title"), T("ini.busy"), _theme);
            return;
        }
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider == null) return;
        var picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = T("ini.open_title"),
            AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType("INI") { Patterns = new[] { "*.ini" } } }
        });
        string? filePath = picked.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(filePath)) return;

        IniPreviewSummary preview;
        try
        {
            preview = FfftpIniMigrator.InspectIniFile(filePath);
        }
        catch (Exception ex)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("ini.err_title"), T("ini.parse_failed", ex.Message), _theme, isError: true);
            return;
        }

        // P1-01 (v1.1.17): FFFTP の全設定暗号化 INI (EncryptedOptions / EncryptAll=1) は検出時点で確実に中止し、保存・全置換へ進ませない
        if (preview.IsEncryptedAllSettings)
        {
            EnqueueLog("INI import blocked: unsupported FFFTP EncryptedOptions / EncryptAll=1 INI detected.");
            await DesktopDialogs.ShowMessageAsync(this, T("ini.no_hosts_title"), T("ini.no_hosts_encrypted_all"), _theme);
            return;
        }

        if (preview.HostCount == 0)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("ini.no_hosts_title"), T("ini.no_hosts"), _theme);
            return;
        }

        var opt = await DesktopDialogs.ShowIniImportOptionsDialogAsync(this, Path.GetFileName(filePath), preview, _theme);
        if (opt == null) return;

        try
        {
            string? masterPass = string.IsNullOrEmpty(opt.MasterPassword) ? null : opt.MasterPassword;
            var res = FfftpIniMigrator.ImportFromIni(filePath, masterPass, opt.IncludeGroupPrefix);

            bool userCanceledPasswordPrompt = false;
            for (int retry = 0; retry < 3 && res.PasswordUndecryptedCount > 0; retry++)
            {
                string prompt = retry == 0
                    ? T("ini.master_prompt_first", res.PasswordUndecryptedCount)
                    : T("ini.master_prompt_retry", res.PasswordUndecryptedCount);
                string? entered = await DesktopDialogs.ShowInputAsync(this, T("ini.master_title"), prompt, "", _theme, isPassword: true);
                if (entered == null)
                {
                    userCanceledPasswordPrompt = true;
                    break;
                }
                res = FfftpIniMigrator.ImportFromIni(filePath, string.IsNullOrEmpty(entered) ? null : entered, opt.IncludeGroupPrefix);
            }

            // P2-04 (v1.1.16): 全設定暗号化 INI 等で 1 件も復号できなかった場合は既存ブックマークを保護して安全中止する
            if (res.Bookmarks.Count == 0 && res.PasswordUndecryptedCount > 0)
            {
                EnqueueLog("INI import aborted: 0 host entries could be decrypted from EncryptedOptions INI.");
                await DesktopDialogs.ShowMessageAsync(this, T("ini.dlg_import_title"), T("ini.encrypted_all_abort"), _theme);
                return;
            }

            // P2-04 (v1.1.16): キャンセル・再試行上限いずれの場合も未復号ホストが残っていれば保存前に一覧を示して確認する
            if (res.PasswordUndecryptedCount > 0)
            {
                var listSb = new StringBuilder();
                foreach (string h in res.UndecryptedHostNames.Take(5)) listSb.AppendLine($"  - {h}");
                if (res.UndecryptedHostNames.Count > 5)
                    listSb.AppendLine(T("ini.import_done_more", res.UndecryptedHostNames.Count - 5));

                bool proceedWithoutPasswords = await DesktopDialogs.ShowConfirmAsync(
                    this,
                    T("ini.dlg_import_title"),
                    T("ini.undecrypted_confirm_save", res.PasswordUndecryptedCount, listSb.ToString().TrimEnd()),
                    _theme,
                    dangerAccent: true);
                if (!proceedWithoutPasswords)
                {
                    EnqueueLog(userCanceledPasswordPrompt
                        ? "INI import aborted by user on master password cancel."
                        : "INI import aborted by user due to undecrypted passwords.");
                    return;
                }
            }

            var (saved, added, updated) = BookmarkManager.ImportAtomic(res.Bookmarks, opt.ReplaceAll, res.UndecryptedHostNames);
            _bookmarks = saved;
            ApplyBookmarkFilter();
            EnqueueLog($"INI import complete: added={added}, updated={updated}, decrypted={res.PasswordDecryptedCount}, undecrypted={res.PasswordUndecryptedCount}");
            var sb = new StringBuilder();
            sb.AppendLine(T("ini.import_done_header"));
            sb.AppendLine(opt.ReplaceAll ? T("ini.import_done_replace", added) : T("ini.import_done_merge", added, updated));
            sb.AppendLine(T("ini.import_done_decrypted", res.PasswordDecryptedCount));
            sb.AppendLine(T("ini.import_done_enc", res.DetectedEncodingName));
            if (res.PasswordUndecryptedCount > 0)
            {
                sb.AppendLine();
                sb.AppendLine(T("ini.import_done_undecrypted", res.PasswordUndecryptedCount));
                foreach (string h in res.UndecryptedHostNames.Take(5)) sb.AppendLine($"  - {h}");
            }
            await DesktopDialogs.ShowMessageAsync(this, T("ini.import_done_title"), sb.ToString().TrimEnd(), _theme);
        }
        catch (Exception ex)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("ini.err_title"), T("ini.import_failed", ex.Message), _theme, isError: true);
        }
    }

    private async Task ExportIniWorkflowAsync()
    {
        if (_bookmarks.Count == 0)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("ini.export_empty_title"), T("ini.export_empty"), _theme);
            return;
        }
        int ftpCount = _bookmarks.Count(b => b.Encryption.IsFtpFamily());
        int nonFtpCount = _bookmarks.Count - ftpCount;
        if (ftpCount == 0)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("ini.export_empty_title"), T("ini.export_no_ftp_only", nonFtpCount), _theme);
            return;
        }

        var opt = await DesktopDialogs.ShowIniExportOptionsDialogAsync(this, ftpCount, _theme);
        if (opt == null) return;

        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider == null) return;
        var savedFile = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = T("ini.save_title"),
            SuggestedFileName = "ffftp.ini",
            DefaultExtension = "ini"
        });
        string? destPath = savedFile?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(destPath)) return;

        try
        {
            var res = FfftpIniMigrator.ExportToIni(destPath, _bookmarks, opt.IncludePasswords, opt.MasterPassword, opt.AllowDefaultWeakKey);
            string body = T("ini.export_done_body", res.ExportedCount, destPath, opt.IncludePasswords ? T("ini.export_note_enc") : T("ini.export_note_no_pass"));
            if (res.SkippedNonFtpCount > 0)
            {
                string previewNames = string.Join(", ", res.SkippedBookmarkNames.Take(5));
                if (res.SkippedBookmarkNames.Count > 5) previewNames += $" (+{res.SkippedBookmarkNames.Count - 5})";
                body += "\n\n" + T("ini.export_skipped_non_ftp", res.SkippedNonFtpCount, previewNames);
            }
            await DesktopDialogs.ShowMessageAsync(this, T("ini.export_done_title"), body, _theme);
        }
        catch (Exception ex)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("ini.export_err_title"), T("ini.export_failed", ex.Message), _theme, isError: true);
        }
    }

    private async Task ImportLanguageWorkflowAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider == null) return;
        var picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = T("lang.add_title"),
            AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType("JSON") { Patterns = new[] { "*.json" } } }
        });
        string? src = picked.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(src)) return;

        try
        {
            var res = LocalizationManager.ImportLanguageFile(src);
            _settings.LanguageCode = res.Pack.Code;
            AppSettingsManager.Save(_settings);
            PopulateLanguages();
            ApplyLocalizedTexts();
            await DesktopDialogs.ShowMessageAsync(this, T("lang.added_title"),
                T("lang.added_body", res.Pack.DisplayName, res.Pack.Code, res.Pack.TranslatedKeyCount, res.TotalKeyCount, res.SavedPath), _theme);
        }
        catch (Exception ex)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("lang.add_failed_title"), T("lang.add_failed", ex.Message), _theme, isError: true);
        }
    }

    private async Task ExportLanguageTemplateWorkflowAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider == null) return;
        var saved = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = T("lang.export_title"),
            SuggestedFileName = "lang_template.json",
            DefaultExtension = "json"
        });
        string? dest = saved?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(dest)) return;

        try
        {
            LocalizationManager.ExportTemplate(dest, LocalizationManager.CurrentCode);
            await DesktopDialogs.ShowMessageAsync(this, T("lang.exported_title"), T("lang.exported_body", dest), _theme);
        }
        catch (Exception ex)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("app.err_title"), T("lang.export_failed", ex.Message), _theme, isError: true);
        }
    }

    private async Task ToggleStartupAsync()
    {
        try
        {
            bool next = !StartupManager.IsStartupEnabled();
            StartupManager.SetStartupEnabled(next);
            PopulateMenuItems(_menuBar);
            EnqueueLog($"Startup autostart {(next ? "enabled" : "disabled")}.");
            await DesktopDialogs.ShowMessageAsync(this, "FTPDX", $"Startup: {(next ? "ON" : "OFF")}", _theme);
        }
        catch (Exception ex)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("app.err_title"), ex.Message, _theme, isError: true);
        }
    }

    private async Task RefreshAllAsync()
    {
        LoadLocalDirectory(_currentLocalDir);
        if (_engine.IsConfigured && !IsConnectionTransitioning)
        {
            await LoadRemoteDirectoryAsync(_currentRemotePath);
        }
    }

    private void OnLocalPaneDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void OnLocalPaneDrop(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles();
        string? first = files?.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(first)) return;
        string dir = Directory.Exists(first) ? first : (Path.GetDirectoryName(first) ?? "");
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
        {
            LoadLocalDirectory(dir);
            EnqueueLog(T("status.local_dnd", dir));
        }
    }

    private void OnRemotePaneDragOver(object? sender, DragEventArgs e)
    {
        if (CanStartRemoteTransferOrMutation() && e.DataTransfer.Contains(DataFormat.File))
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
    }

    private async void OnRemotePaneDrop(object? sender, DragEventArgs e)
    {
        if (e.Handled || !CanStartRemoteTransferOrMutation()) return;
        if (_engine.IsReadOnlySession)
        {
            e.Handled = true;
            var roCtx = _engine.ActiveServerContext!;
            await DesktopDialogs.ShowMessageAsync(this, "FTPDX", T("protect.readonly_blocked", $"{roCtx.DisplayName} ({roCtx.Host})", T("action.upload")), _theme, isError: true);
            return;
        }
        var files = e.DataTransfer.TryGetFiles();
        if (files == null) return;
        var paths = files.Select(f => f.TryGetLocalPath()).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!).ToList();
        var droppedTargets = FtpTransferEngine.CaptureDroppedLocalPaths(paths);
        if (droppedTargets.Length == 0) return;
        e.Handled = true;
        try { Activate(); } catch { }
        await StartUploadAsync(droppedTargets);
    }

    private void OnGlobalKeyDown(object? sender, KeyEventArgs e)
    {
        var primaryMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key == Key.B && e.KeyModifiers.HasFlag(primaryMod))
        {
            _txtBookmarkSearch.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.F5)
        {
            _ = RefreshAllAsync();
            e.Handled = true;
        }
    }

    private string FormatArchiveModeShort() => _settings.RemoteOldFileArchiveMode switch
    {
        RemoteOldFileArchiveMode.RenameInPlace => T("remote_archive.mode_rename"),
        RemoteOldFileArchiveMode.MoveToTrashDir => T("remote_archive.mode_trash"),
        _ => T("remote_archive.mode_off")
    };

    private void UpdateLocalSummary()
    {
        int dirs = _localItems.Count(x => !x.IsParent && x.IsDirectory);
        int files = _localItems.Count(x => !x.IsParent && !x.IsDirectory);
        int visChk = _localItems.Count(x => x.IsChecked);
        int totalChk = _checkedLocalPaths.Count;
        int hiddenChk = Math.Max(0, totalChk - visChk);
        string text = totalChk > 0 ? T("summary.count_checked", dirs, files, totalChk) : T("summary.count", dirs, files);
        int visTotal = dirs + files;
        if (_cachedLocalItems.Count != visTotal) text += "  |  " + T("pane.filtered_count", visTotal, _cachedLocalItems.Count);
        if (hiddenChk > 0) text += T("pane.hidden_checked_warn", hiddenChk);
        _lblLocalSummary.Text = text;
    }

    private void UpdateRemoteSummary()
    {
        if (!_engine.IsConfigured || !_remoteListValid) { _lblRemoteSummary.Text = T("summary.not_connected"); return; }
        int dirs = _remoteItems.Count(x => !x.IsParent && x.IsDirectory);
        int files = _remoteItems.Count(x => !x.IsParent && !x.IsDirectory);
        int visChk = _remoteItems.Count(x => x.IsChecked);
        int totalChk = _checkedRemotePaths.Count;
        int hiddenChk = Math.Max(0, totalChk - visChk);
        int totalRemote = _cachedRemoteItems.Count(x => x.Name is not ("." or ".."));
        string text = totalChk > 0 ? T("summary.count_checked", dirs, files, totalChk) : T("summary.count", dirs, files);
        int visTotal = dirs + files;
        if (totalRemote != visTotal) text += "  |  " + T("pane.filtered_count", visTotal, totalRemote);
        if (hiddenChk > 0) text += T("pane.hidden_checked_warn", hiddenChk);
        if (_engine.LastListingHiddenFilesMayBeIncomplete) text += "  " + T("pane.hidden_remote_incomplete");
        _lblRemoteSummary.Text = text;
    }

    private void UpdateActionButtons()
    {
        bool connBusy = _isConnecting || _isDisconnecting;
        bool connected = _engine.IsConfigured && !connBusy;
        bool remoteBound = IsRemoteViewBoundToActiveSession() && !connBusy;
        bool busy = _isTransferring || _isRemoteMutationRunning || _isRecoveryOperationRunning;

        bool canConnect = !connBusy && !busy;
        bool canDisconnect = connected && !busy;
        _btnConnect.IsEnabled = canConnect;
        _btnDisconnect.IsEnabled = canDisconnect;
        if (_miConnect != null) _miConnect.IsEnabled = canConnect;
        if (_miDisconnect != null) _miDisconnect.IsEnabled = canDisconnect;
        if (_nativeConnect != null) _nativeConnect.IsEnabled = canConnect;
        if (_nativeDisconnect != null) _nativeDisconnect.IsEnabled = canDisconnect;
        bool readOnly = _engine.IsReadOnlySession;
        int localChecked = Math.Max(_localItems.Count(x => x.IsChecked), _checkedLocalPaths.Count);
        int remoteChecked = Math.Max(_remoteItems.Count(x => x.IsChecked), _checkedRemotePaths.Count);
        if (_btnLocalClearSel != null) _btnLocalClearSel.IsEnabled = localChecked > 0 || _lvLocal.SelectedItem != null;
        if (_btnRemoteClearSel != null) _btnRemoteClearSel.IsEnabled = remoteChecked > 0 || _lvRemote.SelectedItem != null;
        if (_btnSiteProtection != null) _btnSiteProtection.IsEnabled = !connected && !busy;
        if (_miBmManageDelete != null) _miBmManageDelete.IsEnabled = !connected && !busy && _cmbBookmarks.SelectedIndex >= 0;
        if (_miBmManageImport != null) _miBmManageImport.IsEnabled = !connected && !busy;
        if (_miBmManageExport != null) _miBmManageExport.IsEnabled = !busy;
        if (_btnSessionPendingRecovery != null) _btnSessionPendingRecovery.IsEnabled = connected && !busy;

        _btnUpload.IsEnabled = remoteBound && !busy && !readOnly && localChecked > 0 && remoteChecked == 0;
        _btnDownload.IsEnabled = remoteBound && !busy && remoteChecked > 0 && localChecked == 0;
        _btnPreview.IsEnabled = remoteBound && !busy && ((!readOnly && localChecked > 0 && remoteChecked == 0) || (remoteChecked > 0 && localChecked == 0));
        _btnCancel.IsEnabled = _isTransferring || _remoteMutationCts != null;
        _btnPendingRecovery.IsEnabled = connected && !busy;
        _btnOpenTrashDir.IsEnabled = remoteBound && !busy;
        _btnOpenBackupDir.IsEnabled = !string.IsNullOrWhiteSpace(_txtUploadBackupDir.Text) && Directory.Exists(_txtUploadBackupDir.Text.Trim());

        bool hasRetryable = remoteBound && !busy &&
            _failedItems.Any(f => f.Job.Kind is not (TransferJobKind.UnsupportedRemoteEntry or TransferJobKind.UploadConflict)) &&
            _failedItems.All(f => !string.IsNullOrEmpty(f.SiteKey) && string.Equals(f.SiteKey, _engine.ActiveSiteKey, StringComparison.Ordinal));
        _btnRetryFailed.IsEnabled = hasRetryable;

        if (_chkFilter.IsChecked == true && !string.IsNullOrWhiteSpace(_txtFilter.Text))
        {
            _btnDownload.Content = T("action.download_filtered", _txtFilter.Text.Trim());
        }
        else
        {
            _btnDownload.Content = T("action.download");
        }
        UpdateContextMenuStates();
    }

    private void UpdateContextMenuStates()
    {
        bool busy = IsAnyOperationBusy;
        bool remoteBound = IsRemoteViewBoundToActiveSession() && !IsConnectionTransitioning;
        bool readOnly = _engine.IsReadOnlySession;
        int localChecked = Math.Max(_localItems.Count(x => x.IsChecked), _checkedLocalPaths.Count);
        int remoteChecked = Math.Max(_remoteItems.Count(x => x.IsChecked), _checkedRemotePaths.Count);
        bool hasLocalSelectable = localChecked > 0 || (_lvLocal.SelectedItem is LocalPaneItem ls && !ls.IsParent);
        bool hasRemoteSel = _lvRemote.SelectedItem is RemotePaneItem rs && !rs.IsParent;

        if (_ctxLocalUpload != null) _ctxLocalUpload.IsEnabled = remoteBound && !busy && !readOnly && localChecked > 0 && remoteChecked == 0;
        if (_ctxLocalClearSel != null) _ctxLocalClearSel.IsEnabled = localChecked > 0 || _lvLocal.SelectedItem != null;
        if (_ctxLocalExtractZip != null) _ctxLocalExtractZip.IsEnabled = !busy && TryGetSingleSelectedLocalZipPath(out _);
        if (_ctxLocalDelete != null) _ctxLocalDelete.IsEnabled = !busy && hasLocalSelectable;
        if (_ctxRemoteDownload != null) _ctxRemoteDownload.IsEnabled = remoteBound && !busy && remoteChecked > 0 && localChecked == 0;
        if (_ctxRemoteClearSel != null) _ctxRemoteClearSel.IsEnabled = remoteChecked > 0 || _lvRemote.SelectedItem != null;
        if (_ctxRemoteRename != null) _ctxRemoteRename.IsEnabled = remoteBound && !busy && !readOnly && hasRemoteSel;
        if (_ctxRemoteChmod != null) _ctxRemoteChmod.IsEnabled = remoteBound && !busy && !readOnly && _engine.SupportsRemoteChmod && (remoteChecked > 0 || hasRemoteSel);
        if (_ctxRemoteDelete != null) _ctxRemoteDelete.IsEnabled = remoteBound && !busy && !readOnly && hasRemoteSel;
        if (_ctxRemoteCopyPath != null) _ctxRemoteCopyPath.IsEnabled = hasRemoteSel;
        if (_ctxRemoteMkdir != null) _ctxRemoteMkdir.IsEnabled = remoteBound && !busy && !readOnly;
    }

    private void EnqueueLog(string msg)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {LogSanitizer.Sanitize(msg)}";
        Dispatcher.UIThread.Post(() =>
        {
            if (_logBuffer.Length > 200_000)
            {
                _logBuffer.Remove(0, _logBuffer.Length / 2);
            }
            _logBuffer.AppendLine(line);
            _txtLog.Text = _logBuffer.ToString();
            _txtLog.CaretIndex = _txtLog.Text.Length;
        });
    }

    private void ClearLog()
    {
        _logBuffer.Clear();
        _txtLog.Text = "";
    }

    private Task<bool> ConfirmResolvedUnknownTargetsOnUiAsync(IReadOnlyList<ResolvedUnknownLocalTargetInfo> targets)
        => Dispatcher.UIThread.InvokeAsync(() => DesktopDialogs.ConfirmResolvedUnknownTargetsAsync(this, targets, _theme));

    private void TogglePasswordVisibility()
    {
        _passwordVisible = !_passwordVisible;
        _txtPass.PasswordChar = _passwordVisible ? '\0' : '●';
        _btnPassToggle.Content = _passwordVisible ? T("bar.pass_hide") : T("bar.pass_show");
    }

    private void ToggleConfirmOverwriteOnUpload()
    {
        _settings.AlwaysOverwriteOnUpload = !_settings.AlwaysOverwriteOnUpload;
        AppSettingsManager.Save(_settings);
        PopulateMenuItems(_menuBar);
        EnqueueLog($"Upload overwrite confirmation: {(!_settings.AlwaysOverwriteOnUpload ? "ON" : "OFF (Always Overwrite)")}");
    }

    private void UncheckAllLocalItemsSilently()
    {
        _checkedLocalPaths.Clear(); _autoCheckedLocalPaths.Clear();
        _suppressItemCheckEvents = true;
        try
        {
            foreach (var item in _localItems)
            {
                if (item.IsChecked) item.IsChecked = false;
            }
        }
        finally
        {
            _suppressItemCheckEvents = false;
        }
    }

    private void UncheckAllRemoteItemsSilently()
    {
        _checkedRemotePaths.Clear(); _autoCheckedRemotePaths.Clear();
        _suppressItemCheckEvents = true;
        try
        {
            foreach (var item in _remoteItems)
            {
                if (item.IsChecked) item.IsChecked = false;
            }
        }
        finally
        {
            _suppressItemCheckEvents = false;
        }
    }

    private void RecalculateLocalColumnWidths()
        => _localColWidths.Recalculate(
            T("col.type"),
            T("col.size"),
            T("col.modified"),
            _localItems.Select(x => (x.DisplayTypeLabel, x.SizeText, x.ModifiedText)));

    private void RecalculateRemoteColumnWidths()
        => _remoteColWidths.Recalculate(
            T("col.type"),
            T("col.size"),
            T("col.modified"),
            T("col.permissions"),
            _remoteItems.Select(x => (x.DisplayTypeLabel, x.SizeText, x.ModifiedText, x.PermissionsText)));

    private void ClearLocalSelection()
    {
        UncheckAllLocalItemsSilently();
        _lvLocal.SelectedItem = null;
        UpdateLocalSummary();
        UpdateActionButtons();
    }

    private void ClearRemoteSelection()
    {
        UncheckAllRemoteItemsSilently();
        _lvRemote.SelectedItem = null;
        UpdateRemoteSummary();
        UpdateActionButtons();
    }

    private async Task DeleteSelectedLocalItemsToRecycleBinAsync()
    {
        if (IsAnyOperationBusy) return;
        var targets = GetCheckedLocalTargets();
        if (targets.Count == 0 && _lvLocal.SelectedItem is LocalPaneItem sel && !sel.IsParent)
        {
            targets.Add(new LocalSelectionTarget(sel.FullPath, sel.IsDirectory));
        }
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
            if (targets.Count > 8) sb.AppendLine(T("msg.upload_confirm_more", targets.Count - 8));
            confirmText = T("msg.local_delete_confirm_multi", targets.Count, sb.ToString().TrimEnd());
        }

        if (!await DesktopDialogs.ShowConfirmAsync(this, T("msg.local_delete_title"), confirmText, _theme, dangerAccent: true))
        {
            return;
        }

        int moved = 0;
        var errors = new List<string>();
        foreach (var item in targets)
        {
            try
            {
                PlatformServices.RecycleBin.MoveToRecycleBin(item.LocalPath);
                moved++;
                EnqueueLog($"[Local Recycle Bin] Moved to Trash: {item.LocalPath}");
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(item.LocalPath)}: {ex.Message}");
                EnqueueLog($"[Local Recycle Bin Error] {item.LocalPath} - {ex.Message}");
            }
        }

        LoadLocalDirectory(_currentLocalDir);

        if (errors.Count > 0)
        {
            string errDetail = string.Join("\n", errors.Take(5));
            if (errors.Count > 5) errDetail += "\n" + T("msg.upload_confirm_more", errors.Count - 5);
            string errMsg = moved > 0
                ? T("msg.local_delete_partial", moved, errors.Count, errDetail)
                : T("msg.local_delete_failed", errDetail);
            await DesktopDialogs.ShowMessageAsync(this, T("msg.local_delete_title"), errMsg, _theme, isError: true);
        }
    }

    private void ToggleSelectAllLocal()
    {
        var selectable = _localItems.Where(x => x.CanCheck).ToList();
        if (selectable.Count == 0) return;
        bool targetState = selectable.Any(x => !x.IsChecked);
        _suppressItemCheckEvents = true;
        try
        {
            _autoCheckedLocalPaths.Clear();
            foreach (var item in selectable)
            {
                item.IsChecked = targetState;
                if (targetState) _checkedLocalPaths.Add(item.FullPath);
                else _checkedLocalPaths.Remove(item.FullPath);
            }
            if (targetState)
            {
                _checkedRemotePaths.Clear(); _autoCheckedRemotePaths.Clear();
                foreach (var r in _remoteItems) { if (r.IsChecked) r.IsChecked = false; }
            }
        }
        finally
        {
            _suppressItemCheckEvents = false;
        }
        UpdateLocalSummary();
        UpdateRemoteSummary();
        UpdateActionButtons();
    }

    private void ToggleSelectAllRemote()
    {
        var selectable = _remoteItems.Where(x => x.CanCheck).ToList();
        if (selectable.Count == 0) return;
        bool targetState = selectable.Any(x => !x.IsChecked);
        _suppressItemCheckEvents = true;
        try
        {
            _autoCheckedRemotePaths.Clear();
            foreach (var item in selectable)
            {
                item.IsChecked = targetState;
                if (targetState) _checkedRemotePaths.Add(item.FullName);
                else _checkedRemotePaths.Remove(item.FullName);
            }
            if (targetState)
            {
                _checkedLocalPaths.Clear(); _autoCheckedLocalPaths.Clear();
                foreach (var l in _localItems) { if (l.IsChecked) l.IsChecked = false; }
            }
        }
        finally
        {
            _suppressItemCheckEvents = false;
        }
        UpdateLocalSummary();
        UpdateRemoteSummary();
        UpdateActionButtons();
    }

    private void SortLocalBy(string col)
    {
        if (_localSortColumn == col) _localSortAsc = !_localSortAsc;
        else { _localSortColumn = col; _localSortAsc = true; }
        RenderLocalItems();
    }

    private void SortRemoteBy(string col)
    {
        if (_remoteSortColumn == col) _remoteSortAsc = !_remoteSortAsc;
        else { _remoteSortColumn = col; _remoteSortAsc = true; }
        RenderRemoteItems();
    }

    private void OpenUploadBackupFolder()
    {
        string dir = (_txtUploadBackupDir.Text ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
        {
            OpenInOsFileManager(dir);
        }
    }

    private async Task OpenRemoteArchiveTrashFolderAsync()
    {
        if (!CanStartRemoteTransferOrMutation()) return;
        string trashDir = string.IsNullOrWhiteSpace(_settings.RemoteArchiveTrashDir)
            ? FtpTransferEngine.DefaultRemoteArchiveTrashDir
            : _settings.RemoteArchiveTrashDir;
        try
        {
            string normTrash = FtpTransferEngine.ValidateAndNormalizeRemoteArchiveTrashDir(trashDir);
            if (!await _engine.RemoteDirectoryExistsAsync(normTrash, CancellationToken.None))
            {
                await DesktopDialogs.ShowMessageAsync(this, T("remote_archive.dlg_title"), T("remote_archive.trash_not_created_yet", normTrash), _theme);
                return;
            }
            await LoadRemoteDirectoryAsync(normTrash);
        }
        catch (Exception ex)
        {
            await DesktopDialogs.ShowMessageAsync(this, T("remote_archive.dlg_title"), T("remote_archive.trash_open_err", trashDir, ex.Message), _theme, isError: true);
        }
    }

    private static void OpenInOsFileManager(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                var psi = new ProcessStartInfo("open") { UseShellExecute = false };
                psi.ArgumentList.Add(path);
                Process.Start(psi);
            }
            else if (OperatingSystem.IsLinux())
            {
                var psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
                psi.ArgumentList.Add(path);
                Process.Start(psi);
            }
            else if (OperatingSystem.IsWindows())
            {
                var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                psi.ArgumentList.Add(path);
                Process.Start(psi);
            }
        }
        catch
        {
        }
    }

    private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        // P2-12 (v1.1.2): リモート削除・改名・作成や復旧操作の実行中は結果確定まで終了を保留する
        if (_isRemoteMutationRunning || _isRecoveryOperationRunning)
        {
            try { _onDemandRecoveryCts?.Cancel(); } catch { }
            e.Cancel = true;
            await DesktopDialogs.ShowMessageAsync(this, "FTPDX", T("recovery.busy_close_blocked"), _theme, isError: true);
            return;
        }
        if (_isTransferring && !_closingConfirmed)
        {
            e.Cancel = true;
            bool ok = await DesktopDialogs.ShowConfirmAsync(this, T("msg.close_confirm_title"), T("msg.close_confirm"), _theme, dangerAccent: true);
            if (!ok) return;
            _closingConfirmed = true;
            CancelTransfer();
            Close();
            return;
        }

        _settings.WindowWidth = (int)Math.Clamp(Width, 960, 3840);
        _settings.WindowHeight = (int)Math.Clamp(Height, 620, 2160);
        _settings.DefaultWorkers = TransferConcurrencyPolicy.ClampWorkersForProtocol((int)(_nudWorkers.Value ?? 5), GetSelectedProtocol());
        _settings.EnableAutoTurboConcurrency = _chkAutoTurbo?.IsChecked ?? _settings.EnableAutoTurboConcurrency;
        _settings.EnableAutoCompression = _chkAutoCompression?.IsChecked ?? _settings.EnableAutoCompression;
        _settings.EnableAutoPipeline = _chkAutoPipeline?.IsChecked ?? _settings.EnableAutoPipeline;
        _settings.EnableAutoCommand2 = _chkAutoCommand2?.IsChecked ?? _settings.EnableAutoCommand2;
        _settings.AutoRecoveryMode = _chkAutoRecoveryStrict?.IsChecked == true ? AutoRecoveryMode.Strict : AutoRecoveryMode.Standard;
        _settings.EnableFolderFilter = _chkFilter.IsChecked == true;
        _settings.LastFilterFolders = (_txtFilter.Text ?? "").Trim();
        _settings.SkipSameSize = _chkSkipSame.IsChecked == true;
        _settings.EnableUploadBackup = _chkUploadBackup.IsChecked == true;
        _settings.UploadBackupDir = (_txtUploadBackupDir.Text ?? "").Trim();
        _settings.ShowHiddenFiles = _chkShowHidden?.IsChecked ?? _settings.ShowHiddenFiles;
        _settings.EnableDiffHighlight = _chkDiffHighlight?.IsChecked ?? _settings.EnableDiffHighlight;
        _settings.ExpandTransferSettings = _transferSettingsBorder?.IsVisible ?? _settings.ExpandTransferSettings;
        _settings.CollapseBottomLogPanel = _isBottomLogCollapsed;
        if (!_isBottomLogCollapsed && _mainVerticalGrid != null && _mainVerticalGrid.RowDefinitions.Count >= 3 && _mainVerticalGrid.RowDefinitions[2].ActualHeight > 60)
        {
            _savedBottomPanelHeight = AppSettings.NormalizeBottomPanelHeight((int)Math.Round(_mainVerticalGrid.RowDefinitions[2].ActualHeight));
        }
        _settings.BottomPanelHeight = AppSettings.NormalizeBottomPanelHeight((int)Math.Round(_savedBottomPanelHeight));
        AppSettingsManager.Save(_settings);

        try { await _engine.DisposeAsync(); } catch { }
    }

    private void UpdateSiteProtectionButtonLabel()
    {
        if (_btnSiteProtection == null) return;
        string baseTxt = T("action.site_protection");
        _btnSiteProtection.Content = _hasUnsavedSiteProtectionChanges ? baseTxt + " *" : baseTxt;
        ToolTip.SetTip(_btnSiteProtection, _hasUnsavedSiteProtectionChanges ? T("ui.unsaved_protection_tip") : baseTxt);
    }

    private void UpdateConnectionSecurityFlagsUi()
    {
        if (_lblSecurityFlags == null) return;
        var resolved = BuildConnectionResolutionFromUi();
        var info = resolved.Info;
        var proto = info.Encryption;
        var flags = new List<string>();
        if (!string.IsNullOrWhiteSpace(resolved.ConflictMessage)) flags.Add(T("ui.security_flag_conn_conflict"));
        if (info.AllowInvalidCert) flags.Add(T("ui.security_flag_cert"));
        if (proto == EncryptionOption.WebDavHttp || (proto.IsS3() && info.S3UseHttp)) flags.Add(T("ui.security_flag_http"));
        if (proto.IsSftp() && !string.IsNullOrWhiteSpace(info.SftpPrivateKeyPath)) flags.Add(T("ui.security_flag_key"));
        _lblSecurityFlags.Text = string.Join("  ", flags);
        _lblSecurityFlags.IsVisible = flags.Count > 0;
        _lblSecurityFlags.Foreground = flags.Any(f => f.Contains("⚠")) ? _theme.AccentWarning : _theme.TextSecondary;
    }

    private void UpdateTransferSettingsSummary()
    {
        if (_lblTransferSummary == null) return;
        var (text, hasWarn) = ServerProtectionHelper.FormatTransferSettingsSummary(
            _chkUploadBackup?.IsChecked == true, (_txtUploadBackupDir?.Text ?? "").Trim(), (int)(_nudWorkers?.Value ?? 5),
            _chkSkipSame?.IsChecked == true, _chkFilter?.IsChecked == true, (_txtFilter?.Text ?? "").Trim(),
            _settings.RemoteOldFileArchiveMode, _engine.IsConfigured ? _engine.ActiveServerContext : null, T,
            autoTurboEnabled: _chkAutoTurbo?.IsChecked == true, selectedEncryption: GetSelectedProtocol());
        _lblTransferSummary.Text = text;
        _lblTransferSummary.Foreground = hasWarn ? _theme.AccentDanger : _theme.TextSecondary;
    }

    private void SetTransferSettingsExpanded(bool expanded, bool persist)
    {
        _settings.ExpandTransferSettings = expanded;
        if (_transferSettingsBorder != null) _transferSettingsBorder.IsVisible = expanded;
        if (_btnTransferSettingsToggle != null) _btnTransferSettingsToggle.Content = expanded ? T("ui.transfer_settings_hide") : T("ui.transfer_settings_show");
        if (persist) AppSettingsManager.Save(_settings);
    }

    private void SetDiffLegendDetailsExpanded(bool expanded, bool persist)
    {
        _settings.ExpandDiffLegendDetails = expanded;
        if (_diffLegendBorder != null) _diffLegendBorder.IsVisible = (_chkDiffHighlight?.IsChecked == true) && expanded;
        if (_btnDiffLegendToggle != null) _btnDiffLegendToggle.Content = expanded ? T("ui.legend_toggle_hide") : T("ui.legend_toggle_show");
        if (persist) AppSettingsManager.Save(_settings);
    }

    private void SetBottomLogCollapsed(bool collapsed, bool persist)
    {
        if (_mainVerticalGrid == null || _bottomTabs == null) return;
        if (collapsed && !_isBottomLogCollapsed && _mainVerticalGrid.RowDefinitions.Count >= 3 && _mainVerticalGrid.RowDefinitions[2].ActualHeight > 60)
            _savedBottomPanelHeight = AppSettings.NormalizeBottomPanelHeight((int)Math.Round(_mainVerticalGrid.RowDefinitions[2].ActualHeight));
        _isBottomLogCollapsed = collapsed;
        _settings.CollapseBottomLogPanel = collapsed;
        _bottomTabs.IsVisible = !collapsed;
        if (_bottomRowSplitter != null) _bottomRowSplitter.IsVisible = !collapsed;
        if (_btnToggleBottomLog != null) _btnToggleBottomLog.Content = collapsed ? T("ui.log_toggle_show") : T("ui.log_toggle_hide");
        _mainVerticalGrid.RowDefinitions = RowDefinitions.Parse(collapsed ? "*,0,Auto" : $"*,6,{(int)_savedBottomPanelHeight}");
        if (persist) { _settings.BottomPanelHeight = AppSettings.NormalizeBottomPanelHeight((int)Math.Round(_savedBottomPanelHeight)); AppSettingsManager.Save(_settings); }
    }

    private void UpdateFailedAlertBadgeUi()
    {
        if (_btnFailedAlertBadge == null) return;
        int cnt = _failedItems.Count;
        _btnFailedAlertBadge.IsVisible = cnt > 0;
        if (cnt > 0)
        {
            _btnFailedAlertBadge.Content = T("ui.failed_badge_alert", cnt);
            _theme.StyleButton(_btnFailedAlertBadge, _theme.AccentDanger);
        }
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

    private FtpBookmark BuildCurrentBookmarkDraftForContext(FtpConnectionInfo info)
    {
        string safeHost = (info.Host ?? "").Trim();
        var rawSel = _cmbBookmarks.SelectedIndex >= 0 && _cmbBookmarks.SelectedIndex < _filteredBookmarks.Count ? _filteredBookmarks[_cmbBookmarks.SelectedIndex] : null;
        var selBm = rawSel != null && string.Equals((rawSel.Host ?? "").Trim(), safeHost, StringComparison.OrdinalIgnoreCase) ? rawSel : null;
        return new FtpBookmark
        {
            Name = selBm != null && !string.IsNullOrWhiteSpace(selBm.Name) ? selBm.Name.Trim() : safeHost,
            Host = safeHost, Port = info.Port, User = info.User ?? "", Encryption = info.Encryption,
            LocalDir = selBm != null && !string.IsNullOrWhiteSpace(selBm.LocalDir) ? selBm.LocalDir : _currentLocalDir,
            InitialRemoteDir = selBm != null && !string.IsNullOrWhiteSpace(selBm.InitialRemoteDir) ? selBm.InitialRemoteDir : (string.IsNullOrWhiteSpace(_txtRemotePath.Text) ? "/" : _txtRemotePath.Text.Trim()),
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
        if (seq != Volatile.Read(ref _pendingRecoveryCheckSeq) || !string.Equals(expectedSession, _engine.ActiveSessionId, StringComparison.Ordinal))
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
            _btnSessionPendingRecovery.IsVisible = false;
            return;
        }
        var st = _cachedPendingRecoveryState;
        if (st.Status == PendingRecoveryCheckStatus.Failed)
        {
            _btnSessionPendingRecovery.IsVisible = true;
            _btnSessionPendingRecovery.Content = T("ui.session_pending_recovery_error");
            ToolTip.SetTip(_btnSessionPendingRecovery, st.ErrorMessage ?? T("ui.session_pending_recovery_error"));
            _theme.StyleButton(_btnSessionPendingRecovery, _theme.AccentDanger);
        }
        else if (st.Status == PendingRecoveryCheckStatus.Loaded && st.Count > 0)
        {
            _btnSessionPendingRecovery.IsVisible = true;
            _btnSessionPendingRecovery.Content = T("ui.session_pending_recovery", st.Count);
            ToolTip.SetTip(_btnSessionPendingRecovery, T("ui.session_pending_recovery", st.Count));
            _theme.StyleButton(_btnSessionPendingRecovery, _theme.AccentWarning);
        }
        else
        {
            _btnSessionPendingRecovery.IsVisible = false;
        }
    }

    private void UpdateActiveServerVisualIdentity()
    {
        var ctx = _engine.IsConfigured ? _engine.ActiveServerContext : null;
        if (ctx == null)
        {
            Title = $"FTPDX v{AppVersion}";
            if (_sessionStripBorder != null) _sessionStripBorder.IsVisible = false;
            _remoteBannerBorder.BorderThickness = new Thickness(0);
            _remoteBannerBorder.BorderBrush = _theme.BorderBrush;
            _lblRemoteBanner.Text = $"{T("pane.remote_title")} {T("pane.remote_sub")}";
            _lblRemoteBanner.Foreground = _theme.TextPrimary;
            RenderPendingRecoveryBadgeUi();
            UpdateTransferSettingsSummary();
            return;
        }
        string badge = ServerProtectionHelper.FormatSessionBadgeText(ctx, T);
        Title = $"FTPDX v{AppVersion} — {badge}";
        _lblRemoteBanner.Text = $"{T("pane.remote_title")}  {badge} [{_currentRemotePath}]";

        var stripParts = new List<string> { badge, $"[{ctx.Encryption}]", $"Path: {_currentRemotePath}" };
        if (ctx.RequireUploadBackupOnOverwrite) stripParts.Add($"🛡 {T("ui.session_backup_required")}");
        string fullStrip = string.Join("   |   ", stripParts);
        if (_lblSessionStripMain != null)
        {
            _lblSessionStripMain.Text = fullStrip;
            _lblSessionStripMain.Foreground = _theme.TextPrimary;
            ToolTip.SetTip(_lblSessionStripMain, fullStrip);
        }
        if (_sessionStripBorder != null) _sessionStripBorder.IsVisible = true;

        RenderPendingRecoveryBadgeUi();

        if (ServerProtectionHelper.IsValidHexColor(ctx.AccentColorHex))
        {
            var accent = new SolidColorBrush(Color.Parse(ctx.AccentColorHex));
            if (_sessionStripBorder != null) _sessionStripBorder.BorderBrush = accent;
            if (_sessionAccentDot != null) _sessionAccentDot.Background = accent;
            _remoteBannerBorder.BorderThickness = new Thickness(5, 0, 0, 0);
            _remoteBannerBorder.BorderBrush = accent;
            _lblConnBadge.Text = $"● {badge}";
            _lblConnBadge.Foreground = _theme.TextPrimary;
            _lblRemoteBanner.Foreground = _theme.TextPrimary;
        }
        else
        {
            if (_sessionStripBorder != null) _sessionStripBorder.BorderBrush = _theme.AccentSuccess;
            if (_sessionAccentDot != null) _sessionAccentDot.Background = _theme.AccentSuccess;
            _remoteBannerBorder.BorderThickness = new Thickness(0);
            _remoteBannerBorder.BorderBrush = _theme.BorderBrush;
            _lblConnBadge.Text = T("conn.connected") + $" ({ctx.DisplayName})";
            _lblConnBadge.Foreground = _theme.AccentSuccess;
            _lblRemoteBanner.Foreground = _theme.TextPrimary;
        }
        UpdateTransferSettingsSummary();
    }

    private void RefreshDiffLegendUi()
    {
        if (_lblDiffCompactSummary != null)
        {
            if (_chkDiffHighlight?.IsChecked != true) { _lblDiffCompactSummary.Text = ""; _lblDiffCompactSummary.IsVisible = false; }
            else if (!_engine.IsConfigured) { _lblDiffCompactSummary.Text = T("diff.not_connected"); _lblDiffCompactSummary.Foreground = _theme.TextSecondary; _lblDiffCompactSummary.IsVisible = true; }
            else if (_syncOutOfSync) { _lblDiffCompactSummary.Text = T("diff.paused_sync_mismatch"); _lblDiffCompactSummary.Foreground = _theme.AccentWarning; _lblDiffCompactSummary.IsVisible = true; }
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
                _lblDiffCompactSummary.Foreground = (caseRes.IsEstimated || s.IncomparableCount > 0) ? _theme.AccentWarning : _theme.TextSecondary;
                _lblDiffCompactSummary.IsVisible = true;
            }
        }

        if (_diffLegendPanel == null) return;
        if (_diffLegendBorder != null) _diffLegendBorder.IsVisible = (_chkDiffHighlight?.IsChecked == true) && _settings.ExpandDiffLegendDetails;
        _diffLegendPanel.Children.Clear();
        _diffLegendPanel.Children.Add(new TextBlock { Text = T("diff.legend_title"), FontSize = 11, Foreground = _theme.TextSecondary, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        if (!_engine.IsConfigured) { _diffLegendPanel.Children.Add(new TextBlock { Text = T("diff.not_connected"), FontSize = 11, Foreground = _theme.TextSecondary }); return; }
        if (_syncOutOfSync) { _diffLegendPanel.Children.Add(new TextBlock { Text = T("diff.paused_sync_mismatch"), FontSize = 11, Foreground = _theme.AccentWarning }); return; }
        FileDiffStatus[] statuses = { FileDiffStatus.LocalOnly, FileDiffStatus.RemoteOnly, FileDiffStatus.SizeDifferent, FileDiffStatus.ModifiedDifferent, FileDiffStatus.TypeMismatch, FileDiffStatus.SizeAndTimeMatch, FileDiffStatus.Incomparable };
        foreach (var st in statuses)
        {
            var style = DirectoryDiffEngine.GetVisualStyle(st, _theme.IsDark);
            var fg = !string.IsNullOrEmpty(style.ForegroundHex) ? new SolidColorBrush(Color.Parse(style.ForegroundHex)) : _theme.TextPrimary;
            var bg = !string.IsNullOrEmpty(style.BackgroundHex) ? new SolidColorBrush(Color.Parse(style.BackgroundHex)) : _theme.BgPanel;
            _diffLegendPanel.Children.Add(new Border { Background = bg, CornerRadius = new CornerRadius(3), Padding = new Thickness(5, 1), Margin = new Thickness(0, 0, 5, 0), Child = new TextBlock { Text = $"{style.BadgeText} {T(style.LabelKey)}", FontSize = 11, Foreground = fg } });
        }
        var caseRes2 = DirectoryDiffEngine.ResolveCaseSensitivityDetailed(
            _engine.ActiveServerContext?.FilenameCaseSensitivity ?? FilenameCaseSensitivityMode.Auto,
            _engine.ActiveConnectionInfo, _engine.ActiveServerSystemType);
        string caseBadge2 = T(caseRes2.CaseSensitive ? "diff.case_badge_sensitive" : "diff.case_badge_insensitive")
            + (caseRes2.IsEstimated ? T("diff.case_badge_estimated_suffix") : "");
        _diffLegendPanel.Children.Add(new TextBlock
        {
            Text = $"| {caseBadge2}", FontSize = 11,
            Foreground = caseRes2.IsEstimated ? _theme.AccentWarning : _theme.TextSecondary,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0)
        });
    }

    private async Task RefreshDiffComparisonAsync()
    {
        int seq = Interlocked.Increment(ref _diffSeq);
        if (_chkDiffHighlight?.IsChecked != true || !IsRemoteViewBoundToActiveSession() || _syncOutOfSync)
        {
            _currentDiffResult = DirectoryDiffResult.Empty;
            RefreshDiffLegendUi(); RenderLocalItems(); RenderRemoteItems(); return;
        }
        bool showHidden = _chkShowHidden?.IsChecked ?? _settings.ShowHiddenFiles;
        var localInputs = _cachedLocalItems.Where(x => showHidden || !x.IsHidden).Select(x => new DiffEntryInput(x.Name, x.FullPath, x.IsDirectory, false, x.Size, x.ModifiedUtc, x.ModifiedUtc > DateTime.MinValue, x.IsHidden)).ToList();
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
        if (seq != Volatile.Read(ref _diffSeq)) return;
        _currentDiffResult = result;
        RefreshDiffLegendUi(); RenderLocalItems(); RenderRemoteItems();
    }

    private void OnSyncBrowseToggled(bool enabled)
    {
        if (!enabled) { _syncOutOfSync = false; _ = RefreshDiffComparisonAsync(); return; }
        _syncLocalRoot = _currentLocalDir;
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
            _syncOutOfSync = true; string msg = T("sync.out_of_root", resolved.ErrorMessage ?? targetLocalDir);
            EnqueueLog(msg); UpdateProgressText(msg); await RefreshDiffComparisonAsync(); return;
        }
        try
        {
            if (!await _engine.RemoteDirectoryExistsAsync(resolved.TargetPath, CancellationToken.None))
            {
                _syncOutOfSync = true; string msg = T("sync.missing_remote", resolved.TargetPath);
                EnqueueLog(msg); UpdateProgressText(msg); await RefreshDiffComparisonAsync(); return;
            }
            _syncOutOfSync = false; _suppressSyncNavigation = true;
            try { await LoadRemoteDirectoryAsync(resolved.TargetPath, fromUserInput: false, allowDuringInitialConnect: false, triggerSync: false); }
            finally { _suppressSyncNavigation = false; }
            await RefreshDiffComparisonAsync();
        }
        catch (Exception ex) { _syncOutOfSync = true; EnqueueLog($"[Sync Browse Error] {ex.Message}"); await RefreshDiffComparisonAsync(); }
    }

    private void TrySyncLocalFromRemote(string targetRemoteDir)
    {
        var resolved = SynchronizedBrowsingHelper.TryResolveLocalFromRemote(_syncLocalRoot, _syncRemoteRoot, targetRemoteDir);
        if (resolved.Status != SyncBrowseResolveStatus.Resolved)
        {
            _syncOutOfSync = true; string msg = T("sync.out_of_root", resolved.ErrorMessage ?? targetRemoteDir);
            EnqueueLog(msg); UpdateProgressText(msg); return;
        }
        if (!Directory.Exists(resolved.TargetPath))
        {
            _syncOutOfSync = true; string msg = T("sync.missing_local", resolved.TargetPath);
            EnqueueLog(msg); UpdateProgressText(msg); return;
        }
        _syncOutOfSync = false; _suppressSyncNavigation = true;
        try { LoadLocalDirectory(resolved.TargetPath, triggerSync: false); }
        finally { _suppressSyncNavigation = false; }
    }

    private async Task<bool> EnsureRemoteWriteAllowedAndConfirmAsync(string operationLabel, string targetPath)
    {
        var ctx = _engine.ActiveServerContext;
        if (ctx == null) return true;
        if (ctx.ProtectionLevel == ServerProtectionLevel.ReadOnly)
        {
            await DesktopDialogs.ShowMessageAsync(this, "FTPDX", T("protect.readonly_blocked", $"{ctx.DisplayName} ({ctx.Host})", operationLabel), _theme, isError: true);
            return false;
        }
        if (ctx.ProtectionLevel == ServerProtectionLevel.StrictConfirm)
        {
            string envText = T(ServerProtectionHelper.GetEnvironmentLocalizationKey(ctx.Environment));
            return await DesktopDialogs.ShowConfirmAsync(this, T("protect.strict_confirm"), T("protect.strict_mutation_confirm", envText, ctx.DisplayName, ctx.Host, operationLabel, targetPath), _theme, dangerAccent: true);
        }
        return true;
    }

    private Task<(bool Allowed, UploadBackupConfig? BackupConfig, UploadTransferPlanGuard? PlanGuard)> ValidateReadOnlyAndBackupAndWorkspaceForUploadAsync(IEnumerable<string> localSources, string targetRemoteDir)
        => ValidateReadOnlyAndBackupAndWorkspaceForUploadMultiRemoteAsync(localSources, new[] { targetRemoteDir });

    private async Task<(bool Allowed, UploadBackupConfig? BackupConfig, UploadTransferPlanGuard? PlanGuard)> ValidateReadOnlyAndBackupAndWorkspaceForUploadMultiRemoteAsync(IEnumerable<string> localSources, IEnumerable<string> targetRemoteDirs)
    {
        var ctx = _engine.ActiveServerContext;
        if (ctx != null && ctx.ProtectionLevel == ServerProtectionLevel.ReadOnly)
        {
            await DesktopDialogs.ShowMessageAsync(this, "FTPDX", T("protect.readonly_blocked", $"{ctx.DisplayName} ({ctx.Host})", T("action.upload")), _theme, isError: true);
            return (false, null, null);
        }
        var (backupOk, backupCfg) = await TryPrepareUploadBackupConfigAsync();
        if (!backupOk) return (false, null, null);
        if (ctx != null && ctx.RequireUploadBackupOnOverwrite && (backupCfg == null || string.IsNullOrWhiteSpace(backupCfg.RootDirectory)))
        {
            await DesktopDialogs.ShowMessageAsync(this, "FTPDX", T("protect.backup_required_block", $"{ctx.DisplayName} ({ctx.Host})"), _theme, isError: true);
            return (false, null, null);
        }
        var sourceList = localSources.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        var remoteDirList = targetRemoteDirs.Where(p => !string.IsNullOrWhiteSpace(p)).Select(FtpTransferEngine.NormalizeRemotePath).Distinct(StringComparer.Ordinal).ToList();
        if (remoteDirList.Count == 0) remoteDirList.Add("/");
        if (ctx != null)
        {
            var wsRes = ServerProtectionHelper.ValidateWorkspacePaths(ctx, sourceList, remoteDirList);
            string sampleLines = string.Join("\n", wsRes.OutOfBoundsLocalPaths.Take(5).Select(p => $"  • {p}"));
            if (wsRes.RemoteOutOfBounds)
            {
                var badRemotes = wsRes.OutOfBoundsRemotePaths is { Count: > 0 } ? wsRes.OutOfBoundsRemotePaths : remoteDirList;
                string remSample = string.Join("\n", badRemotes.Take(5).Select(r => $"  • Remote: {r}"));
                sampleLines = (string.IsNullOrEmpty(sampleLines) ? "" : sampleLines + "\n") + remSample;
            }
            if (wsRes.IsBlocked)
            {
                await DesktopDialogs.ShowMessageAsync(this, T("protect.ws_blocked_title"), T("protect.ws_blocked_body", ctx.DisplayName, ctx.Host, wsRes.ReasonSummary, sampleLines), _theme, isError: true);
                return (false, null, null);
            }
            if (wsRes.RequiresWarning)
            {
                if (!await DesktopDialogs.ShowConfirmAsync(this, T("protect.ws_warn_title"), T("protect.ws_warn_body", ctx.DisplayName, ctx.Host, wsRes.ReasonSummary, sampleLines), _theme, dangerAccent: true))
                    return (false, null, null);
            }
        }
        var connInfo = _engine.ActiveConnectionInfo ?? BuildConnectionInfoFromUi();
        var planGuard = ServerProtectionHelper.BuildUploadTransferPlanGuard(_engine.ActiveSessionId, connInfo, ctx, remoteDirList, sourceList);
        return (true, backupCfg, planGuard);
    }

    private async Task<bool> ConfirmUploadWithProtectionAsync(IReadOnlyList<LocalSelectionTarget> targets, string targetRemoteDir, UploadBackupConfig? backupCfg, int? previewJobCount, long? previewTotalBytes)
    {
        var ctx = _engine.ActiveServerContext;
        if (ctx != null && ctx.ProtectionLevel == ServerProtectionLevel.StrictConfirm)
        {
            string envLabel = ctx.Environment == ServerEnvironmentKind.Unset ? T("protect.strict_confirm") : T(ServerProtectionHelper.GetEnvironmentLocalizationKey(ctx.Environment));
            string srcPreview = string.Join("\n", targets.Take(6).Select(t => $"  • {t.LocalPath}"));
            if (targets.Count > 6) srcPreview += "\n" + T("msg.upload_confirm_more", targets.Count - 6);
            string countNote = previewJobCount.HasValue && previewTotalBytes.HasValue ? T("protect.strict_count_previewed", previewJobCount.Value, ThemePalette.FormatBytes(previewTotalBytes.Value)) : T("protect.strict_count_unscanned");
            string backupState = backupCfg != null && !string.IsNullOrWhiteSpace(backupCfg.RootDirectory) ? T("msg.upload_confirm_backup_on", backupCfg.RootDirectory) : T("protect.backup_off_warn");
            string body = T("protect.strict_upload_body", envLabel, ctx.DisplayName, ctx.Host, ctx.Encryption.ToString(), ctx.Port, ctx.User, T(ServerProtectionHelper.GetProtectionLevelLocalizationKey(ctx.ProtectionLevel)), targets.Count, srcPreview, targetRemoteDir, countNote, backupState);
            return await DesktopDialogs.ShowStrictUploadConfirmDialogAsync(this, T("protect.strict_upload_title", envLabel), $"⚠ {T("protect.strict_upload_title", envLabel)} — {ctx.DisplayName} ({ctx.Host})", body, T("protect.strict_upload_btn", envLabel), ctx.AccentColorHex, _theme);
        }
        if (!_settings.ConfirmBeforeUpload)
        {
            return true;
        }
        var displayItems = FtpTransferEngine.FormatUploadConfirmDisplayItems(targets, T("msg.upload_type_unknown_tag"), out int sameDestConflicts, out string[] conflictDetails);
        string targetListPreview = string.Join("\n", displayItems.Take(8).Select(d => "  - " + d));
        if (displayItems.Length > 8) targetListPreview += $"\n  ... (+{displayItems.Length - 8})";
        if (sameDestConflicts > 0) targetListPreview += T("msg.upload_confirm_same_dest_warn", sameDestConflicts, string.Join("\n", conflictDetails));

        string bookmarkLabel = !string.IsNullOrWhiteSpace(ctx?.DisplayName)
            ? ctx!.DisplayName
            : (!string.IsNullOrWhiteSpace(_engine.ActiveConnectionInfo?.Host) ? _engine.ActiveConnectionInfo!.Host : _engine.ActiveConnectionDisplay);
        bool hasLikelyOverwrite = false;
        if (IsRemoteViewBoundToActiveSession() &&
            string.Equals(FtpTransferEngine.NormalizeRemotePath(targetRemoteDir), FtpTransferEngine.NormalizeRemotePath(_remoteLoadedPath), StringComparison.Ordinal))
        {
            var remoteNames = new HashSet<string>(
                _cachedRemoteItems.Where(x => x != null && !string.IsNullOrEmpty(x.Name) && x.Name is not ("." or "..")).Select(x => x.Name),
                StringComparer.OrdinalIgnoreCase);
            foreach (var t in targets)
            {
                string leaf = Path.GetFileName((t.LocalPath ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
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
        string envBanner = ctx != null ? $"[{ServerProtectionHelper.FormatSessionBadgeText(ctx, T)}]\n" : "";
        var confirmRes = await DesktopDialogs.ShowUploadConfirmWithSkipOptionAsync(
            this,
            T("msg.upload_confirm_title"),
            headline,
            $"{envBanner}{_engine.ActiveConnectionDisplay} {targetRemoteDir}\n\n{targetListPreview}",
            _theme,
            hasLikelyOverwrite);
        if (confirmRes.Confirmed && confirmRes.SkipFuture)
        {
            _settings.ConfirmBeforeUpload = false;
            if (_chkConfirmBeforeUpload != null) _chkConfirmBeforeUpload.IsChecked = false;
            AppSettingsManager.Save(_settings);
        }
        return confirmRes.Confirmed;
    }

    private bool TryGetSingleSelectedLocalZipPath(out string zipPath)
    {
        zipPath = "";
        var candidates = _checkedLocalPaths.Where(LocalZipExtractor.IsZipFilePath).ToList();
        if (candidates.Count == 0 && _lvLocal.SelectedItem is LocalPaneItem li && !li.IsParent && LocalZipExtractor.IsZipFilePath(li.FullPath))
        {
            candidates.Add(li.FullPath);
        }
        if (candidates.Count == 1)
        {
            zipPath = candidates[0];
            return true;
        }
        return false;
    }

    private async Task ExtractSelectedLocalZipAsync()
    {
        if (IsAnyOperationBusy) return;
        if (!TryGetSingleSelectedLocalZipPath(out string zipPath))
        {
            await DesktopDialogs.ShowMessageAsync(this, T("zip.dlg_title"), T("zip.err_select_one"), _theme);
            return;
        }
        string parentDir = Path.GetDirectoryName(zipPath) ?? _currentLocalDir;
        string defaultFolder = LocalZipExtractor.BuildDefaultFolderName(zipPath);
        var dlgRes = await DesktopDialogs.ShowExtractZipDialogAsync(this, zipPath, parentDir, defaultFolder, _theme);
        if (dlgRes == null) return;
        _isLocalZipExtracting = true;
        UpdateActionButtons();
        try
        {
            var (canceled, result, err) = await DesktopDialogs.RunExtractZipWithProgressDialogAsync(
                this, zipPath, dlgRes.DestinationFolderName, dlgRes.OverwriteExisting, _theme);
            if (canceled)
            {
                var zipCancelEx = err as LocalZipExtractCanceledException;
                string cancelMsg = zipCancelEx is { IsExistingDestination: true }
                    ? T("zip.canceled_partial_status", zipCancelEx.AppliedFileCount, zipCancelEx.RemainingFileCount)
                    : T("zip.canceled_status");
                EnqueueLog($"[ZIP] {cancelMsg}");
                if (_lblStatusHint != null) _lblStatusHint.Text = cancelMsg;
                if (zipCancelEx is { IsExistingDestination: true, AppliedFileCount: > 0 })
                {
                    await DesktopDialogs.ShowMessageAsync(this, T("zip.dlg_title"), cancelMsg, _theme);
                }
            }
            else if (err != null)
            {
                string errMsg = T("zip.err_failed", err.Message);
                EnqueueLog($"[ZIP Error] {errMsg}");
                await DesktopDialogs.ShowMessageAsync(this, T("zip.dlg_title"), errMsg, _theme, isError: true);
            }
            else if (result != null)
            {
                string doneMsg = T("zip.done_status", Path.GetFileName(result.DestinationDirectory), result.ExtractedFileCount, ThemePalette.FormatBytes(result.TotalExtractedBytes));
                EnqueueLog($"[ZIP] {doneMsg} -> {result.DestinationDirectory}");
                if (_lblStatusHint != null) _lblStatusHint.Text = doneMsg;
            }
            LoadLocalDirectory(_currentLocalDir, triggerSync: false);
        }
        finally
        {
            _isLocalZipExtracting = false;
            UpdateActionButtons();
        }
    }

    private async Task OpenSiteProtectionDialogAsync()
    {
        if (_engine.IsConfigured || IsAnyOperationBusy) return;
        string bmLabel = _cmbBookmarks.SelectedIndex >= 0 && _cmbBookmarks.SelectedIndex < _filteredBookmarks.Count
            ? _filteredBookmarks[_cmbBookmarks.SelectedIndex].Name : ((_txtHost.Text ?? "").Trim() is { Length: > 0 } h ? h : "(New Bookmark)");
        bool isS3 = GetSelectedProtocol().IsS3();
        var cur = new DesktopDialogs.SiteProtectionDialogResult(_editEnv, _editAccentColorHex, _editProtectionLevel, _editRequireBackupOnOverwrite, _editEnableSyncBrowsing, _editLocalWorkspaceMode, new List<string>(_editAllowedLocalWorkspaceDirs), _editRemoteWorkspaceMode, _editRemoteWorkspaceRoot, _editFilenameCaseSensitivity, SaveBookmarkImmediately: false, UploadTransferMode: _editUploadTransferMode);
        string curRem = string.IsNullOrWhiteSpace(_txtRemotePath.Text) ? "/" : _txtRemotePath.Text.Trim();
        var updated = await DesktopDialogs.ShowSiteProtectionDialogAsync(this, bmLabel, _currentLocalDir, curRem, cur, _theme, isAmazonS3: isS3);
        if (updated == null) return;
        _editEnv = updated.Environment; _editAccentColorHex = updated.AccentColorHex; _editProtectionLevel = updated.ProtectionLevel;
        _editRequireBackupOnOverwrite = updated.RequireUploadBackupOnOverwrite; _editUploadTransferMode = updated.UploadTransferMode; _editEnableSyncBrowsing = updated.EnableSyncBrowsing;
        _editLocalWorkspaceMode = updated.LocalWorkspaceMode; _editAllowedLocalWorkspaceDirs = new List<string>(updated.AllowedLocalWorkspaceDirs);
        _editRemoteWorkspaceMode = updated.RemoteWorkspaceMode;
        _editRemoteWorkspaceRoot = updated.RemoteWorkspaceRoot;
        _editFilenameCaseSensitivity = isS3 ? FilenameCaseSensitivityMode.CaseSensitive : updated.FilenameCaseSensitivity;
        _hasUnsavedSiteProtectionChanges = true;
        UpdateSiteProtectionButtonLabel();
        if (updated.SaveBookmarkImmediately) await SaveCurrentBookmarkAsync();
    }
}

