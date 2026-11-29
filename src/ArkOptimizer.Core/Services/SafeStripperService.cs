using ArkOptimizer.Core.Models;
using ArkOptimizer.Core.Native;

namespace ArkOptimizer.Core.Services;

public sealed class SafeStripperService
{
    public async Task<SafeStripResult> ExecuteAsync(
        SafeStripPlan plan,
        IProgress<OptimizationProgress>? progress = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() => ExecuteCore(plan, progress, ct), ct);
    }

    private SafeStripResult ExecuteCore(
        SafeStripPlan plan,
        IProgress<OptimizationProgress>? progress,
        CancellationToken ct)
    {
        var result = new SafeStripResult();
        int totalUnits = plan.MapsToRemove.Sum(m => m.DirectoryPaths.Count)
            + plan.LanguagesToRemove.Sum(l => l.DirectoryPaths.Count)
            + plan.FilesToRemove.Count;
        int processed = 0;

        // 1. Unused Maps — always permanently deleted (often 10–50+ GB each, exceeding Recycle Bin limits)
        foreach (var map in plan.MapsToRemove)
        {
            foreach (var dir in map.DirectoryPaths)
            {
                ct.ThrowIfCancellationRequested();
                processed++;

                progress?.Report(new OptimizationProgress
                {
                    Stage = "Safe Stripping — Removing unused maps",
                    CurrentItem = $"{map.DisplayName} ({dir})",
                    ProcessedCount = processed,
                    TotalCount = Math.Max(1, totalUnits),
                    BytesSavedSoFar = result.BytesFreed
                });

                if (!Directory.Exists(dir))
                    continue;

                DeleteDirectoryPermanently(dir, result, ct);
            }
        }

        // 2. Unused Localizations (never delete protected languages)
        foreach (var lang in plan.LanguagesToRemove.Where(l => !l.IsProtected))
        {
            foreach (var dir in lang.DirectoryPaths)
            {
                ct.ThrowIfCancellationRequested();
                processed++;

                progress?.Report(new OptimizationProgress
                {
                    Stage = "Safe Stripping — Removing unused languages",
                    CurrentItem = $"{lang.DisplayName}",
                    ProcessedCount = processed,
                    TotalCount = Math.Max(1, totalUnits),
                    BytesSavedSoFar = result.BytesFreed
                });

                if (!Directory.Exists(dir))
                    continue;

                if (plan.UseRecycleBinForSmallFiles)
                {
                    var (count, physicalBytes) = CountDirectoryFiles(dir);
                    if (NtfsNative.MoveToRecycleBin(dir))
                    {
                        result.FilesDeleted += count;
                        result.DirectoriesDeleted++;
                        result.BytesFreed += physicalBytes;
                    }
                    else
                    {
                        result.FailedCount++;
                        result.Warnings.Add($"Failed to move to Recycle Bin: {dir}");
                    }
                }
                else
                {
                    DeleteDirectoryPermanently(dir, result, ct);
                }
            }
        }

        // 3. Individual files (Movies, Save Backups, Logs & Crash Dumps)
        var touchedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in plan.FilesToRemove)
        {
            if (ct.IsCancellationRequested)
            {
                result.WasCancelled = true;
                break;
            }

            processed++;
            progress?.Report(new OptimizationProgress
            {
                Stage = "Safe Stripping — Cleaning selected files",
                CurrentItem = file.RelativePath,
                ProcessedCount = processed,
                TotalCount = Math.Max(1, totalUnits),
                BytesSavedSoFar = result.BytesFreed
            });

            if (!File.Exists(file.FullPath))
                continue;

            long physicalSize = NtfsNative.GetCompressedFileSize(file.FullPath);

            try
            {
                bool deleted;
                if (plan.UseRecycleBinForSmallFiles)
                {
                    deleted = NtfsNative.MoveToRecycleBin(file.FullPath);
                }
                else
                {
                    ClearReadOnlyAndDeleteFile(file.FullPath);
                    deleted = true;
                }

                if (deleted)
                {
                    result.FilesDeleted++;
                    result.BytesFreed += physicalSize;
                    var parent = Path.GetDirectoryName(file.FullPath);
                    if (!string.IsNullOrEmpty(parent))
                        touchedDirs.Add(parent);
                }
                else
                {
                    result.FailedCount++;
                    result.Warnings.Add($"Could not delete: {file.RelativePath}");
                }
            }
            catch (Exception ex)
            {
                result.FailedCount++;
                result.Warnings.Add($"Failed to delete '{file.RelativePath}': {ex.Message}");
            }
        }

        // Clean up empty subdirectories under Crashes/Logs if emptied
        foreach (var dir in touchedDirs)
        {
            try
            {
                if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    var name = Path.GetFileName(dir);
                    if (!name.Equals("Saved", StringComparison.OrdinalIgnoreCase) &&
                        !name.Equals("Movies", StringComparison.OrdinalIgnoreCase) &&
                        !name.EndsWith("SavedArksLocal", StringComparison.OrdinalIgnoreCase))
                    {
                        Directory.Delete(dir);
                        result.DirectoriesDeleted++;
                    }
                }
            }
            catch { /* best effort */ }
        }

        progress?.Report(new OptimizationProgress
        {
            Stage = "Safe Stripping complete",
            ProcessedCount = totalUnits,
            TotalCount = Math.Max(1, totalUnits),
            BytesSavedSoFar = result.BytesFreed
        });

        return result;
    }

    private static void DeleteDirectoryPermanently(string dirPath, SafeStripResult result, CancellationToken ct)
    {
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };

        foreach (var file in Directory.EnumerateFiles(dirPath, "*", opts))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                long physical = NtfsNative.GetCompressedFileSize(file);
                ClearReadOnlyAndDeleteFile(file);
                result.FilesDeleted++;
                result.BytesFreed += physical;
            }
            catch (Exception ex)
            {
                result.FailedCount++;
                result.Warnings.Add($"Failed to delete '{file}': {ex.Message}");
            }
        }

        try
        {
            if (Directory.Exists(dirPath))
            {
                Directory.Delete(dirPath, recursive: true);
                result.DirectoriesDeleted++;
            }
        }
        catch (Exception ex)
        {
            result.Warnings.Add($"Could not remove directory '{dirPath}': {ex.Message}");
        }
    }

    private static void ClearReadOnlyAndDeleteFile(string path)
    {
        var ext = NtfsNative.ToExtendedPath(path);
        var attrs = File.GetAttributes(ext);
        if ((attrs & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(ext, attrs & ~FileAttributes.ReadOnly);

        File.Delete(ext);
    }

    private static (int Count, long PhysicalBytes) CountDirectoryFiles(string dirPath)
    {
        int count = 0;
        long bytes = 0;
        var seen = new HashSet<FileKey>();
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };

        foreach (var file in Directory.EnumerateFiles(dirPath, "*", opts))
        {
            count++;
            if (NtfsNative.TryGetFileIdentity(file, out var id) && seen.Add(id.Key))
                bytes += NtfsNative.GetCompressedFileSize(file);
        }

        return (count, bytes);
    }
}
