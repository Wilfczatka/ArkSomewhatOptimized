namespace ArkOptimizer.Core.Models;

public sealed class DuplicateGroup
{
    public required string HashHex { get; init; }
    public required long FileSize { get; init; }
    public required long PhysicalSize { get; init; }
    public required string CanonicalPath { get; init; }
    public required List<string> DuplicatePaths { get; init; }

    public int TotalCount => 1 + DuplicatePaths.Count;
    public long ReclaimableBytes => PhysicalSize * DuplicatePaths.Count;
}

public sealed class DeduplicationScanResult
{
    public int ScannedFiles { get; set; }
    public int SizeCandidateFiles { get; set; }
    public int AlreadyHardlinkedFiles { get; set; }
    public List<DuplicateGroup> Groups { get; } = [];

    public int TotalDuplicateFiles => Groups.Sum(g => g.DuplicatePaths.Count);
    public long TotalReclaimableBytes => Groups.Sum(g => g.ReclaimableBytes);
    public bool WasCancelled { get; set; }
}

public sealed class DeduplicationResult
{
    public int LinksCreated { get; set; }
    public int AlreadyLinkedSkipped { get; set; }
    public int FailedCount { get; set; }
    public long BytesFreed { get; set; }
    public List<string> Warnings { get; } = [];
    public bool WasCancelled { get; set; }
}
