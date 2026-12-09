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
