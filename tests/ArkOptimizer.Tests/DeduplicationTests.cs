using System.Security.Cryptography;
using ArkOptimizer.Core.Native;
using ArkOptimizer.Core.Services;
using Blake3;

namespace ArkOptimizer.Tests;

public sealed class DeduplicationTests : IDisposable
{
    private readonly string _tempDir;

    public DeduplicationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ArkOpt_DedupTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                foreach (var f in Directory.EnumerateFiles(_tempDir, "*", SearchOption.AllDirectories))
                {
                    var attrs = File.GetAttributes(f);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(f, attrs & ~FileAttributes.ReadOnly);
                }
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { /* best effort */ }
    }

    [Fact]
    public async Task Deduplication_LinksIdenticalContentFiles_IgnoresSavedAndIni_AndIsIdempotent()
    {
        var contentMapA = Path.Combine(_tempDir, "ShooterGame", "Content", "Maps", "MapA");
        var contentMapB = Path.Combine(_tempDir, "ShooterGame", "Content", "Maps", "MapB");
        var seekFreeMap = Path.Combine(_tempDir, "ShooterGame", "SeekFreeContent", "Maps", "MapC");
        var savedDir = Path.Combine(_tempDir, "ShooterGame", "Saved", "SavedArksLocal");
        var configDir = Path.Combine(_tempDir, "ShooterGame", "Saved", "Config");
        Directory.CreateDirectory(contentMapA);
        Directory.CreateDirectory(contentMapB);
        Directory.CreateDirectory(seekFreeMap);
        Directory.CreateDirectory(savedDir);
        Directory.CreateDirectory(configDir);

        byte[] sharedAsset = RandomNumberGenerator.GetBytes(300_000);
        byte[] uniqueAsset = RandomNumberGenerator.GetBytes(300_000);
        var sharedHash = Hasher.Hash(sharedAsset).ToString();

        var fileA = Path.Combine(contentMapA, "RockMesh.uasset");
        var fileB = Path.Combine(contentMapB, "RockMesh.uasset");
        var fileC = Path.Combine(seekFreeMap, "RockMesh.uasset");
        var fileUnique = Path.Combine(contentMapB, "UniqueMesh.uasset");
        var ini1 = Path.Combine(contentMapA, "Config.ini");
        var ini2 = Path.Combine(contentMapB, "Config.ini");
        var save1 = Path.Combine(savedDir, "TheIsland.ark");
        var save2 = Path.Combine(savedDir, "Copy.ark");

        File.WriteAllBytes(fileA, sharedAsset);
        File.WriteAllBytes(fileB, sharedAsset);
        File.WriteAllBytes(fileC, sharedAsset);
        File.SetAttributes(fileB, FileAttributes.ReadOnly); // Verify ReadOnly duplicate succeeds
        File.WriteAllBytes(fileUnique, uniqueAsset);
        File.WriteAllBytes(ini1, sharedAsset);
        File.WriteAllBytes(ini2, sharedAsset);
        File.WriteAllBytes(save1, sharedAsset);
        File.WriteAllBytes(save2, sharedAsset);

        var dedup = new DeduplicationService();
        var scan = await dedup.ScanAsync(_tempDir);

        Assert.Single(scan.Groups);
        Assert.Equal(2, scan.TotalDuplicateFiles);
        Assert.True(scan.TotalReclaimableBytes >= 600_000);

        var exec = await dedup.ExecuteAsync(scan);
        Assert.Equal(2, exec.LinksCreated);
        Assert.Equal(0, exec.FailedCount);
        Assert.True(exec.BytesFreed >= 600_000);

        // Verify fileA, fileB (Content) and fileC (SeekFreeContent) share the exact same NTFS FileIndex and have 3 links
        Assert.True(NtfsNative.TryGetFileIdentity(fileA, out var idA));
        Assert.True(NtfsNative.TryGetFileIdentity(fileB, out var idB));
        Assert.True(NtfsNative.TryGetFileIdentity(fileC, out var idC));
        Assert.Equal(idA.FileIndex, idB.FileIndex);
        Assert.Equal(idA.FileIndex, idC.FileIndex);
        Assert.Equal(3u, idA.NumberOfLinks);

        // Verify content integrity
        Assert.Equal(sharedHash, Hasher.Hash(File.ReadAllBytes(fileA)).ToString());
        Assert.Equal(sharedHash, Hasher.Hash(File.ReadAllBytes(fileB)).ToString());
        Assert.Equal(sharedHash, Hasher.Hash(File.ReadAllBytes(fileC)).ToString());

        // Verify .ini and Saved files were NEVER hardlinked
        Assert.True(NtfsNative.TryGetFileIdentity(ini1, out var idIni1));
        Assert.True(NtfsNative.TryGetFileIdentity(ini2, out var idIni2));
        Assert.NotEqual(idIni1.FileIndex, idIni2.FileIndex);

        Assert.True(NtfsNative.TryGetFileIdentity(save1, out var idSave1));
        Assert.True(NtfsNative.TryGetFileIdentity(save2, out var idSave2));
        Assert.NotEqual(idSave1.FileIndex, idSave2.FileIndex);

        // Verify idempotency: second scan detects 0 new duplicates and 2 already hardlinked files
        var scan2 = await dedup.ScanAsync(_tempDir);
        Assert.Empty(scan2.Groups);
        Assert.Equal(2, scan2.AlreadyHardlinkedFiles);
    }
}
