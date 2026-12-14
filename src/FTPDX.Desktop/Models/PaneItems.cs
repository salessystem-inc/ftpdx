using System;
using System.ComponentModel;
using FluentFTP;

namespace FTPDX.Desktop.Models;

public sealed class LocalPaneItem : INotifyPropertyChanged
{
    private bool _isChecked;

    public string Name { get; }
    public string FullPath { get; }
    public bool IsDirectory { get; }
    public bool IsParent { get; }
    public long Size { get; }
    public DateTime Modified { get; }
    public string TypeLabel { get; }
    public DateTime ModifiedUtc { get; }
    public bool IsHidden { get; }
    public string DiffBadge { get; set; } = "";
    public string DiffTooltip { get; set; } = "";
    public string DiffForegroundHex { get; set; } = "";
    public string DiffBackgroundHex { get; set; } = "";
    public string DisplayTypeLabel => string.IsNullOrEmpty(DiffBadge) ? TypeLabel : $"{DiffBadge} {TypeLabel}";
    public string EffectiveTooltip => string.IsNullOrEmpty(DiffTooltip) ? Name : DiffTooltip;
    public string SizeText => IsParent || IsDirectory ? "" : ThemePalette.FormatBytes(Size);
    public string ModifiedText => IsParent || Modified == DateTime.MinValue ? "" : Modified.ToString("yyyy-MM-dd HH:mm");
    public string IconGlyph => IsParent ? "↩" : (IsDirectory ? "📁" : "📄");
    public bool CanCheck => !IsParent;

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (IsParent) value = false;
            if (_isChecked == value) return;
            _isChecked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public LocalPaneItem(string name, string fullPath, bool isDirectory, bool isParent, long size, DateTime modified, string typeLabel, DateTime? modifiedUtc = null, bool isHidden = false)
    {
        Name = name;
        FullPath = fullPath;
        IsDirectory = isDirectory;
        IsParent = isParent;
        Size = size;
        Modified = modified;
        ModifiedUtc = modifiedUtc ?? (modified > DateTime.MinValue ? modified.ToUniversalTime() : DateTime.MinValue);
        IsHidden = isHidden;
        TypeLabel = typeLabel;
    }
}

public sealed class RemotePaneItem : INotifyPropertyChanged
{
    private bool _isChecked;

    public string Name { get; }
    public string FullName { get; }
    public FtpObjectType ObjectType { get; }
    public bool IsDirectory => ObjectType == FtpObjectType.Directory;
    public bool IsParent { get; }
    public long Size { get; }
    public DateTime Modified { get; }
    public string TypeLabel { get; }
    public string DiffBadge { get; set; } = "";
    public string DiffTooltip { get; set; } = "";
    public string DiffForegroundHex { get; set; } = "";
    public string DiffBackgroundHex { get; set; } = "";
    public string DisplayTypeLabel => string.IsNullOrEmpty(DiffBadge) ? TypeLabel : $"{DiffBadge} {TypeLabel}";
    public string EffectiveTooltip => string.IsNullOrEmpty(DiffTooltip) ? Name : DiffTooltip;
    public string SizeText => IsParent || IsDirectory ? "" : ThemePalette.FormatBytes(Size);
    public string ModifiedText => IsParent || Modified == DateTime.MinValue ? "" : Modified.ToString("yyyy-MM-dd HH:mm");
    public string PermissionsText => IsParent ? "" : RemotePermissionHelper.FormatListItemPermissions(SourceItem);
    public int PermissionsSortKey => IsParent ? -1 : RemotePermissionHelper.GetSortKey(SourceItem);
    public string IconGlyph => IsParent ? "↩" : (IsDirectory ? "📁" : (ObjectType == FtpObjectType.Link ? "🔗" : "📄"));
    public bool CanCheck => !IsParent;
    public FtpListItem? SourceItem { get; }

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (IsParent) value = false;
            if (_isChecked == value) return;
            _isChecked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public RemotePaneItem(
        string name,
        string fullName,
        FtpObjectType objectType,
        bool isParent,
        long size,
        DateTime modified,
        string typeLabel,
        FtpListItem? sourceItem = null)
    {
        Name = name;
        FullName = fullName;
        ObjectType = objectType;
        IsParent = isParent;
        Size = size;
        Modified = modified;
        TypeLabel = typeLabel;
        SourceItem = sourceItem;
    }
}

