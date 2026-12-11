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

    public LocalPaneItem(string name, string fullPath, bool isDirectory, bool isParent, long size, DateTime modified, string typeLabel)
    {
        Name = name;
        FullPath = fullPath;
        IsDirectory = isDirectory;
        IsParent = isParent;
        Size = size;
        Modified = modified;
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
    public string RemotePath => Source.Job.RemotePath;
    public string ErrorMessage => Source.ErrorMessage;
    public string TimeText => Source.FailedAt.ToString("HH:mm:ss");

    public FailedPaneItem(FailedTransferItem source)
    {
        Source = source;
        DirectionTag = (source.Job.IsUpload ? "UP" : "DL") +
            (source.Job.Kind == TransferJobKind.DirectoryScan
                ? "-DIR"
                : (source.Job.Kind == TransferJobKind.UnsupportedRemoteEntry ? "-UNSUP" : ""));
    }
}

public sealed class PaneColumnWidthsState : INotifyPropertyChanged
{
    private double _typeWidth = 76;
    private double _sizeWidth = 90;
    private double _modifiedWidth = 132;
    private double _permissionsWidth = 112;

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
        double wType = Math.Max(68, PaneColumnLayoutCalculator.EstimateDisplayPixelWidth(typeHeader, 7.2, 12.6, 20));
        double wSize = Math.Max(78, PaneColumnLayoutCalculator.EstimateDisplayPixelWidth(sizeHeader, 7.2, 12.6, 20));
        double wMod = Math.Max(120, PaneColumnLayoutCalculator.EstimateDisplayPixelWidth(modifiedHeader, 7.2, 12.6, 22));
        double wPerm = string.IsNullOrEmpty(permissionsHeader)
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
            if (!string.IsNullOrEmpty(permissionsHeader))
            {
                double dp = PaneColumnLayoutCalculator.EstimateDisplayPixelWidth(p, 6.8, 11.8, 18);
                if (dp > wPerm) wPerm = dp;
            }
        }

        TypeWidth = Math.Min(wType, 160);
        SizeWidth = Math.Min(wSize, 160);
        ModifiedWidth = Math.Min(wMod, 190);
        if (!string.IsNullOrEmpty(permissionsHeader))
        {
            PermissionsWidth = Math.Min(wPerm, 175);
        }
    }
}
