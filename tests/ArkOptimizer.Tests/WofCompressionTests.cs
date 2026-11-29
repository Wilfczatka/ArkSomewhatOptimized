using System.Text;
using ArkOptimizer.Core.Models;
using ArkOptimizer.Core.Native;
using ArkOptimizer.Core.Services;
using Blake3;

namespace ArkOptimizer.Tests;

public sealed class WofCompressionTests : IDisposable
{
    private readonly string _tempDir;

    public WofCompressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ArkOpt_WofTest_{Guid.NewGuid():N}");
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
        catch { /* best effort cleanup */ }
    }

    [Theory]
    [InlineData(WofAlgorithm.Lzx)]
    [InlineData(WofAlgorithm.Xpress16K)]
    public void CompressAndDecompress_ReducesPhysicalSize_AndPreservesExactBytes(WofAlgorithm algorithm)
    {
        Assert.True(NtfsNative.IsNtfsVolume(_tempDir), "Test volume must be NTFS.");

        var filePath = Path.Combine(_tempDir, $"asset_{algorithm}.uasset");
        var payload = CreateCompressiblePayload(1_500_000);
        File.WriteAllBytes(filePath, payload);
        var originalHash = Hasher.Hash(payload).ToString();

        // Also verify ReadOnly attribute is preserved safely
        File.SetAttributes(filePath, FileAttributes.ReadOnly);

        long beforePhysical = NtfsNative.GetCompressedFileSize(filePath);
        Assert.True(beforePhysical >= payload.Length);

        var compressRes = WofNative.CompressFile(filePath, algorithm);
        Assert.True(compressRes.Status == WofStatus.Compressed, $"Expected Compressed, got {compressRes.Status} (ErrorCode=0x{compressRes.ErrorCode:X8} / {compressRes.ErrorCode})");

        // Verify ReadOnly attribute was restored
        Assert.True((File.GetAttributes(filePath) & FileAttributes.ReadOnly) != 0);

        // Verify WOF detection & physical size reduction
        Assert.True(WofNative.TryGetWofAlgorithm(filePath, out var detected));
        Assert.Equal(algorithm, detected);

        long afterPhysical = NtfsNative.GetCompressedFileSize(filePath);
        Assert.True(afterPhysical < beforePhysical / 2, $"Expected >50% reduction, before={beforePhysical}, after={afterPhysical}");

        // Verify byte-for-byte integrity through transparent Windows decompression
        var readBackHash = Hasher.Hash(File.ReadAllBytes(filePath)).ToString();
        Assert.Equal(originalHash, readBackHash);

        // Verify re-compressing with same algorithm skips cleanly
        var secondPass = WofNative.CompressFile(filePath, algorithm, skipIfSameAlgorithm: true);
        Assert.Equal(WofStatus.AlreadyInTargetState, secondPass.Status);

        // Verify Decompress restores uncompressed state
        var decompressRes = WofNative.DecompressFile(filePath);
        Assert.Equal(WofStatus.Decompressed, decompressRes.Status);
        Assert.False(WofNative.TryGetWofAlgorithm(filePath, out _));

        long restoredPhysical = NtfsNative.GetCompressedFileSize(filePath);
        Assert.True(restoredPhysical >= payload.Length);
        Assert.Equal(originalHash, Hasher.Hash(File.ReadAllBytes(filePath)).ToString());
    }

    [Fact]
    public async Task CompressionService_SkipsIncompressibleExtensions_AndParallelCompresses()
    {
        var asset1 = Path.Combine(_tempDir, "Map1.umap");
        var asset2 = Path.Combine(_tempDir, "Map2.uasset");
        var movieMp4 = Path.Combine(_tempDir, "Intro.mp4");
        var movieWmv = Path.Combine(_tempDir, "Title.wmv");
        var tiny = Path.Combine(_tempDir, "Tiny.txt");

        File.WriteAllBytes(asset1, CreateCompressiblePayload(600_000));
        File.WriteAllBytes(asset2, CreateCompressiblePayload(600_000));
        File.WriteAllBytes(movieMp4, CreateCompressiblePayload(200_000));
        File.WriteAllBytes(movieWmv, CreateCompressiblePayload(200_000));
        File.WriteAllText(tiny, "small");

        var svc = new NtfsCompressionService();
        var res = await svc.CompressAsync(_tempDir, new CompressionOptions
        {
            Algorithm = WofAlgorithm.Xpress16K,
            MaxThreads = 2,
            SkipIncompressibleExtensions = true
        });

        Assert.Equal(2, res.FilesCompressed);
        Assert.Equal(3, res.SkippedIncompressibleOrSmall);
        Assert.True(res.BytesSaved > 500_000);
        Assert.True(WofNative.TryGetWofAlgorithm(asset1, out _));
        Assert.True(WofNative.TryGetWofAlgorithm(asset2, out _));
        Assert.False(WofNative.TryGetWofAlgorithm(movieMp4, out _));
        Assert.False(WofNative.TryGetWofAlgorithm(movieWmv, out _));
    }

    private static byte[] CreateCompressiblePayload(int size)
    {
        var chunk = Encoding.UTF8.GetBytes("UnrealEngine4_ARK_Survival_Evolved_Asset_Data_Block_0123456789_");
        var data = new byte[size];
        for (int i = 0; i < size; i++)
            data[i] = (byte)(chunk[i % chunk.Length] ^ ((i / 4096) & 0x0F));
        return data;
    }
}