public sealed class FailedPaneItem
{
    public FailedTransferItem Source { get; }
    public string DirectionTag { get; }
    public string LocalPath => Source.Job.LocalPath;
    public string RemotePath => Source.Job.RemotePath;
    public TransferJobKind JobKind => Source.Job.Kind;
    public string ErrorMessage => LogSanitizer.Sanitize(Source.ErrorMessage);
    public string TimeText => Source.FailedAt.ToString("HH:mm:ss");
    public string FullTimeText => Source.FailedAt.ToString("yyyy-MM-dd HH:mm:ss");

    public FailedPaneItem(FailedTransferItem source)
    {
        Source = source;
        DirectionTag = (source.Job.IsUpload ? "UP" : "DL") +
            (source.Job.Kind == TransferJobKind.DirectoryScan
                ? "-DIR"
                : (source.Job.Kind == TransferJobKind.UnsupportedRemoteEntry ? "-UNSUP" : (source.Job.Kind == TransferJobKind.UploadConflict ? "-CONFLICT" : "")));
    }
}

public sealed class PaneColumnWidthsState : INotifyPropertyChanged
{
    private double _typeWidth = 76;
    private double _sizeWidth = 90;
    private double _modifiedWidth = 132;
    private double _permissionsWidth = 112;
    private double _desiredTypeWidth = 76;
    private double _desiredSizeWidth = 90;
    private double _desiredModifiedWidth = 132;
    private double _desiredPermissionsWidth = 112;
    private bool _hasPermissionsColumn;
    private double _viewportWidth = 640;
    private double _contentWidth = 640;

