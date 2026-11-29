namespace ArkOptimizer.Core.Models;

public enum StripCategory
{
    UnusedMap,
    Localization,
    Movie,
    Sm4Shader,
    SingleplayerBloat,
    SaveBackup,
    LogsAndCrashes
}

public sealed class MapStripCandidate
{
    public required string MapName { get; init; }
    public required string DisplayName { get; init; }
    public required List<string> DirectoryPaths { get; init; }
    public long TotalLogicalBytes { get; set; }
    public long TotalPhysicalBytes { get; set; }
    public int FileCount { get; set; }
    public bool IsBaseMapWarning { get; init; }
    public string? WarningNote { get; init; }
    public bool IsSelected { get; set; }
}

public sealed class LanguageCandidate
{
    public required string LanguageCode { get; init; }
    public required string DisplayName { get; init; }
    public required List<string> DirectoryPaths { get; init; }
    public long TotalLogicalBytes { get; set; }
    public long TotalPhysicalBytes { get; set; }
    public int FileCount { get; set; }
    public bool IsProtected { get; init; }
    public bool KeepSelected { get; set; }
}

public sealed class FileStripCandidate
{
    public required string FullPath { get; init; }
    public required string RelativePath { get; init; }
    public required StripCategory Category { get; init; }
    public long LogicalBytes { get; init; }
    public long PhysicalBytes { get; init; }
    public DateTime LastWriteUtc { get; init; }
    public string? GroupKey { get; init; }
    public bool IsNewestBackupInGroup { get; set; }
    public bool IsSelected { get; set; }
}

public sealed class SafeStripPlan
{
    public List<MapStripCandidate> MapsToRemove { get; init; } = [];
    public List<LanguageCandidate> LanguagesToRemove { get; init; } = [];
    public List<FileStripCandidate> FilesToRemove { get; init; } = [];
    public bool UseRecycleBinForSmallFiles { get; init; } = true;

    public long TotalEstimatedBytes =>
        MapsToRemove.Sum(m => m.TotalPhysicalBytes) +
        LanguagesToRemove.Sum(l => l.TotalPhysicalBytes) +
        FilesToRemove.Sum(f => f.PhysicalBytes);

    public int TotalItemCount =>
        MapsToRemove.Sum(m => m.FileCount) +
        LanguagesToRemove.Sum(l => l.FileCount) +
        FilesToRemove.Count;

    public bool HasAnySelection =>
        MapsToRemove.Count > 0 || LanguagesToRemove.Count > 0 || FilesToRemove.Count > 0;
}

public sealed class SafeStripResult
{
    public int FilesDeleted { get; set; }
    public int DirectoriesDeleted { get; set; }
    public long BytesFreed { get; set; }
    public int FailedCount { get; set; }
    public List<string> Warnings { get; } = [];
    public bool WasCancelled { get; set; }
}
