using ArkOptimizer.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ArkOptimizer.App.ViewModels;

public sealed partial class MapItemViewModel : ObservableObject
{
    private readonly Action _onSelectionChanged;

    public MapStripCandidate Model { get; }
    public string DisplayName => Model.DisplayName;
    public string MapName => Model.MapName;
    public int FileCount => Model.FileCount;
    public long PhysicalBytes => Model.TotalPhysicalBytes;
    public string SizeFormatted => ByteFormatter.Format(Model.TotalPhysicalBytes);
    public bool IsBaseMapWarning => Model.IsBaseMapWarning;
    public string? WarningNote => Model.WarningNote;
    public string PathsTooltip => string.Join(Environment.NewLine, Model.DirectoryPaths);

    [ObservableProperty]
    private bool _isSelected;

    public MapItemViewModel(MapStripCandidate model, Action onSelectionChanged)
    {
        Model = model;
        _onSelectionChanged = onSelectionChanged;
        _isSelected = model.IsSelected;
    }

    partial void OnIsSelectedChanged(bool value)
    {
        Model.IsSelected = value;
        _onSelectionChanged();
    }
}

public sealed partial class LanguageItemViewModel : ObservableObject
{
    private readonly Action _onSelectionChanged;

    public LanguageCandidate Model { get; }
    public string DisplayName => Model.DisplayName;
    public string LanguageCode => Model.LanguageCode;
    public bool IsProtected => Model.IsProtected;
    public bool CanToggle => !Model.IsProtected;
    public long PhysicalBytes => Model.TotalPhysicalBytes;
    public string SizeFormatted => ByteFormatter.Format(Model.TotalPhysicalBytes);

    [ObservableProperty]
    private bool _keepSelected;

    public LanguageItemViewModel(LanguageCandidate model, Action onSelectionChanged)
    {
        Model = model;
        _onSelectionChanged = onSelectionChanged;
        _keepSelected = model.KeepSelected;
    }

    partial void OnKeepSelectedChanged(bool value)
    {
        if (IsProtected && !value)
        {
            KeepSelected = true;
            return;
        }
        Model.KeepSelected = value;
        _onSelectionChanged();
    }
}

public sealed partial class FileItemViewModel : ObservableObject
{
    private readonly Action _onSelectionChanged;

    public FileStripCandidate Model { get; }
    public string RelativePath => Model.RelativePath;
    public long PhysicalBytes => Model.PhysicalBytes;
    public string SizeFormatted => ByteFormatter.Format(Model.PhysicalBytes);
    public bool IsNewestBackupInGroup => Model.IsNewestBackupInGroup;
    public string LastWriteFormatted => Model.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isProtectedByNewestRule;

    public bool CanToggle => !IsProtectedByNewestRule;

    public FileItemViewModel(FileStripCandidate model, Action onSelectionChanged)
    {
        Model = model;
        _onSelectionChanged = onSelectionChanged;
        _isSelected = model.IsSelected;
    }

    partial void OnIsSelectedChanged(bool value)
    {
        Model.IsSelected = value;
        _onSelectionChanged();
    }

    partial void OnIsProtectedByNewestRuleChanged(bool value)
    {
        OnPropertyChanged(nameof(CanToggle));
        if (value && IsSelected)
            IsSelected = false;
    }
}

public sealed class DuplicateGroupViewModel
{
    public DuplicateGroup Model { get; }
    public string FileName => System.IO.Path.GetFileName(Model.CanonicalPath);
    public string CanonicalRelative { get; }
    public int CopyCount => Model.TotalCount;
    public int DuplicatesToLink => Model.DuplicatePaths.Count;
    public string SingleFileSize => ByteFormatter.Format(Model.PhysicalSize);
    public string ReclaimableFormatted => ByteFormatter.Format(Model.ReclaimableBytes);
    public string ShortHash => Model.HashHex.Length > 12 ? Model.HashHex[..12] + "…" : Model.HashHex;

    public DuplicateGroupViewModel(DuplicateGroup model, string arkRoot)
    {
        Model = model;
        CanonicalRelative = System.IO.Path.GetRelativePath(arkRoot, model.CanonicalPath);
    }
}
