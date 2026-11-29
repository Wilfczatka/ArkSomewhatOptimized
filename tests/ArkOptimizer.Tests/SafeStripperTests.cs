using ArkOptimizer.Core.Models;
using ArkOptimizer.Core.Services;

namespace ArkOptimizer.Tests;

public sealed class SafeStripperTests : IDisposable
{
    private readonly string _tempDir;

    public SafeStripperTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ArkOpt_StripTest_{Guid.NewGuid():N}");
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
    public async Task AnalyzerAndStripper_ProtectsEnglishAndActiveSave_AndKeepsNewestBackup()
    {
        // Build mock ARK directory tree
        CreateFile("ShooterGame/SeekFreeContent/Maps/TheIslandSubMaps/Island.umap", 50_000);
        CreateFile("ShooterGame/SeekFreeContent/Maps/TheIslandSubMaps/Island.umap.SM4", 45_000);
        CreateFile("ShooterGame/SeekFreeContent/Maps/Ragnarok/Rag.umap", 120_000);
        CreateFile("Engine/Content/Localization/ICU/icudt53l/coll/pl.res", 25_000);
        CreateFile("Engine/Content/Localization/Engine/en/Engine.locres", 15_000);
        CreateFile("ShooterGame/Content/Localization/Game/en/ShooterGame.locres", 10_000);
        CreateFile("ShooterGame/Content/Localization/Game/en/ShooterGame.archive", 15_000);
        CreateFile("ShooterGame/Content/Localization/Game/ShooterGame.manifest", 12_000);
        CreateFile("ShooterGame/Content/Localization/Game/ContentLocalizationInfo.txt", 14_000);
        CreateFile("ShooterGame/Content/Localization/Game/pl/ShooterGame.locres", 10_000);
        CreateFile("ShooterGame/Content/Localization/Game/de/ShooterGame.locres", 10_000);
        CreateFile("ShooterGame/Content/Localization/Game/ru/ShooterGame.locres", 10_000);
        CreateFile("ShooterGame/Content/Movies/Intro.mp4", 40_000);
        CreateFile("ShooterGame/Content/Movies/ARKTitle.wmv", 55_000);
        CreateFile("ShooterGame/Binaries/Win64/ShooterGame.exe", 90_000);
        CreateFile("ShooterGame/Binaries/Win64/ShooterGameServer.exe", 70_000);
        CreateFile("ShooterGame/Binaries/Win64/ShooterGame.pdb", 110_000);
        CreateFile("ShooterGame/Binaries/Win64/BattlEye/BEService_x64.exe", 20_000);
        CreateFile("ShooterGame/Saved/SavedArksLocal/TheIsland.ark", 80_000);
        CreateFile("ShooterGame/Saved/SavedArksLocal/LocalPlayer.arkprofile", 8_000);
        var oldSnap = CreateFile("ShooterGame/Saved/SavedArksLocal/TheIsland_01.11.2026_10.00.00.ark", 30_000);
        var newestBak = CreateFile("ShooterGame/Saved/SavedArksLocal/TheIsland_AntiCorruptionBackup.bak", 35_000);
        File.SetLastWriteTimeUtc(oldSnap, DateTime.UtcNow.AddDays(-5));
        File.SetLastWriteTimeUtc(newestBak, DateTime.UtcNow.AddMinutes(-10));
        CreateFile("ShooterGame/Saved/Logs/ShooterGame.log", 12_000);

        var analyzer = new ArkAnalyzer();
        var report = await analyzer.AnalyzeAsync(_tempDir);

        // Verify Maps detection + base map warning
        Assert.Equal(2, report.Maps.Count);
        var island = report.Maps.Single(m => m.MapName == "TheIslandSubMaps");
        var rag = report.Maps.Single(m => m.MapName == "Ragnarok");
        Assert.True(island.IsBaseMapWarning);
        Assert.False(rag.IsBaseMapWarning);

        // Verify Localizations detection + protections (ICU\icudt53l MUST NEVER be listed!)
        Assert.Equal(4, report.Languages.Count);
        Assert.DoesNotContain(report.Languages, l => l.LanguageCode.StartsWith("icudt", StringComparison.OrdinalIgnoreCase));
        var en = report.Languages.Single(l => l.LanguageCode == "en");
        var pl = report.Languages.Single(l => l.LanguageCode == "pl");
        var de = report.Languages.Single(l => l.LanguageCode == "de");
        Assert.True(en.IsProtected);
        Assert.True(en.KeepSelected);
        Assert.True(pl.KeepSelected);
        Assert.False(de.KeepSelected);

        // Verify active .ark and .arkprofile are NEVER listed as backup candidates
        Assert.Equal(2, report.SaveBackups.Count);
        Assert.DoesNotContain(report.SaveBackups, b => b.RelativePath.EndsWith("TheIsland.ark", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(report.SaveBackups, b => b.RelativePath.EndsWith(".arkprofile", StringComparison.OrdinalIgnoreCase));

        // Verify newest backup is flagged
        var newestCandidate = report.SaveBackups.Single(b => b.FullPath.Equals(newestBak, StringComparison.OrdinalIgnoreCase));
        var oldCandidate = report.SaveBackups.Single(b => b.FullPath.Equals(oldSnap, StringComparison.OrdinalIgnoreCase));
        Assert.True(newestCandidate.IsNewestBackupInGroup);
        Assert.False(oldCandidate.IsNewestBackupInGroup);

        // Verify SM4, Movies (.mp4 + .wmv), Singleplayer Bloat, and Compression Estimate
        Assert.Single(report.Sm4Shaders);
        Assert.Equal(2, report.Movies.Count);
        Assert.Contains(report.Movies, m => m.RelativePath.EndsWith(".wmv", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(6, report.SingleplayerBloat.Count);
        Assert.DoesNotContain(report.SingleplayerBloat, b => b.RelativePath.EndsWith("ShooterGame.exe", StringComparison.OrdinalIgnoreCase));
        Assert.True(report.UncompressedCompressibleBytes > 400_000);
        var (minLzx, maxLzx) = report.EstimateAdditionalCompressionSavings(ArkOptimizer.Core.Native.WofAlgorithm.Lzx);
        Assert.True(minLzx > 0 && maxLzx > minLzx);

        // Execute Safe Stripping (permanent delete so we don't pollute the real Recycle Bin during tests)
        var plan = new SafeStripPlan
        {
            UseRecycleBinForSmallFiles = false,
            MapsToRemove = [rag],
            LanguagesToRemove = [en, de], // Even if someone passed 'en', service MUST refuse to delete protected language!
            FilesToRemove = [oldCandidate, .. report.Sm4Shaders, .. report.SingleplayerBloat, .. report.LogsAndCrashes]
        };

        var stripper = new SafeStripperService();
        var result = await stripper.ExecuteAsync(plan);

        Assert.Equal(0, result.FailedCount);
        Assert.True(result.BytesFreed > 400_000);

        // Verify expected deletions
        Assert.False(Directory.Exists(Path.Combine(_tempDir, "ShooterGame", "SeekFreeContent", "Maps", "Ragnarok")));
        Assert.False(File.Exists(Path.Combine(_tempDir, "ShooterGame", "SeekFreeContent", "Maps", "TheIslandSubMaps", "Island.umap.SM4")));
        Assert.False(File.Exists(Path.Combine(_tempDir, "ShooterGame", "Binaries", "Win64", "ShooterGame.pdb")));
        Assert.False(File.Exists(Path.Combine(_tempDir, "ShooterGame", "Binaries", "Win64", "ShooterGameServer.exe")));
        Assert.False(Directory.Exists(Path.Combine(_tempDir, "ShooterGame", "Binaries", "Win64", "BattlEye")));
        Assert.False(File.Exists(Path.Combine(_tempDir, "ShooterGame", "Content", "Localization", "Game", "en", "ShooterGame.archive")));
        Assert.False(Directory.Exists(Path.Combine(_tempDir, "ShooterGame", "Content", "Localization", "Game", "de")));
        Assert.False(File.Exists(oldSnap));
        Assert.False(File.Exists(Path.Combine(_tempDir, "ShooterGame", "Saved", "Logs", "ShooterGame.log")));

        // Verify protected / unselected files survived completely intact
        Assert.True(File.Exists(Path.Combine(_tempDir, "ShooterGame", "Binaries", "Win64", "ShooterGame.exe")));
        Assert.True(File.Exists(Path.Combine(_tempDir, "ShooterGame", "Content", "Localization", "Game", "en", "ShooterGame.locres")));
        Assert.True(File.Exists(Path.Combine(_tempDir, "ShooterGame", "Content", "Localization", "Game", "pl", "ShooterGame.locres")));
        Assert.True(File.Exists(Path.Combine(_tempDir, "ShooterGame", "Saved", "SavedArksLocal", "TheIsland.ark")));
        Assert.True(File.Exists(newestBak));
        Assert.True(File.Exists(Path.Combine(_tempDir, "ShooterGame", "SeekFreeContent", "Maps", "TheIslandSubMaps", "Island.umap")));
    }

    private string CreateFile(string relativePath, int size)
    {
        var full = Path.Combine(_tempDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, new byte[size]);
        return full;
    }
}
