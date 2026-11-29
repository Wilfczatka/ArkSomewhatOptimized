using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using ArkOptimizer.Core.Models;
using ArkOptimizer.Core.Native;

namespace ArkOptimizer.Core.Services;

public sealed partial class ArkAnalyzer
{
    private static readonly Dictionary<string, string> KnownMapNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["TheIslandSubMaps"] = "The Island (Base Map)",
        ["TheIsland"] = "The Island (Base Map)",
        ["ScorchedEarth"] = "Scorched Earth",
        ["Aberration"] = "Aberration",
        ["Extinction"] = "Extinction",
        ["Genesis"] = "Genesis: Part 1",
        ["Gen2"] = "Genesis: Part 2",
        ["TheCenter"] = "The Center",
        ["Ragnarok"] = "Ragnarok",
        ["Valguero"] = "Valguero",
        ["CrystalIsles"] = "Crystal Isles",
        ["LostIsland"] = "Lost Island",
        ["Fjordur"] = "Fjordur",
        ["PGARK"] = "Procedurally Generated ARKs (PGARK)",
        ["PGARKs"] = "Procedurally Generated ARKs"
    };

    private static readonly Dictionary<string, string> KnownLanguageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = "English (Required Fallback)",
        ["pl"] = "Polish (Polski)",
        ["de"] = "German (Deutsch)",
        ["fr"] = "French (Français)",
        ["es"] = "Spanish (Español)",
        ["it"] = "Italian (Italiano)",
        ["pt-BR"] = "Portuguese (Brazil)",
        ["ru"] = "Russian (Русский)",
        ["uk"] = "Ukrainian (Українська)",
        ["zh"] = "Chinese",
        ["zh-Hans-CN"] = "Chinese (Simplified)",
        ["zh-Hant-TW"] = "Chinese (Traditional)",
        ["ja"] = "Japanese (日本語)",
        ["ko"] = "Korean (한국어)",
        ["cs"] = "Czech (Čeština)",
        ["da"] = "Danish (Dansk)",
        ["fi"] = "Finnish (Suomi)",
        ["hu"] = "Hungarian (Magyar)",
        ["nl"] = "Dutch (Nederlands)",
        ["sv"] = "Swedish (Svenska)",
        ["th"] = "Thai (ไทย)",
        ["tr"] = "Turkish (Türkçe)",
        ["ka"] = "Georgian"
    };

    public async Task<ArkAnalysisReport> AnalyzeAsync(
        string arkRootPath,
        IProgress<OptimizationProgress>? progress = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() => AnalyzeCore(arkRootPath, progress, ct), ct);
    }

    private ArkAnalysisReport AnalyzeCore(
        string arkRootPath,
        IProgress<OptimizationProgress>? progress,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var fullRoot = Path.GetFullPath(arkRootPath);

        var report = new ArkAnalysisReport
        {
            ArkRootPath = fullRoot,
            IsNtfs = NtfsNative.IsNtfsVolume(fullRoot),
            IsArkRunning = SteamDetector.IsArkRunning()
        };

        if (!Directory.Exists(fullRoot))
            throw new DirectoryNotFoundException($"ARK directory not found: {fullRoot}");

        var seenInodes = new HashSet<FileKey>();
        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        int processed = 0;
        long lastReportTick = Environment.TickCount64;

        foreach (var filePath in Directory.EnumerateFiles(fullRoot, "*", enumOptions))
        {
            ct.ThrowIfCancellationRequested();
            processed++;

            if (NtfsNative.TryGetFileIdentity(filePath, out var id))
            {
                report.TotalFileEntries++;
                report.TotalLogicalBytes += id.LogicalSize;

                if (seenInodes.Add(id.Key))
                {
                    report.UniquePhysicalFiles++;
                    long physical = NtfsNative.GetCompressedFileSize(filePath);
                    report.TotalPhysicalBytes += physical;

                    if (WofNative.TryGetWofAlgorithm(filePath, out _))
                    {
                        report.WofCompressedUniqueFiles++;
                        if (id.LogicalSize > physical)
                            report.CompressionBytesSaved += (id.LogicalSize - physical);
                    }
                    else if (id.LogicalSize >= 4096)
                    {
                        var ext = Path.GetExtension(filePath);
                        if (string.IsNullOrEmpty(ext) || !NtfsCompressionService.IncompressibleExtensions.Contains(ext))
                            report.UncompressedCompressibleBytes += physical;
                    }
                }
                else
                {
                    report.HardlinkedExtraEntries++;
                    report.HardlinkBytesSaved += id.LogicalSize;
                }
            }

            long now = Environment.TickCount64;
            if (progress != null && now - lastReportTick >= 150)
            {
                lastReportTick = now;
                progress.Report(new OptimizationProgress
                {
                    Stage = "Analyzing ARK folder...",
                    CurrentItem = Path.GetRelativePath(fullRoot, filePath),
                    ProcessedCount = processed,
                    TotalCount = 0,
                    BytesSavedSoFar = report.TotalBytesAlreadySaved
                });
            }
        }

        // Scan Safe Stripping candidates
        progress?.Report(new OptimizationProgress { Stage = "Scanning maps, SM4 shaders, movies, binaries & backups..." });

        ScanMaps(fullRoot, report, ct);
        ScanSm4Shaders(fullRoot, report, ct);
        ScanSingleplayerBloat(fullRoot, report, ct);
        ScanLocalizations(fullRoot, report, ct);
        ScanMovies(fullRoot, report, ct);
        ScanSaveBackups(fullRoot, report, ct);
        ScanLogsAndCrashes(fullRoot, report, ct);

        sw.Stop();
        report.ScanDuration = sw.Elapsed;

        progress?.Report(new OptimizationProgress
        {
            Stage = "Analysis complete",
            ProcessedCount = processed,
            TotalCount = processed,
            BytesSavedSoFar = report.TotalBytesAlreadySaved
        });

        return report;
    }

    private static void ScanMaps(string arkRoot, ArkAnalysisReport report, CancellationToken ct)
    {
        var mapBuckets = new Dictionary<string, MapStripCandidate>(StringComparer.OrdinalIgnoreCase);

        string[] mapRoots =
        [
            Path.Combine(arkRoot, "ShooterGame", "SeekFreeContent", "Maps"),
            Path.Combine(arkRoot, "ShooterGame", "Content", "Maps"),
            Path.Combine(arkRoot, "ShooterGame", "SeekFreeContent", "Mods")
        ];

        foreach (var root in mapRoots)
        {
            if (!Directory.Exists(root))
                continue;

            bool isModsDir = root.EndsWith("Mods", StringComparison.OrdinalIgnoreCase);

            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                ct.ThrowIfCancellationRequested();
                var dirName = Path.GetFileName(dir);
                if (string.IsNullOrWhiteSpace(dirName))
                    continue;

                // Normalize map grouping key (e.g. "TheIslandSubMaps" & "TheIsland" group nicely or stay clear)
                string groupKey = isModsDir ? $"Mod:{dirName}" : dirName;

                if (!mapBuckets.TryGetValue(groupKey, out var candidate))
                {
                    bool isBaseWarning = dirName.Equals("TheIsland", StringComparison.OrdinalIgnoreCase)
                        || dirName.Equals("TheIslandSubMaps", StringComparison.OrdinalIgnoreCase);

                    string display = isModsDir
                        ? $"SeekFree Mod / DLC ({dirName})"
                        : KnownMapNames.TryGetValue(dirName, out var friendly) ? friendly : dirName;

                    candidate = new MapStripCandidate
                    {
                        MapName = groupKey,
                        DisplayName = display,
                        DirectoryPaths = [],
                        IsBaseMapWarning = isBaseWarning,
                        WarningNote = isBaseWarning
                            ? "Base map — other maps may depend on shared assets here. Keep unless you are sure."
                            : null,
                        IsSelected = false
                    };
                    mapBuckets[groupKey] = candidate;
                }

                candidate.DirectoryPaths.Add(dir);
                var (logical, physical, count) = MeasureDirectory(dir, ct);
                candidate.TotalLogicalBytes += logical;
                candidate.TotalPhysicalBytes += physical;
                candidate.FileCount += count;
            }
        }

        report.Maps.AddRange(mapBuckets.Values
            .Where(m => m.FileCount > 0)
            .OrderByDescending(m => m.TotalPhysicalBytes));
    }

    private static void ScanLocalizations(string arkRoot, ArkAnalysisReport report, CancellationToken ct)
    {
        var langBuckets = new Dictionary<string, LanguageCandidate>(StringComparer.OrdinalIgnoreCase);

        var locParents = new List<string>
        {
            Path.Combine(arkRoot, "ShooterGame", "Content", "Localization", "Game")
        };

        var engineLocRoot = Path.Combine(arkRoot, "Engine", "Content", "Localization");
        if (Directory.Exists(engineLocRoot))
        {
            foreach (var sub in Directory.EnumerateDirectories(engineLocRoot))
            {
                var subName = Path.GetFileName(sub);
                // NEVER scan Engine\Content\Localization\ICU (contains critical UE4 icudt53l runtime data!)
                if (subName.Equals("ICU", StringComparison.OrdinalIgnoreCase))
                    continue;
                locParents.Add(sub);
            }
        }

        foreach (var parent in locParents)
        {
            if (!Directory.Exists(parent))
                continue;

            foreach (var langDir in Directory.EnumerateDirectories(parent))
            {
                ct.ThrowIfCancellationRequested();
                var code = Path.GetFileName(langDir);
                if (string.IsNullOrWhiteSpace(code))
                    continue;

                // Extra safety guard: never treat ICU data folders (e.g. icudt53l) as removable languages
                if (code.StartsWith("icudt", StringComparison.OrdinalIgnoreCase)
                    || code.Equals("ICU", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!langBuckets.TryGetValue(code, out var candidate))
                {
                    bool isEnglish = code.Equals("en", StringComparison.OrdinalIgnoreCase)
                        || code.StartsWith("en-", StringComparison.OrdinalIgnoreCase);
                    bool isPolish = code.Equals("pl", StringComparison.OrdinalIgnoreCase)
                        || code.StartsWith("pl-", StringComparison.OrdinalIgnoreCase);

                    string display = KnownLanguageNames.TryGetValue(code, out var friendly)
                        ? $"{friendly} [{code}]"
                        : GetCultureDisplayName(code);

                    candidate = new LanguageCandidate
                    {
                        LanguageCode = code,
                        DisplayName = display,
                        DirectoryPaths = [],
                        IsProtected = isEnglish,
                        KeepSelected = isEnglish || isPolish
                    };
                    langBuckets[code] = candidate;
                }

                candidate.DirectoryPaths.Add(langDir);
                var (logical, physical, count) = MeasureDirectory(langDir, ct);
                candidate.TotalLogicalBytes += logical;
                candidate.TotalPhysicalBytes += physical;
                candidate.FileCount += count;
            }
        }

        report.Languages.AddRange(langBuckets.Values
            .Where(l => l.FileCount > 0)
            .OrderByDescending(l => l.IsProtected)
            .ThenByDescending(l => l.KeepSelected)
            .ThenByDescending(l => l.TotalPhysicalBytes));
    }

    private static void ScanSm4Shaders(string arkRoot, ArkAnalysisReport report, CancellationToken ct)
    {
        var shooterDir = Path.Combine(arkRoot, "ShooterGame");
        if (!Directory.Exists(shooterDir))
            return;

        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (var file in Directory.EnumerateFiles(shooterDir, "*.sm4", opts))
        {
            ct.ThrowIfCancellationRequested();
            var fi = new FileInfo(file);
            if (!fi.Exists)
                continue;

            report.Sm4Shaders.Add(new FileStripCandidate
            {
                FullPath = file,
                RelativePath = Path.GetRelativePath(arkRoot, file),
                Category = StripCategory.Sm4Shader,
                LogicalBytes = fi.Length,
                PhysicalBytes = NtfsNative.GetCompressedFileSize(file),
                LastWriteUtc = fi.LastWriteTimeUtc,
                IsSelected = true
            });
        }

        report.Sm4Shaders.Sort((a, b) => b.PhysicalBytes.CompareTo(a.PhysicalBytes));
    }

    private static void ScanSingleplayerBloat(string arkRoot, ArkAnalysisReport report, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };

        void TryAdd(string filePath)
        {
            if (!seen.Add(filePath) || !File.Exists(filePath))
                return;

            var fi = new FileInfo(filePath);
            report.SingleplayerBloat.Add(new FileStripCandidate
            {
                FullPath = filePath,
                RelativePath = Path.GetRelativePath(arkRoot, filePath),
                Category = StripCategory.SingleplayerBloat,
                LogicalBytes = fi.Length,
                PhysicalBytes = NtfsNative.GetCompressedFileSize(filePath),
                LastWriteUtc = fi.LastWriteTimeUtc,
                IsSelected = true
            });
        }

        // 1. Debug symbols (*.pdb) under ShooterGame\Binaries
        var binariesDir = Path.Combine(arkRoot, "ShooterGame", "Binaries");
        if (Directory.Exists(binariesDir))
        {
            foreach (var pdb in Directory.EnumerateFiles(binariesDir, "*.pdb", opts))
            {
                ct.ThrowIfCancellationRequested();
                TryAdd(pdb);
            }

            // 2. Dedicated server, BattlEye launcher & EGS launcher
            var win64Dir = Path.Combine(binariesDir, "Win64");
            if (Directory.Exists(win64Dir))
            {
                TryAdd(Path.Combine(win64Dir, "ShooterGameServer.exe"));
                TryAdd(Path.Combine(win64Dir, "ShooterGame_BE.exe"));
                TryAdd(Path.Combine(win64Dir, "ArkEGSLauncher.exe"));

                var battlEyeDir = Path.Combine(win64Dir, "BattlEye");
                if (Directory.Exists(battlEyeDir))
                {
                    foreach (var beFile in Directory.EnumerateFiles(battlEyeDir, "*", opts))
                    {
                        ct.ThrowIfCancellationRequested();
                        TryAdd(beFile);
                    }
                }
            }
        }

        // 3. Unused UE4 localization source files (.archive, .manifest, LocalizationInfo.txt)
        // Runtime only reads compiled .locres and font .uassets.
        var locGameDir = Path.Combine(arkRoot, "ShooterGame", "Content", "Localization", "Game");
        if (Directory.Exists(locGameDir))
        {
            foreach (var file in Directory.EnumerateFiles(locGameDir, "*", opts))
            {
                ct.ThrowIfCancellationRequested();
                var ext = Path.GetExtension(file);
                var name = Path.GetFileName(file);
                if (ext.Equals(".archive", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".manifest", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("ContentLocalizationInfo.txt", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("SourceLocalizationInfo.txt", StringComparison.OrdinalIgnoreCase))
                {
                    TryAdd(file);
                }
            }
        }

        report.SingleplayerBloat.Sort((a, b) => b.PhysicalBytes.CompareTo(a.PhysicalBytes));
    }

    private static void ScanMovies(string arkRoot, ArkAnalysisReport report, CancellationToken ct)
    {
        var moviesDir = Path.Combine(arkRoot, "ShooterGame", "Content", "Movies");
        if (!Directory.Exists(moviesDir))
            return;

        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (var file in Directory.EnumerateFiles(moviesDir, "*", opts))
        {
            ct.ThrowIfCancellationRequested();
            var ext = Path.GetExtension(file);
            if (!ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".wmv", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".bik", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".bk2", StringComparison.OrdinalIgnoreCase))
                continue;

            var fi = new FileInfo(file);
            if (!fi.Exists)
                continue;

            report.Movies.Add(new FileStripCandidate
            {
                FullPath = file,
                RelativePath = Path.GetRelativePath(arkRoot, file),
                Category = StripCategory.Movie,
                LogicalBytes = fi.Length,
                PhysicalBytes = NtfsNative.GetCompressedFileSize(file),
                LastWriteUtc = fi.LastWriteTimeUtc,
                IsSelected = false
            });
        }

        report.Movies.Sort((a, b) => b.PhysicalBytes.CompareTo(a.PhysicalBytes));
    }

    private static void ScanSaveBackups(string arkRoot, ArkAnalysisReport report, CancellationToken ct)
    {
        var savedDir = Path.Combine(arkRoot, "ShooterGame", "Saved");
        if (!Directory.Exists(savedDir))
            return;

        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        var backupCandidates = new List<FileStripCandidate>();

        foreach (var file in Directory.EnumerateFiles(savedDir, "*", opts))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file);
            var ext = Path.GetExtension(file);

            // Never touch active save files, profiles, tribes, or ini configs
            bool isBakExt = ext.Equals(".bak", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".profilebak", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".tribebak", StringComparison.OrdinalIgnoreCase);

            bool isDatedArkSnapshot = ext.Equals(".ark", StringComparison.OrdinalIgnoreCase)
                && DatedArkSnapshotRegex().IsMatch(name);

            if (!isBakExt && !isDatedArkSnapshot)
                continue;

            var fi = new FileInfo(file);
            if (!fi.Exists)
                continue;

            var folderKey = Path.GetDirectoryName(file) ?? savedDir;
            backupCandidates.Add(new FileStripCandidate
            {
                FullPath = file,
                RelativePath = Path.GetRelativePath(arkRoot, file),
                Category = StripCategory.SaveBackup,
                LogicalBytes = fi.Length,
                PhysicalBytes = NtfsNative.GetCompressedFileSize(file),
                LastWriteUtc = fi.LastWriteTimeUtc,
                GroupKey = folderKey,
                IsSelected = true
            });
        }

        // Mark newest 1 backup per save directory as protected when "Keep newest 1 backup" is active
        foreach (var group in backupCandidates.GroupBy(b => b.GroupKey ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            var newest = group.OrderByDescending(x => x.LastWriteUtc).FirstOrDefault();
            if (newest != null)
                newest.IsNewestBackupInGroup = true;
        }

        report.SaveBackups.AddRange(backupCandidates.OrderByDescending(b => b.PhysicalBytes));
    }

    private static void ScanLogsAndCrashes(string arkRoot, ArkAnalysisReport report, CancellationToken ct)
    {
        var savedDir = Path.Combine(arkRoot, "ShooterGame", "Saved");
        if (!Directory.Exists(savedDir))
            return;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };

        string[] junkDirs =
        [
            Path.Combine(savedDir, "Logs"),
            Path.Combine(savedDir, "Crashes")
        ];

        foreach (var dir in junkDirs)
        {
            if (!Directory.Exists(dir))
                continue;

            foreach (var file in Directory.EnumerateFiles(dir, "*", opts))
            {
                ct.ThrowIfCancellationRequested();
                if (!seen.Add(file))
                    continue;

                var fi = new FileInfo(file);
                if (!fi.Exists)
                    continue;

                report.LogsAndCrashes.Add(new FileStripCandidate
                {
                    FullPath = file,
                    RelativePath = Path.GetRelativePath(arkRoot, file),
                    Category = StripCategory.LogsAndCrashes,
                    LogicalBytes = fi.Length,
                    PhysicalBytes = NtfsNative.GetCompressedFileSize(file),
                    LastWriteUtc = fi.LastWriteTimeUtc,
                    IsSelected = true
                });
            }
        }

        // Also catch stray .dmp crash dumps anywhere directly under Saved
        foreach (var dmp in Directory.EnumerateFiles(savedDir, "*.dmp", opts))
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(dmp))
                continue;

            var fi = new FileInfo(dmp);
            if (!fi.Exists)
                continue;

            report.LogsAndCrashes.Add(new FileStripCandidate
            {
                FullPath = dmp,
                RelativePath = Path.GetRelativePath(arkRoot, dmp),
                Category = StripCategory.LogsAndCrashes,
                LogicalBytes = fi.Length,
                PhysicalBytes = NtfsNative.GetCompressedFileSize(dmp),
                LastWriteUtc = fi.LastWriteTimeUtc,
                IsSelected = true
            });
        }

        report.LogsAndCrashes.Sort((a, b) => b.PhysicalBytes.CompareTo(a.PhysicalBytes));
    }

    private static (long Logical, long Physical, int Count) MeasureDirectory(string dirPath, CancellationToken ct)
    {
        long logical = 0;
        long physical = 0;
        int count = 0;
        var seenInodes = new HashSet<FileKey>();

        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        foreach (var file in Directory.EnumerateFiles(dirPath, "*", opts))
        {
            ct.ThrowIfCancellationRequested();
            count++;
            if (NtfsNative.TryGetFileIdentity(file, out var id))
            {
                logical += id.LogicalSize;
                if (seenInodes.Add(id.Key))
                    physical += NtfsNative.GetCompressedFileSize(file);
            }
        }

        return (logical, physical, count);
    }

    private static string GetCultureDisplayName(string code)
    {
        try
        {
            var culture = CultureInfo.GetCultureInfo(code);
            return $"{culture.EnglishName} [{code}]";
        }
        catch
        {
            return code;
        }
    }

    // Matches ARK dated backup snapshots like TheIsland_29.11.2026_21.30.00.ark
    [GeneratedRegex(@"^.+_\d{2}\.\d{2}\.\d{4}_\d{2}\.\d{2}\.\d{2}\.ark$", RegexOptions.IgnoreCase)]
    private static partial Regex DatedArkSnapshotRegex();
}
