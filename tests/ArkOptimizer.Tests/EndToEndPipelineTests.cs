using System.Text;
using ArkOptimizer.Core.Models;
using ArkOptimizer.Core.Native;
using ArkOptimizer.Core.Services;
using Blake3;

namespace ArkOptimizer.Tests;

public sealed class EndToEndPipelineTests : IDisposable
{
    private readonly string _tempDir;

    public EndToEndPipelineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ArkOpt_E2ETest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { /* best effort */ }
    }

    [Fact]
    public async Task FullPipeline_StripThenDeduplicateThenCompress_MaximizesSavingsWithoutCorruption()
    {
        byte[] sharedMesh = CreateCompressibleAsset(500_000, "SharedDinoMesh_ARK_");
        byte[] islandTerrain = CreateCompressibleAsset(600_000, "IslandTerrain_ARK_");
        var sharedHash = Hasher.Hash(sharedMesh).ToString();
        var terrainHash = Hasher.Hash(islandTerrain).ToString();

        var asset1 = WriteAsset("ShooterGame/Content/Maps/Map1/Dino.uasset", sharedMesh);
        var asset2 = WriteAsset("ShooterGame/Content/Maps/Map2/Dino.uasset", sharedMesh);
        var terrain = WriteAsset("ShooterGame/SeekFreeContent/Maps/TheIslandSubMaps/Terrain.umap", islandTerrain);
        WriteAsset("ShooterGame/SeekFreeContent/Maps/Fjordur/Unused.umap", CreateCompressibleAsset(400_000, "Fjordur_"));
        WriteAsset("ShooterGame/Content/Localization/Game/en/Game.locres", CreateCompressibleAsset(20_000, "EN_"));
        WriteAsset("ShooterGame/Content/Localization/Game/fr/Game.locres", CreateCompressibleAsset(20_000, "FR_"));
        var saveFile = WriteAsset("ShooterGame/Saved/SavedArksLocal/TheIsland.ark", CreateCompressibleAsset(100_000, "SaveData_"));
        var saveHash = Hasher.Hash(File.ReadAllBytes(saveFile)).ToString();

        var analyzer = new ArkAnalyzer();
        var beforeReport = await analyzer.AnalyzeAsync(_tempDir);

        // 1. Safe Stripping: remove Fjordur + French localization
        var stripPlan = new SafeStripPlan
        {
            UseRecycleBinForSmallFiles = false,
            MapsToRemove = [beforeReport.Maps.Single(m => m.MapName == "Fjordur")],
            LanguagesToRemove = [beforeReport.Languages.Single(l => l.LanguageCode == "fr")]
        };
        var stripRes = await new SafeStripperService().ExecuteAsync(stripPlan);
        Assert.True(stripRes.BytesFreed >= 400_000);

        // 2. Deduplication: link Dino.uasset across Map1 and Map2
        var dedupSvc = new DeduplicationService();
        var scan = await dedupSvc.ScanAsync(_tempDir);
        var dedupRes = await dedupSvc.ExecuteAsync(scan);
        Assert.Equal(1, dedupRes.LinksCreated);

        // 3. Multi-threaded NTFS LZX Compression
        var compSvc = new NtfsCompressionService();
        var compRes = await compSvc.CompressAsync(_tempDir, new CompressionOptions
        {
            Algorithm = WofAlgorithm.Lzx,
            MaxThreads = 2
        });

        Assert.Equal(0, compRes.FailedOrLocked);
        Assert.True(compRes.SkippedDuplicateInodes >= 1, "Hardlinked inode should be compressed only once.");
        Assert.True(compRes.BytesSaved > 500_000);

        // 4. Final Re-Analyze & Integrity Verification
        var afterReport = await analyzer.AnalyzeAsync(_tempDir);
        Assert.True(afterReport.TotalPhysicalBytes < beforeReport.TotalPhysicalBytes / 3,
            $"Expected massive reduction: before={beforeReport.TotalPhysicalBytes}, after={afterReport.TotalPhysicalBytes}");
        Assert.Equal(1, afterReport.HardlinkedExtraEntries);
        Assert.True(afterReport.WofCompressedUniqueFiles >= 3);

        // Verify every surviving file is byte-for-byte identical
        Assert.Equal(sharedHash, Hasher.Hash(File.ReadAllBytes(asset1)).ToString());
        Assert.Equal(sharedHash, Hasher.Hash(File.ReadAllBytes(asset2)).ToString());
        Assert.Equal(terrainHash, Hasher.Hash(File.ReadAllBytes(terrain)).ToString());
        Assert.Equal(saveHash, Hasher.Hash(File.ReadAllBytes(saveFile)).ToString());
    }

    private string WriteAsset(string rel, byte[] content)
    {
        var full = Path.Combine(_tempDir, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, content);
        return full;
    }

    private static byte[] CreateCompressibleAsset(int size, string seed)
    {
        var chunk = Encoding.UTF8.GetBytes(seed + "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ");
        var data = new byte[size];
        for (int i = 0; i < size; i++)
            data[i] = (byte)(chunk[i % chunk.Length] ^ ((i / 8192) & 0x07));
        return data;
    }
}
