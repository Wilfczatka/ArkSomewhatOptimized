using ArkOptimizer.Core.Native;

namespace ArkOptimizer.Core.Models;

public sealed class CompressionOptions
{
    public WofAlgorithm Algorithm { get; set; } = WofAlgorithm.Lzx;
    public int MaxThreads { get; set; } = Math.Max(1, (int)Math.Ceiling(Environment.ProcessorCount * 0.75));
    public bool SkipAlreadyCompressedSameAlgorithm { get; set; } = true;
    public bool SkipIncompressibleExtensions { get; set; } = true;
    public long MinFileSizeBytes { get; set; } = 4096;
}

public sealed class CompressionResult
{
    public int UniqueFilesEvaluated { get; set; }
    public int FilesCompressed { get; set; }
    public int FilesDecompressed { get; set; }
    public int SkippedAlreadyInState { get; set; }
    public int SkippedIncompressibleOrSmall { get; set; }
    public int SkippedDuplicateInodes { get; set; }
    public int FailedOrLocked { get; set; }
    public long PhysicalBytesBefore { get; set; }
    public long PhysicalBytesAfter { get; set; }
    public long BytesSaved => Math.Max(0, PhysicalBytesBefore - PhysicalBytesAfter);
    public TimeSpan Elapsed { get; set; }
    public bool WasCancelled { get; set; }
    public List<string> Warnings { get; } = [];
}

public sealed class ArkAnalysisReport
{
    public required string ArkRootPath { get; init; }
    public bool IsNtfs { get; init; }
    public bool IsArkRunning { get; init; }

    public int TotalFileEntries { get; set; }
    public int UniquePhysicalFiles { get; set; }
    public int HardlinkedExtraEntries { get; set; }
    public int WofCompressedUniqueFiles { get; set; }

    public long TotalLogicalBytes { get; set; }
    public long TotalPhysicalBytes { get; set; }
    public long HardlinkBytesSaved { get; set; }
    public long CompressionBytesSaved { get; set; }
    public long UncompressedCompressibleBytes { get; set; }

    public long TotalBytesAlreadySaved => Math.Max(0, TotalLogicalBytes - TotalPhysicalBytes);
    public double SavingsPercent => TotalLogicalBytes > 0 ? (double)TotalBytesAlreadySaved / TotalLogicalBytes * 100.0 : 0.0;

    public List<MapStripCandidate> Maps { get; } = [];
    public List<LanguageCandidate> Languages { get; } = [];
    public List<FileStripCandidate> Movies { get; } = [];
    public List<FileStripCandidate> Sm4Shaders { get; } = [];
    public List<FileStripCandidate> SingleplayerBloat { get; } = [];
    public List<FileStripCandidate> SaveBackups { get; } = [];
    public List<FileStripCandidate> LogsAndCrashes { get; } = [];

    public (long MinSavings, long MaxSavings) EstimateAdditionalCompressionSavings(WofAlgorithm algorithm)
    {
        var (minRatio, maxRatio) = algorithm switch
        {
            WofAlgorithm.Lzx => (0.40, 0.48),
            WofAlgorithm.Xpress16K => (0.30, 0.38),
            WofAlgorithm.Xpress8K => (0.25, 0.33),
            WofAlgorithm.Xpress4K => (0.20, 0.27),
            _ => (0.30, 0.40)
        };

        return ((long)(UncompressedCompressibleBytes * minRatio), (long)(UncompressedCompressibleBytes * maxRatio));
    }

    public TimeSpan ScanDuration { get; set; }
}

public sealed class OptimizationProgress
{
    public required string Stage { get; init; }
    public string CurrentItem { get; init; } = string.Empty;
    public int ProcessedCount { get; init; }
    public int TotalCount { get; init; }
    public long BytesSavedSoFar { get; init; }
    public double ThroughputBytesPerSec { get; init; }
    public TimeSpan? EstimatedRemaining { get; init; }

    public double Percent => TotalCount > 0 ? Math.Clamp((double)ProcessedCount / TotalCount * 100.0, 0, 100) : 0;
}
