using System.Collections.Concurrent;
using System.Diagnostics;
using ArkOptimizer.Core.Models;
using ArkOptimizer.Core.Native;

namespace ArkOptimizer.Core.Services;

public sealed class NtfsCompressionService
{
    public static readonly HashSet<string> IncompressibleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".wmv", ".mkv", ".avi", ".webm", ".bik", ".bk2",
        ".ogg", ".mp3", ".flac", ".aac", ".m4a",
        ".zip", ".7z", ".rar", ".gz", ".bz2", ".xz", ".zst",
        ".png", ".jpg", ".jpeg", ".webp", ".gif"
    };

    private sealed record UniqueFileTarget(string Path, long LogicalSize, long PhysicalSizeBefore);

    public async Task<CompressionResult> CompressAsync(
        string arkRootPath,
        CompressionOptions options,
        IProgress<OptimizationProgress>? progress = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() => RunCompressionCoreAsync(arkRootPath, options, decompress: false, progress, ct), ct);
    }

    public async Task<CompressionResult> DecompressAllAsync(
        string arkRootPath,
        int maxThreads,
        IProgress<OptimizationProgress>? progress = null,
        CancellationToken ct = default)
    {
        var opts = new CompressionOptions { MaxThreads = maxThreads };
        return await Task.Run(() => RunCompressionCoreAsync(arkRootPath, opts, decompress: true, progress, ct), ct);
    }

    private async Task<CompressionResult> RunCompressionCoreAsync(
        string arkRootPath,
        CompressionOptions options,
        bool decompress,
        IProgress<OptimizationProgress>? progress,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var result = new CompressionResult();
        var fullRoot = Path.GetFullPath(arkRootPath);

        if (!NtfsNative.IsNtfsVolume(fullRoot))
            throw new InvalidOperationException($"Drive containing '{fullRoot}' is not formatted as NTFS.");

        string stageTitle = decompress
            ? "NTFS Decompression — Indexing files..."
            : $"NTFS Compression ({options.Algorithm}) — Indexing unique files...";

        progress?.Report(new OptimizationProgress { Stage = stageTitle });

        // Deduplicate by NTFS FileIdentity so hardlinked files are only compressed/decompressed ONCE!
        var seenInodes = new HashSet<FileKey>();
        var targets = new List<UniqueFileTarget>();
        long totalLogicalToProcess = 0;

        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        foreach (var filePath in Directory.EnumerateFiles(fullRoot, "*", enumOptions))
        {
            if (ct.IsCancellationRequested)
            {
                result.WasCancelled = true;
                sw.Stop();
                result.Elapsed = sw.Elapsed;
                return result;
            }

            if (!NtfsNative.TryGetFileIdentity(filePath, out var id))
                continue;

            if (!seenInodes.Add(id.Key))
            {
                result.SkippedDuplicateInodes++;
                continue;
            }

            if (!decompress)
            {
                if (id.LogicalSize < options.MinFileSizeBytes)
                {
                    result.SkippedIncompressibleOrSmall++;
                    continue;
                }

                if (options.SkipIncompressibleExtensions)
                {
                    var ext = Path.GetExtension(filePath);
                    if (!string.IsNullOrEmpty(ext) && IncompressibleExtensions.Contains(ext))
                    {
                        result.SkippedIncompressibleOrSmall++;
                        continue;
                    }
                }
            }

            long physicalBefore = NtfsNative.GetCompressedFileSize(filePath);
            targets.Add(new UniqueFileTarget(filePath, id.LogicalSize, physicalBefore));
            totalLogicalToProcess += id.LogicalSize;
        }

        result.UniqueFilesEvaluated = targets.Count;
        if (targets.Count == 0)
        {
            sw.Stop();
            result.Elapsed = sw.Elapsed;
            return result;
        }

        int processed = 0;
        int compressedCount = 0;
        int decompressedCount = 0;
        int alreadyCount = 0;
        int notBeneficialCount = 0;
        int failedCount = 0;
        long totalBefore = 0;
        long totalAfter = 0;
        long logicalProcessed = 0;
        long lastReportTick = Environment.TickCount64;
        var warnings = new ConcurrentQueue<string>();

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(options.MaxThreads, 1, Environment.ProcessorCount),
            CancellationToken = ct
        };

        var workSw = Stopwatch.StartNew();

        try
        {
            await Parallel.ForEachAsync(targets, parallelOptions, (target, token) =>
            {
                token.ThrowIfCancellationRequested();

                var opResult = decompress
                    ? WofNative.DecompressFile(target.Path)
                    : WofNative.CompressFile(target.Path, options.Algorithm, options.SkipAlreadyCompressedSameAlgorithm);

                long physicalAfter = target.PhysicalSizeBefore;

                switch (opResult.Status)
                {
                    case WofStatus.Compressed:
                        Interlocked.Increment(ref compressedCount);
                        physicalAfter = NtfsNative.GetCompressedFileSize(target.Path);
                        break;
                    case WofStatus.Decompressed:
                        Interlocked.Increment(ref decompressedCount);
                        physicalAfter = NtfsNative.GetCompressedFileSize(target.Path);
                        break;
                    case WofStatus.AlreadyInTargetState:
                        Interlocked.Increment(ref alreadyCount);
                        break;
                    case WofStatus.NotBeneficial:
                    case WofStatus.SkippedTooSmall:
                        Interlocked.Increment(ref notBeneficialCount);
                        break;
                    case WofStatus.LockedOrAccessDenied:
                        Interlocked.Increment(ref failedCount);
                        if (warnings.Count < 50)
                            warnings.Enqueue($"Locked/Denied: {Path.GetRelativePath(fullRoot, target.Path)}");
                        break;
                    default:
                        Interlocked.Increment(ref failedCount);
                        if (warnings.Count < 50)
                            warnings.Enqueue($"Error 0x{opResult.ErrorCode:X8}: {Path.GetRelativePath(fullRoot, target.Path)}");
                        break;
                }

                Interlocked.Add(ref totalBefore, target.PhysicalSizeBefore);
                Interlocked.Add(ref totalAfter, physicalAfter);
                long doneLogical = Interlocked.Add(ref logicalProcessed, target.LogicalSize);
                int done = Interlocked.Increment(ref processed);

                long now = Environment.TickCount64;
                if (progress != null && now - Interlocked.Read(ref lastReportTick) >= 150)
                {
                    Interlocked.Exchange(ref lastReportTick, now);
                    double elapsedSec = Math.Max(0.2, workSw.Elapsed.TotalSeconds);
                    double rate = doneLogical / elapsedSec;
                    long remainingBytes = Math.Max(0, totalLogicalToProcess - doneLogical);
                    TimeSpan? eta = rate > 1024 ? TimeSpan.FromSeconds(remainingBytes / rate) : null;

                    long savedNow = Math.Max(0, Interlocked.Read(ref totalBefore) - Interlocked.Read(ref totalAfter));
                    progress.Report(new OptimizationProgress
                    {
                        Stage = decompress
                            ? "Decompressing NTFS WOF files..."
                            : $"Compressing with {options.Algorithm} ({options.MaxThreads} threads)...",
                        CurrentItem = Path.GetRelativePath(fullRoot, target.Path),
                        ProcessedCount = done,
                        TotalCount = targets.Count,
                        BytesSavedSoFar = savedNow,
                        ThroughputBytesPerSec = rate,
                        EstimatedRemaining = eta
                    });
                }

                return ValueTask.CompletedTask;
            });
        }
        catch (OperationCanceledException)
        {
            result.WasCancelled = true;
        }

        sw.Stop();
        result.Elapsed = sw.Elapsed;
        result.FilesCompressed = compressedCount;
        result.FilesDecompressed = decompressedCount;
        result.SkippedAlreadyInState = alreadyCount;
        result.SkippedIncompressibleOrSmall += notBeneficialCount;
        result.FailedOrLocked = failedCount;
        result.PhysicalBytesBefore = totalBefore;
        result.PhysicalBytesAfter = totalAfter;
        result.Warnings.AddRange(warnings);

        progress?.Report(new OptimizationProgress
        {
            Stage = decompress ? "NTFS decompression complete" : $"NTFS {options.Algorithm} compression complete",
            ProcessedCount = processed,
            TotalCount = targets.Count,
            BytesSavedSoFar = result.BytesSaved
        });

        return result;
    }
}