    public double TypeWidth
    {
        get => _typeWidth;
        private set
        {
            if (Math.Abs(_typeWidth - value) < 0.5) return;
            _typeWidth = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TypeWidth)));
        }
    }

    public double SizeWidth
    {
        get => _sizeWidth;
        private set
        {
            if (Math.Abs(_sizeWidth - value) < 0.5) return;
            _sizeWidth = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SizeWidth)));
        }
    }

    public double ModifiedWidth
    {
        get => _modifiedWidth;
        private set
        {
            if (Math.Abs(_modifiedWidth - value) < 0.5) return;
            _modifiedWidth = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ModifiedWidth)));
        }
    }

    public double PermissionsWidth
    {
        get => _permissionsWidth;
        private set
        {
            if (Math.Abs(_permissionsWidth - value) < 0.5) return;
            _permissionsWidth = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PermissionsWidth)));
        }
    }

    /// <summary>
    /// P2-06 (v1.1.29): 外側 ScrollViewer 内に配置するヘッダー＋ListBox 共通コンテナの横幅。
    /// ペイン幅が十分なときはビューポート幅に一致し横スクロールなし、極狭ペインでは
    /// 全列の最小表示幅合計を確保してヘッダーと行を同期した横スクロールで属性列まで参照可能にする。
    /// </summary>
    public double ContentWidth
    {
        get => _contentWidth;
        private set
        {
            if (Math.Abs(_contentWidth - value) < 0.5) return;
            _contentWidth = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ContentWidth)));
        }
    }

    public double RequiredMinTotalWidth { get; private set; } = 460;

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Recalculate(
        string typeHeader,
        string sizeHeader,
        string modifiedHeader,
        IEnumerable<(string TypeText, string SizeText, string ModifiedText)> rows)
        => Recalculate(
            typeHeader,
            sizeHeader,
            modifiedHeader,
            permissionsHeader: null,
            rows.Select(r => (r.TypeText, r.SizeText, r.ModifiedText, "")));

    public void Recalculate(
        string typeHeader,
        string sizeHeader,
        string modifiedHeader,
        string? permissionsHeader,
        IEnumerable<(string TypeText, string SizeText, string ModifiedText, string PermissionsText)> rows)
    {
        _hasPermissionsColumn = !string.IsNullOrEmpty(permissionsHeader);
        double wType = Math.Max(68, PaneColumnLayoutCalculator.EstimateDisplayPixelWidth(typeHeader, 7.2, 12.6, 20));
        double wSize = Math.Max(78, PaneColumnLayoutCalculator.EstimateDisplayPixelWidth(sizeHeader, 7.2, 12.6, 20));
        double wMod = Math.Max(120, PaneColumnLayoutCalculator.EstimateDisplayPixelWidth(modifiedHeader, 7.2, 12.6, 22));
        double wPerm = !_hasPermissionsColumn
            ? 0
            : Math.Max(92, PaneColumnLayoutCalculator.EstimateDisplayPixelWidth(permissionsHeader, 7.2, 12.6, 20));

        int count = 0;
        foreach (var (t, s, m, p) in rows)
        {
            if (++count > 500) break;
            double dt = PaneColumnLayoutCalculator.EstimateDisplayPixelWidth(t, 6.8, 11.8, 18);
            if (dt > wType) wType = dt;
            double ds = PaneColumnLayoutCalculator.EstimateDisplayPixelWidth(s, 6.8, 11.8, 18);
            if (ds > wSize) wSize = ds;
            double dm = PaneColumnLayoutCalculator.EstimateDisplayPixelWidth(m, 6.8, 11.8, 20);
            if (dm > wMod) wMod = dm;
            if (_hasPermissionsColumn)
            {
                double dp = PaneColumnLayoutCalculator.EstimateDisplayPixelWidth(p, 6.8, 11.8, 18);
                if (dp > wPerm) wPerm = dp;
            }
        }

        _desiredTypeWidth = Math.Min(wType, 160);
        _desiredSizeWidth = Math.Min(wSize, 160);
        _desiredModifiedWidth = Math.Min(wMod, 190);
        if (_hasPermissionsColumn)
        {
            _desiredPermissionsWidth = Math.Min(wPerm, 175);
        }

        ApplyViewportConstraint(_viewportWidth);
    }

    public void UpdateViewportWidth(double viewportWidth)
    {
        if (double.IsNaN(viewportWidth) || double.IsInfinity(viewportWidth) || viewportWidth <= 0) return;
        _viewportWidth = viewportWidth;
        ApplyViewportConstraint(viewportWidth);
    }

    private void ApplyViewportConstraint(double viewportWidth)
    {
        // Checkbox(28) + margins/padding/vertical-scrollbar reserve (~60px)
        const int fixedOverhead = 64;
        const int minName = 100;
        const int minType = 56;
        const int minSize = 66;
        const int minMod = 108;
        int minPerm = _hasPermissionsColumn ? 92 : 0;

        int availForCols = Math.Max(1, (int)Math.Floor(viewportWidth) - fixedOverhead);
        var calc = PaneColumnLayoutCalculator.Compute(
            availablePaneWidth: availForCols,
            measuredNameWidth: minName,
            measuredSizeWidth: (int)Math.Ceiling(_desiredSizeWidth),
            measuredModifiedWidth: (int)Math.Ceiling(_desiredModifiedWidth),
            measuredTypeWidth: (int)Math.Ceiling(_desiredTypeWidth),
            minNameWidth: minName,
            minSizeWidth: minSize,
            minModifiedWidth: minMod,
            minTypeWidth: minType,
            measuredPermissionsWidth: _hasPermissionsColumn ? (int)Math.Ceiling(_desiredPermissionsWidth) : 0,
            minPermissionsWidth: minPerm);

        TypeWidth = calc.TypeWidth;
        SizeWidth = calc.SizeWidth;
        ModifiedWidth = calc.ModifiedWidth;
        if (_hasPermissionsColumn)
        {
            PermissionsWidth = calc.PermissionsWidth;
        }

        RequiredMinTotalWidth = fixedOverhead + minName + calc.TypeWidth + calc.SizeWidth + calc.ModifiedWidth + (_hasPermissionsColumn ? calc.PermissionsWidth : 0);
        ContentWidth = Math.Max(viewportWidth, RequiredMinTotalWidth);
    }
}
