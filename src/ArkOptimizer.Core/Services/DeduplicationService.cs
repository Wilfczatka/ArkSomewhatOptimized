using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using ArkOptimizer.Core.Models;
using ArkOptimizer.Core.Native;
using Blake3;

namespace ArkOptimizer.Core.Services;

public sealed class DeduplicationService
{
    private const long MinFileSizeBytes = 4096;
    private const int PreHashChunkBytes = 64 * 1024;
    private const int StreamBufferBytes = 256 * 1024;

    private sealed record FileEntry(string Path, FileIdentity Identity, long PhysicalSize);

    /// <summary>
    /// Scans read-only game asset folders (<c>ShooterGame\Content</c> and <c>ShooterGame\SeekFreeContent</c>)
    /// for byte-identical duplicate files using Size + FileIdentity grouping → 64KB Head+Tail BLAKE3 pre-hash
    /// → Full parallel BLAKE3 hash. Strictly excludes Saved, Config, and *.ini files.
    /// </summary>
    public async Task<DeduplicationScanResult> ScanAsync(
        string arkRootPath,
        int maxConcurrency = 4,
        IProgress<OptimizationProgress>? progress = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() => ScanCoreAsync(arkRootPath, maxConcurrency, progress, ct), ct);
    }

    private async Task<DeduplicationScanResult> ScanCoreAsync(
        string arkRootPath,
        int maxConcurrency,
        IProgress<OptimizationProgress>? progress,
        CancellationToken ct)
    {
        var result = new DeduplicationScanResult();
        var fullRoot = Path.GetFullPath(arkRootPath);
        string[] scanRoots =
        [
            Path.Combine(fullRoot, "ShooterGame", "Content"),
            Path.Combine(fullRoot, "ShooterGame", "SeekFreeContent")
        ];

        var existingRoots = scanRoots.Where(Directory.Exists).ToList();
        if (existingRoots.Count == 0)
            return result;

        progress?.Report(new OptimizationProgress
        {
            Stage = "Deduplication — Indexing Content & SeekFreeContent..."
        });

        // Stage 1: Group by logical size & deduplicate already-hardlinked FileKeys
        var bySize = new Dictionary<long, Dictionary<FileKey, FileEntry>>();
        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        foreach (var scanRoot in existingRoots)
        foreach (var path in Directory.EnumerateFiles(scanRoot, "*", enumOptions))
        {
            if (ct.IsCancellationRequested)
            {
                result.WasCancelled = true;
                return result;
            }

            // Extra safety guard: never deduplicate .ini or config files even if misplaced
            if (path.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
                continue;

            result.ScannedFiles++;

            if (!NtfsNative.TryGetFileIdentity(path, out var id))
                continue;

            if (id.LogicalSize < MinFileSizeBytes)
                continue;

            if (!bySize.TryGetValue(id.LogicalSize, out var inodeMap))
            {
                inodeMap = new Dictionary<FileKey, FileEntry>();
                bySize[id.LogicalSize] = inodeMap;
            }

            if (inodeMap.TryGetValue(id.Key, out var existing))
            {
                // Already hardlinked to the exact same physical file!
                result.AlreadyHardlinkedFiles++;
                // Prefer the path with more links (same inode, keep first)
                _ = existing;
                continue;
            }

            long physical = NtfsNative.GetCompressedFileSize(path);
            inodeMap[id.Key] = new FileEntry(path, id, physical);
        }

        // Only sizes with >= 2 distinct physical inodes can be deduplicated
        var sizeCandidates = bySize.Values
            .Where(m => m.Count >= 2)
            .SelectMany(m => m.Values)
            .ToList();

        result.SizeCandidateFiles = sizeCandidates.Count;
        if (sizeCandidates.Count == 0)
        {
            progress?.Report(new OptimizationProgress
            {
                Stage = "Deduplication scan complete — no duplicates found",
                ProcessedCount = 1,
                TotalCount = 1
            });
            return result;
        }

        // Stage 2: Fast Head + Tail BLAKE3 Pre-Hash
        var preHashBuckets = new ConcurrentDictionary<string, ConcurrentBag<FileEntry>>(StringComparer.Ordinal);
        int preProcessed = 0;
        long lastReport = Environment.TickCount64;
        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(maxConcurrency, 1, 8),
            CancellationToken = ct
        };

        try
        {
            await Parallel.ForEachAsync(sizeCandidates, parallelOpts, async (entry, token) =>
            {
                var preHash = await ComputePreHashAsync(entry.Path, entry.Identity.LogicalSize, token);
                if (preHash != null)
                {
                    var key = $"{entry.Identity.LogicalSize}:{preHash}";
                    preHashBuckets.GetOrAdd(key, _ => []).Add(entry);
                }

                int done = Interlocked.Increment(ref preProcessed);
                long now = Environment.TickCount64;
                if (progress != null && now - Interlocked.Read(ref lastReport) >= 150)
                {
                    Interlocked.Exchange(ref lastReport, now);
                    progress.Report(new OptimizationProgress
                    {
                        Stage = "Deduplication — Fast pre-hashing candidates...",
                        CurrentItem = Path.GetFileName(entry.Path),
                        ProcessedCount = done,
                        TotalCount = sizeCandidates.Count
                    });
                }
            });
        }
        catch (OperationCanceledException)
        {
            result.WasCancelled = true;
            return result;
        }

        // Only pre-hash buckets with >= 2 distinct physical files need full BLAKE3 hashing
        var fullHashCandidates = preHashBuckets.Values
            .Where(b => b.Count >= 2)
            .SelectMany(b => b)
            .ToList();

        if (fullHashCandidates.Count == 0)
        {
            progress?.Report(new OptimizationProgress
            {
                Stage = "Deduplication scan complete — no duplicates found",
                ProcessedCount = 1,
                TotalCount = 1
            });
            return result;
        }

        // Stage 3: Full Streaming BLAKE3 Hash
        var fullHashBuckets = new ConcurrentDictionary<string, ConcurrentBag<FileEntry>>(StringComparer.Ordinal);
        int fullProcessed = 0;
        long bytesHashed = 0;
        var sw = Stopwatch.StartNew();

        try
        {
            await Parallel.ForEachAsync(fullHashCandidates, parallelOpts, async (entry, token) =>
            {
                var fullHash = await ComputeFullBlake3Async(entry.Path, token);
                if (fullHash != null)
                {
                    // Include volume serial so we never try to hardlink across different volumes
                    var key = $"{entry.Identity.VolumeSerialNumber}:{entry.Identity.LogicalSize}:{fullHash}";
                    fullHashBuckets.GetOrAdd(key, _ => []).Add(entry);
                }

                int done = Interlocked.Increment(ref fullProcessed);
                long hashed = Interlocked.Add(ref bytesHashed, entry.Identity.LogicalSize);
                long now = Environment.TickCount64;

                if (progress != null && now - Interlocked.Read(ref lastReport) >= 150)
                {
                    Interlocked.Exchange(ref lastReport, now);
                    double elapsedSec = Math.Max(0.1, sw.Elapsed.TotalSeconds);
                    progress.Report(new OptimizationProgress
                    {
                        Stage = "Deduplication — Verifying full BLAKE3 hashes...",
                        CurrentItem = Path.GetFileName(entry.Path),
                        ProcessedCount = done,
                        TotalCount = fullHashCandidates.Count,
                        ThroughputBytesPerSec = hashed / elapsedSec
                    });
                }
            });
        }
        catch (OperationCanceledException)
        {
            result.WasCancelled = true;
            return result;
        }

        foreach (var kvp in fullHashBuckets)
        {
            var entries = kvp.Value
                .OrderByDescending(e => e.Identity.NumberOfLinks)
                .ThenBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (entries.Count < 2)
                continue;

            var canonical = entries[0];
            var hashHex = kvp.Key.Split(':')[2];
            result.Groups.Add(new DuplicateGroup
            {
                HashHex = hashHex,
                FileSize = canonical.Identity.LogicalSize,
                PhysicalSize = canonical.PhysicalSize,
                CanonicalPath = canonical.Path,
                DuplicatePaths = entries.Skip(1).Select(e => e.Path).ToList()
            });
        }

        result.Groups.Sort((a, b) => b.ReclaimableBytes.CompareTo(a.ReclaimableBytes));

        progress?.Report(new OptimizationProgress
        {
            Stage = "Deduplication scan complete",
            ProcessedCount = fullHashCandidates.Count,
            TotalCount = fullHashCandidates.Count,
            BytesSavedSoFar = result.TotalReclaimableBytes
        });

        return result;
    }

    /// <summary>
    /// Atomically replaces duplicate files in confirmed <see cref="DuplicateGroup"/>s with NTFS hardlinks.
    /// </summary>
    public async Task<DeduplicationResult> ExecuteAsync(
        DeduplicationScanResult scanResult,
        IProgress<OptimizationProgress>? progress = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() => ExecuteCore(scanResult, progress, ct), ct);
    }

    private static DeduplicationResult ExecuteCore(
        DeduplicationScanResult scanResult,
        IProgress<OptimizationProgress>? progress,
        CancellationToken ct)
    {
        var result = new DeduplicationResult();
        int totalToLink = scanResult.TotalDuplicateFiles;
        int processed = 0;

        foreach (var group in scanResult.Groups)
        {
            foreach (var dupPath in group.DuplicatePaths)
            {
                if (ct.IsCancellationRequested)
                {
                    result.WasCancelled = true;
                    return result;
                }

                processed++;
                progress?.Report(new OptimizationProgress
                {
                    Stage = "Deduplication — Creating atomic NTFS hardlinks...",
                    CurrentItem = Path.GetFileName(dupPath),
                    ProcessedCount = processed,
                    TotalCount = Math.Max(1, totalToLink),
                    BytesSavedSoFar = result.BytesFreed
                });

                try
                {
                    long physicalBefore = NtfsNative.GetCompressedFileSize(dupPath);
                    bool linked = NtfsNative.ReplaceWithHardLinkAtomic(dupPath, group.CanonicalPath);
                    if (linked)
                    {
                        result.LinksCreated++;
                        result.BytesFreed += physicalBefore;
                    }
                    else
                    {
                        result.AlreadyLinkedSkipped++;
                    }
                }
                catch (Exception ex)
                {
                    result.FailedCount++;
                    result.Warnings.Add($"Could not hardlink '{dupPath}': {ex.Message}");
                }
            }
        }

        progress?.Report(new OptimizationProgress
        {
            Stage = "Deduplication complete",
            ProcessedCount = totalToLink,
            TotalCount = Math.Max(1, totalToLink),
            BytesSavedSoFar = result.BytesFreed
        });

        return result;
    }

    private static async Task<string?> ComputePreHashAsync(string path, long fileSize, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(PreHashChunkBytes);
        try
        {
            await using var fs = new FileStream(
                NtfsNative.ToExtendedPath(path),
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                useAsync: true);

            using var hasher = Hasher.New();

            if (fileSize <= PreHashChunkBytes * 2L)
            {
                int read;
                while ((read = await fs.ReadAsync(buffer.AsMemory(0, PreHashChunkBytes), ct)) > 0)
                    hasher.Update(buffer.AsSpan(0, read));
            }
            else
            {
                // First 64 KB
                int headRead = await ReadExactOrEofAsync(fs, buffer.AsMemory(0, PreHashChunkBytes), ct);
                hasher.Update(buffer.AsSpan(0, headRead));

                // Last 64 KB
                fs.Seek(-PreHashChunkBytes, SeekOrigin.End);
                int tailRead = await ReadExactOrEofAsync(fs, buffer.AsMemory(0, PreHashChunkBytes), ct);
                hasher.Update(buffer.AsSpan(0, tailRead));
            }

            return hasher.Finalize().ToString();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<string?> ComputeFullBlake3Async(string path, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamBufferBytes);
        try
        {
            await using var fs = new FileStream(
                NtfsNative.ToExtendedPath(path),
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: StreamBufferBytes,
                useAsync: true);

            using var hasher = Hasher.New();
            int read;
            while ((read = await fs.ReadAsync(buffer.AsMemory(0, StreamBufferBytes), ct)) > 0)
            {
                hasher.Update(buffer.AsSpan(0, read));
            }

            return hasher.Finalize().ToString();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<int> ReadExactOrEofAsync(Stream stream, Memory<byte> destination, CancellationToken ct)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int read = await stream.ReadAsync(destination[total..], ct);
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }
}
