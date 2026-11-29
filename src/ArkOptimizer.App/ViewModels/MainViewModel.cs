using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using ArkOptimizer.App.Views;
using ArkOptimizer.Core.Models;
using ArkOptimizer.Core.Native;
using ArkOptimizer.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace ArkOptimizer.App.ViewModels;

public sealed record AlgorithmChoice(WofAlgorithm Algorithm, string Title, string Description);

public sealed partial class MainViewModel : ObservableObject
{
    private readonly SteamDetector _steamDetector = new();
    private readonly ArkAnalyzer _analyzer = new();
    private readonly SafeStripperService _stripper = new();
    private readonly DeduplicationService _dedup = new();
    private readonly NtfsCompressionService _compressor = new();
    private readonly ArkLauncherService _launcher = new();

    private CancellationTokenSource? _cts;
    private DeduplicationScanResult? _lastDedupScan;
    private ArkAnalysisReport? _lastAnalysisReport;
    private readonly StringBuilder _logBuilder = new();

    public IReadOnlyList<AlgorithmChoice> AlgorithmChoices { get; } =
    [
        new(WofAlgorithm.Lzx, "LZX — Maximum Compression (40–50% savings)", "Best disk space reduction. Slower one-time compression; seamless on modern CPUs during gameplay."),
        new(WofAlgorithm.Xpress16K, "XPRESS16K — Balanced (30–40% savings)", "Faster compression and lighter CPU decompression — ideal for older CPUs or HDDs."),
        new(WofAlgorithm.Xpress8K, "XPRESS8K — Fast (25–35% savings)", "Very fast compression with low CPU overhead."),
        new(WofAlgorithm.Xpress4K, "XPRESS4K — Fastest (20–30% savings)", "Minimal CPU overhead during loading, smallest space reduction.")
    ];

    public int MaxAvailableThreads => Environment.ProcessorCount;

    // Folder & Status
    [ObservableProperty] private string _arkPath = string.Empty;
    [ObservableProperty] private bool _isValidArkFolder;
    [ObservableProperty] private bool _isNtfsDrive;
    [ObservableProperty] private bool _isArkRunning;
    [ObservableProperty] private bool _isSteamDownloading;
    [ObservableProperty] private bool _canLaunchArk;
    [ObservableProperty] private string _folderStatusText = "Select your ARK: Survival Evolved installation folder";

    // Busy & Progress
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _hasAnalysis;
    [ObservableProperty] private string _currentStage = "Ready — click Analyze to inspect your ARK installation.";
    [ObservableProperty] private string _currentItem = string.Empty;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private bool _isProgressIndeterminate;
    [ObservableProperty] private string _progressStatsText = string.Empty;
    [ObservableProperty] private string _activityLog = string.Empty;

    // Overview KPI Metrics
    [ObservableProperty] private string _logicalSizeText = "—";
    [ObservableProperty] private string _physicalSizeText = "—";
    [ObservableProperty] private string _alreadySavedText = "—";
    [ObservableProperty] private string _alreadySavedDetailText = "Run Analyze to calculate";
    [ObservableProperty] private string _estimatedStripSavingsText = "0 B";
    [ObservableProperty] private string _estimatedCompressionSavingsText = "—";
    [ObservableProperty] private string _estimatedCompressionDetailText = "Run Analyze to estimate WOF savings";
    [ObservableProperty] private string _dedupReclaimableText = "Not scanned";
    [ObservableProperty] private string _dedupSummaryText = "Scan Content & SeekFreeContent to find byte-identical assets across maps/DLCs.";

    // Launch Flags (Singleplayer)
    [ObservableProperty] private bool _flagNoBattlEye = true;
    [ObservableProperty] private bool _flagUseAllCores = true;
    [ObservableProperty] private bool _flagNoManSky = false;
    [ObservableProperty] private bool _flagLowMemory = false;
    [ObservableProperty] private string _customLaunchArgs = string.Empty;
    [ObservableProperty] private string _launchArgsPreview = "-NoBattlEye -USEALLAVAILABLECORES";

    // Pipeline Toggles (Overview)
    [ObservableProperty] private bool _enableSafeStripping = true;
    [ObservableProperty] private bool _enableDeduplication = true;
    [ObservableProperty] private bool _enableNtfsCompression = true;

    // Compression Settings
    [ObservableProperty] private AlgorithmChoice _selectedAlgorithm;
    [ObservableProperty] private int _compressionThreads = Math.Max(1, (int)Math.Ceiling(Environment.ProcessorCount * 0.75));
    [ObservableProperty] private bool _skipAlreadyCompressed = true;
    [ObservableProperty] private bool _skipIncompressibleExtensions = true;

    // Safe Stripping Settings & Category Summaries
    [ObservableProperty] private bool _stripUnusedMaps = true;
    [ObservableProperty] private bool _stripSm4Shaders = true;
    [ObservableProperty] private bool _stripSingleplayerBloat = true;
    [ObservableProperty] private bool _stripUnusedLanguages = true;
    [ObservableProperty] private bool _stripMovies = false;
    [ObservableProperty] private bool _stripOldBackups = true;
    [ObservableProperty] private bool _keepNewestOneBackupPerMap = true;
    [ObservableProperty] private bool _stripLogsAndCrashes = true;
    [ObservableProperty] private bool _useRecycleBinForSmallFiles = true;

    [ObservableProperty] private string _mapsSelectedSizeText = "0 B selected";
    [ObservableProperty] private string _sm4SelectedSizeText = "0 B selected";
    [ObservableProperty] private string _bloatSelectedSizeText = "0 B selected";
    [ObservableProperty] private string _languagesRemoveSizeText = "0 B to remove";
    [ObservableProperty] private string _moviesSelectedSizeText = "0 B selected";
    [ObservableProperty] private string _backupsSelectedSizeText = "0 B selected";
    [ObservableProperty] private string _logsSelectedSizeText = "0 B selected";

    // Collections
    public ObservableCollection<MapItemViewModel> Maps { get; } = [];
    public ObservableCollection<FileItemViewModel> Sm4Shaders { get; } = [];
    public ObservableCollection<FileItemViewModel> SingleplayerBloat { get; } = [];
    public ObservableCollection<LanguageItemViewModel> Languages { get; } = [];
    public ObservableCollection<FileItemViewModel> Movies { get; } = [];
    public ObservableCollection<FileItemViewModel> SaveBackups { get; } = [];
    public ObservableCollection<FileItemViewModel> LogsAndCrashes { get; } = [];
    public ObservableCollection<DuplicateGroupViewModel> DuplicateGroups { get; } = [];

    public MainViewModel()
    {
        _selectedAlgorithm = AlgorithmChoices[0]; // Default LZX
        AppendLog("ARK Optimizer initialized.");
        DetectSteamFolder();
    }

    partial void OnArkPathChanged(string value) => RefreshFolderStatus();

    partial void OnSelectedAlgorithmChanged(AlgorithmChoice value) => RefreshCompressionEstimate();
    partial void OnFlagNoBattlEyeChanged(bool value) => UpdateLaunchArgsPreview();
    partial void OnFlagUseAllCoresChanged(bool value) => UpdateLaunchArgsPreview();
    partial void OnFlagNoManSkyChanged(bool value) => UpdateLaunchArgsPreview();
    partial void OnFlagLowMemoryChanged(bool value) => UpdateLaunchArgsPreview();
    partial void OnCustomLaunchArgsChanged(string value) => UpdateLaunchArgsPreview();

    partial void OnStripUnusedMapsChanged(bool value) => RecalculateStripEstimates();
    partial void OnStripSm4ShadersChanged(bool value) => RecalculateStripEstimates();
    partial void OnStripSingleplayerBloatChanged(bool value) => RecalculateStripEstimates();
    partial void OnStripUnusedLanguagesChanged(bool value) => RecalculateStripEstimates();
    partial void OnStripMoviesChanged(bool value) => RecalculateStripEstimates();
    partial void OnStripOldBackupsChanged(bool value) => RecalculateStripEstimates();
    partial void OnStripLogsAndCrashesChanged(bool value) => RecalculateStripEstimates();

    private void UpdateLaunchArgsPreview()
    {
        var args = new List<string>();
        if (FlagNoBattlEye) args.Add("-NoBattlEye");
        if (FlagUseAllCores) args.Add("-USEALLAVAILABLECORES");
        if (FlagNoManSky) args.Add("-nomansky");
        if (FlagLowMemory) args.Add("-lowmemory");
        if (!string.IsNullOrWhiteSpace(CustomLaunchArgs)) args.Add(CustomLaunchArgs.Trim());
        LaunchArgsPreview = string.Join(" ", args);
    }

    private void RefreshCompressionEstimate()
    {
        if (_lastAnalysisReport == null || SelectedAlgorithm == null)
            return;

        if (_lastAnalysisReport.UncompressedCompressibleBytes < 1024 * 1024)
        {
            EstimatedCompressionSavingsText = "~0 B";
            EstimatedCompressionDetailText = "Almost all compressible assets are already WOF-compressed.";
            return;
        }

        var (minSave, maxSave) = _lastAnalysisReport.EstimateAdditionalCompressionSavings(SelectedAlgorithm.Algorithm);
        EstimatedCompressionSavingsText = $"~{ByteFormatter.Format(minSave)} – {ByteFormatter.Format(maxSave)}";
        EstimatedCompressionDetailText =
            $"Est. with {SelectedAlgorithm.Algorithm} on {ByteFormatter.Format(_lastAnalysisReport.UncompressedCompressibleBytes)} uncompressed assets";
    }

    partial void OnKeepNewestOneBackupPerMapChanged(bool value)
    {
        ApplyNewestBackupRule();
        RecalculateStripEstimates();
    }

    private void RefreshFolderStatus()
    {
        IsValidArkFolder = SteamDetector.IsValidArkDirectory(ArkPath);
        IsNtfsDrive = !string.IsNullOrWhiteSpace(ArkPath) && Directory.Exists(ArkPath) && NtfsNative.IsNtfsVolume(ArkPath);
        IsArkRunning = SteamDetector.IsArkRunning();
        IsSteamDownloading = IsValidArkFolder && SteamDetector.IsArkCurrentlyDownloading(ArkPath);
        CanLaunchArk = ArkLauncherService.ExecutableExists(ArkPath);

        if (string.IsNullOrWhiteSpace(ArkPath))
            FolderStatusText = "No folder selected — click Detect Steam or Browse.";
        else if (!Directory.Exists(ArkPath))
            FolderStatusText = "Folder does not exist yet (if Steam is downloading, wait for completion).";
        else if (!IsValidArkFolder)
            FolderStatusText = "ShooterGame folder not found here. Select the root ARK folder.";
        else if (!IsNtfsDrive)
            FolderStatusText = "Warning: Drive is NOT NTFS. Compression & hardlinks require NTFS.";
        else if (IsSteamDownloading)
            FolderStatusText = "ARK detected — Steam download appears active. Wait until finished before optimizing.";
        else
            FolderStatusText = "Valid ARK installation on NTFS volume — ready to analyze.";

        NotifyCommands();
    }

    private void NotifyCommands()
    {
        AnalyzeCommand.NotifyCanExecuteChanged();
        OptimizeSelectedCommand.NotifyCanExecuteChanged();
        CompressOnlyCommand.NotifyCanExecuteChanged();
        DecompressAllCommand.NotifyCanExecuteChanged();
        ScanDuplicatesCommand.NotifyCanExecuteChanged();
        DeduplicateOnlyCommand.NotifyCanExecuteChanged();
        StripOnlyCommand.NotifyCanExecuteChanged();
        LaunchArkCommand.NotifyCanExecuteChanged();
        CancelOperationCommand.NotifyCanExecuteChanged();
    }

    private bool CanRunWork() => !IsBusy && IsValidArkFolder;
    private bool CanRunNtfsWork() => !IsBusy && IsValidArkFolder && IsNtfsDrive;

    [RelayCommand]
    private void DetectSteamFolder()
    {
        var detected = _steamDetector.DetectArkInstallPath();
        if (!string.IsNullOrWhiteSpace(detected))
        {
            ArkPath = detected;
            AppendLog($"Auto-detected Steam ARK folder: {detected}");
        }
        else
        {
            RefreshFolderStatus();
            AppendLog("Could not auto-detect ARK via Steam registry/VDF. Use Browse to select it manually.");
        }
    }

    [RelayCommand]
    private void BrowseFolder()
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select ARK: Survival Evolved root folder (contains ShooterGame)",
            Multiselect = false
        };

        if (Directory.Exists(ArkPath))
            dlg.InitialDirectory = ArkPath;

        if (dlg.ShowDialog() == true)
        {
            ArkPath = dlg.FolderName;
            AppendLog($"Selected folder: {ArkPath}");
        }
    }

    [RelayCommand(CanExecute = nameof(CanLaunchArk))]
    private void LaunchArk()
    {
        try
        {
            UpdateLaunchArgsPreview();
            _launcher.Launch(ArkPath, LaunchArgsPreview);
            AppendLog($"Launched ShooterGame.exe {(string.IsNullOrWhiteSpace(LaunchArgsPreview) ? "(no args)" : LaunchArgsPreview)}.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Failed to Launch ARK", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void CancelOperation()
    {
        _cts?.Cancel();
        AppendLog("Cancellation requested — finishing active file cleanly...");
    }

    [RelayCommand]
    private void CopyLog()
    {
        try { Clipboard.SetText(ActivityLog); } catch { /* ignore */ }
    }

    [RelayCommand]
    private void SelectAllMovies()
    {
        foreach (var m in Movies) m.IsSelected = true;
        StripMovies = true;
        RecalculateStripEstimates();
    }

    [RelayCommand]
    private void ClearAllMovies()
    {
        foreach (var m in Movies) m.IsSelected = false;
        RecalculateStripEstimates();
    }

    [RelayCommand(CanExecute = nameof(CanRunWork))]
    private async Task AnalyzeAsync()
    {
        await RunGuardedAsync(async ct =>
        {
            RefreshFolderStatus();
            AppendLog($"Starting analysis of '{ArkPath}'...");
            IsProgressIndeterminate = true;

            var report = await _analyzer.AnalyzeAsync(ArkPath, CreateProgressReporter(), ct);
            ApplyAnalysisReport(report);

            AppendLog($"Analysis complete in {report.ScanDuration.TotalSeconds:0.1}s — Logical: {ByteFormatter.Format(report.TotalLogicalBytes)}, On-Disk: {ByteFormatter.Format(report.TotalPhysicalBytes)} ({report.SavingsPercent:0.1}% already saved).");
            AppendLog($"Detected {report.Maps.Count} maps, {report.Sm4Shaders.Count} .SM4 shaders ({ByteFormatter.Format(report.Sm4Shaders.Sum(s => s.PhysicalBytes))}), {report.SingleplayerBloat.Count} singleplayer bloat files ({ByteFormatter.Format(report.SingleplayerBloat.Sum(b => b.PhysicalBytes))}), {report.Movies.Count} movies, {report.Languages.Count} languages, {report.SaveBackups.Count} backups.");
        });
    }

    [RelayCommand(CanExecute = nameof(CanRunNtfsWork))]
    private async Task ScanDuplicatesAsync()
    {
        await RunGuardedAsync(async ct =>
        {
            AppendLog("Scanning ShooterGame\\Content & SeekFreeContent for byte-identical duplicates (BLAKE3)...");
            var scan = await _dedup.ScanAsync(ArkPath, Math.Min(4, CompressionThreads), CreateProgressReporter(), ct);
            ApplyDedupScan(scan);
            AppendLog($"Duplicate scan finished: {scan.Groups.Count:N0} groups, {scan.TotalDuplicateFiles:N0} redundant files ({ByteFormatter.Format(scan.TotalReclaimableBytes)} reclaimable).");
        });
    }

    [RelayCommand(CanExecute = nameof(CanRunNtfsWork))]
    private async Task DeduplicateOnlyAsync()
    {
        if (!CheckArkNotRunning()) return;

        await RunGuardedAsync(async ct =>
        {
            var scan = _lastDedupScan ?? await _dedup.ScanAsync(ArkPath, Math.Min(4, CompressionThreads), CreateProgressReporter(), ct);
            ApplyDedupScan(scan);

            if (scan.TotalDuplicateFiles == 0)
            {
                AppendLog("No new duplicate files found in ShooterGame\\Content.");
                return;
            }

            AppendLog($"Creating atomic NTFS hardlinks for {scan.TotalDuplicateFiles:N0} duplicates...");
            var res = await _dedup.ExecuteAsync(scan, CreateProgressReporter(), ct);
            AppendLog($"Deduplication finished: {res.LinksCreated:N0} hardlinks created, {ByteFormatter.Format(res.BytesFreed)} freed ({res.FailedCount} failed).");
            LogWarnings(res.Warnings);

            _lastDedupScan = null;
            await QuickReAnalyzeAsync(ct);
        });
    }

    [RelayCommand(CanExecute = nameof(CanRunNtfsWork))]
    private async Task CompressOnlyAsync()
    {
        if (!CheckArkNotRunning()) return;

        await RunGuardedAsync(async ct =>
        {
            var opts = BuildCompressionOptions();
            AppendLog($"Starting NTFS WOF compression ({opts.Algorithm}, {opts.MaxThreads} threads)...");
            var res = await _compressor.CompressAsync(ArkPath, opts, CreateProgressReporter(), ct);
            AppendLog($"Compression finished in {res.Elapsed:hh\\:mm\\:ss}: {res.FilesCompressed:N0} compressed, {res.SkippedAlreadyInState:N0} already compressed, {res.SkippedDuplicateInodes:N0} hardlink inodes skipped, {ByteFormatter.Format(res.BytesSaved)} saved.");
            LogWarnings(res.Warnings);
            await QuickReAnalyzeAsync(ct);
        });
    }

    [RelayCommand(CanExecute = nameof(CanRunNtfsWork))]
    private async Task DecompressAllAsync()
    {
        if (!CheckArkNotRunning()) return;

        var confirm = MessageBox.Show(
            "This will decompress all WOF-compressed files in your ARK folder back to uncompressed NTFS storage. Make sure you have enough free disk space.\n\nProceed?",
            "Decompress All Files",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        await RunGuardedAsync(async ct =>
        {
            AppendLog($"Starting NTFS WOF decompression ({CompressionThreads} threads)...");
            var res = await _compressor.DecompressAllAsync(ArkPath, CompressionThreads, CreateProgressReporter(), ct);
            AppendLog($"Decompression finished in {res.Elapsed:hh\\:mm\\:ss}: {res.FilesDecompressed:N0} files restored to uncompressed NTFS.");
            LogWarnings(res.Warnings);
            await QuickReAnalyzeAsync(ct);
        });
    }

    [RelayCommand(CanExecute = nameof(CanRunWork))]
    private async Task StripOnlyAsync()
    {
        if (!CheckArkNotRunning()) return;

        if (!HasAnalysis)
        {
            MessageBox.Show("Please run Analyze first so you can review and select items to strip.", "Analyze Required", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var plan = BuildSafeStripPlan();
        if (!plan.HasAnySelection)
        {
            MessageBox.Show("No items are currently selected for Safe Stripping.", "Nothing Selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!ConfirmStripPlan(plan))
            return;

        await RunGuardedAsync(async ct =>
        {
            AppendLog($"Starting Safe Stripping ({plan.TotalItemCount:N0} items, ~{ByteFormatter.Format(plan.TotalEstimatedBytes)})...");
            var res = await _stripper.ExecuteAsync(plan, CreateProgressReporter(), ct);
            AppendLog($"Safe Stripping finished: {res.FilesDeleted:N0} files deleted, {ByteFormatter.Format(res.BytesFreed)} freed ({res.FailedCount} failed).");
            LogWarnings(res.Warnings);
            await QuickReAnalyzeAsync(ct);
        });
    }

    [RelayCommand(CanExecute = nameof(CanRunWork))]
    private async Task OptimizeSelectedAsync()
    {
        if (!CheckArkNotRunning()) return;

        if (!EnableSafeStripping && !EnableDeduplication && !EnableNtfsCompression)
        {
            MessageBox.Show("Enable at least one optimization module on the Overview tab.", "No Modules Enabled", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if ((EnableDeduplication || EnableNtfsCompression) && !IsNtfsDrive)
        {
            MessageBox.Show("Deduplication and NTFS compression require an NTFS-formatted drive.", "NTFS Required", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SafeStripPlan? stripPlan = null;
        if (EnableSafeStripping && HasAnalysis)
        {
            stripPlan = BuildSafeStripPlan();
            if (stripPlan.HasAnySelection && !ConfirmStripPlan(stripPlan))
                return;
        }

        await RunGuardedAsync(async ct =>
        {
            long pipelineTotalFreed = 0;

            // Step 1: Safe Stripping
            if (EnableSafeStripping)
            {
                if (stripPlan == null)
                {
                    AppendLog("Safe Stripping skipped — run Analyze first to pick specific maps/languages/files.");
                }
                else if (stripPlan.HasAnySelection)
                {
                    AppendLog($"[1/3] Safe Stripping: removing {stripPlan.TotalItemCount:N0} selected items...");
                    var stripRes = await _stripper.ExecuteAsync(stripPlan, CreateProgressReporter(), ct);
                    pipelineTotalFreed += stripRes.BytesFreed;
                    AppendLog($"[1/3] Safe Stripping done: {stripRes.FilesDeleted:N0} files removed, {ByteFormatter.Format(stripRes.BytesFreed)} freed.");
                    LogWarnings(stripRes.Warnings);
                    if (stripRes.WasCancelled) return;
                }
                else
                {
                    AppendLog("[1/3] Safe Stripping: no items selected, skipping.");
                }
            }

            // Step 2: Hardlink Deduplication
            if (EnableDeduplication)
            {
                AppendLog("[2/3] Deduplication: scanning ShooterGame\\Content with BLAKE3...");
                var scan = await _dedup.ScanAsync(ArkPath, Math.Min(4, CompressionThreads), CreateProgressReporter(), ct);
                ApplyDedupScan(scan);
                if (scan.WasCancelled) return;

                if (scan.TotalDuplicateFiles > 0)
                {
                    AppendLog($"[2/3] Deduplication: linking {scan.TotalDuplicateFiles:N0} duplicate files...");
                    var dedupRes = await _dedup.ExecuteAsync(scan, CreateProgressReporter(), ct);
                    pipelineTotalFreed += dedupRes.BytesFreed;
                    AppendLog($"[2/3] Deduplication done: {dedupRes.LinksCreated:N0} hardlinks created, {ByteFormatter.Format(dedupRes.BytesFreed)} freed.");
                    LogWarnings(dedupRes.Warnings);
                    if (dedupRes.WasCancelled) return;
                }
                else
                {
                    AppendLog("[2/3] Deduplication: no duplicate files found.");
                }
            }

            // Step 3: Multi-threaded NTFS WOF Compression
            if (EnableNtfsCompression)
            {
                var opts = BuildCompressionOptions();
                AppendLog($"[3/3] NTFS Compression: running {opts.Algorithm} across {opts.MaxThreads} threads...");
                var compRes = await _compressor.CompressAsync(ArkPath, opts, CreateProgressReporter(), ct);
                pipelineTotalFreed += compRes.BytesSaved;
                AppendLog($"[3/3] NTFS Compression done in {compRes.Elapsed:hh\\:mm\\:ss}: {compRes.FilesCompressed:N0} files compressed, {ByteFormatter.Format(compRes.BytesSaved)} saved.");
                LogWarnings(compRes.Warnings);
                if (compRes.WasCancelled) return;
            }

            AppendLog($"=== Optimization pipeline finished! Total space reclaimed this run: {ByteFormatter.Format(pipelineTotalFreed)} ===");
            await QuickReAnalyzeAsync(ct);
        });
    }

    private async Task QuickReAnalyzeAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;
        IsProgressIndeterminate = true;
        var report = await _analyzer.AnalyzeAsync(ArkPath, CreateProgressReporter(), ct);
        ApplyAnalysisReport(report);
    }

    private void ApplyAnalysisReport(ArkAnalysisReport report)
    {
        _lastAnalysisReport = report;
        HasAnalysis = true;
        LogicalSizeText = ByteFormatter.Format(report.TotalLogicalBytes);
        PhysicalSizeText = ByteFormatter.Format(report.TotalPhysicalBytes);
        AlreadySavedText = $"{ByteFormatter.Format(report.TotalBytesAlreadySaved)} ({report.SavingsPercent:0.1}%)";
        AlreadySavedDetailText =
            $"WOF Compressed: {report.WofCompressedUniqueFiles:N0} files ({ByteFormatter.Format(report.CompressionBytesSaved)})  •  Hardlinks: {report.HardlinkedExtraEntries:N0} links ({ByteFormatter.Format(report.HardlinkBytesSaved)})";

        RefreshCompressionEstimate();

        Maps.Clear();
        foreach (var m in report.Maps)
            Maps.Add(new MapItemViewModel(m, RecalculateStripEstimates));

        Sm4Shaders.Clear();
        foreach (var s in report.Sm4Shaders)
            Sm4Shaders.Add(new FileItemViewModel(s, RecalculateStripEstimates));

        SingleplayerBloat.Clear();
        foreach (var b in report.SingleplayerBloat)
            SingleplayerBloat.Add(new FileItemViewModel(b, RecalculateStripEstimates));

        Languages.Clear();
        foreach (var l in report.Languages)
            Languages.Add(new LanguageItemViewModel(l, RecalculateStripEstimates));

        Movies.Clear();
        foreach (var mv in report.Movies)
            Movies.Add(new FileItemViewModel(mv, RecalculateStripEstimates));

        SaveBackups.Clear();
        foreach (var bak in report.SaveBackups)
            SaveBackups.Add(new FileItemViewModel(bak, RecalculateStripEstimates));

        LogsAndCrashes.Clear();
        foreach (var log in report.LogsAndCrashes)
            LogsAndCrashes.Add(new FileItemViewModel(log, RecalculateStripEstimates));

        ApplyNewestBackupRule();
        RecalculateStripEstimates();
    }

    private void ApplyDedupScan(DeduplicationScanResult scan)
    {
        _lastDedupScan = scan;
        DuplicateGroups.Clear();
        foreach (var grp in scan.Groups.Take(500))
            DuplicateGroups.Add(new DuplicateGroupViewModel(grp, ArkPath));

        DedupReclaimableText = ByteFormatter.Format(scan.TotalReclaimableBytes);
        DedupSummaryText =
            $"Scanned {scan.ScannedFiles:N0} files in Content & SeekFreeContent • {scan.Groups.Count:N0} duplicate groups ({scan.TotalDuplicateFiles:N0} redundant files) • {scan.AlreadyHardlinkedFiles:N0} already hardlinked.";
    }

    private void ApplyNewestBackupRule()
    {
        foreach (var b in SaveBackups)
        {
            if (b.IsNewestBackupInGroup)
            {
                b.IsProtectedByNewestRule = KeepNewestOneBackupPerMap;
                if (!KeepNewestOneBackupPerMap)
                    b.IsSelected = true;
            }
        }
    }

    private SafeStripPlan BuildSafeStripPlan()
    {
        var plan = new SafeStripPlan
        {
            UseRecycleBinForSmallFiles = UseRecycleBinForSmallFiles
        };

        if (StripUnusedMaps)
            plan.MapsToRemove.AddRange(Maps.Where(m => m.IsSelected).Select(m => m.Model));

        if (StripSm4Shaders)
            plan.FilesToRemove.AddRange(Sm4Shaders.Where(s => s.IsSelected).Select(s => s.Model));

        if (StripSingleplayerBloat)
            plan.FilesToRemove.AddRange(SingleplayerBloat.Where(b => b.IsSelected).Select(b => b.Model));

        if (StripUnusedLanguages)
            plan.LanguagesToRemove.AddRange(Languages.Where(l => !l.KeepSelected && !l.IsProtected).Select(l => l.Model));

        if (StripMovies)
            plan.FilesToRemove.AddRange(Movies.Where(m => m.IsSelected).Select(m => m.Model));

        if (StripOldBackups)
            plan.FilesToRemove.AddRange(SaveBackups.Where(b => b.IsSelected && !b.IsProtectedByNewestRule).Select(b => b.Model));

        if (StripLogsAndCrashes)
            plan.FilesToRemove.AddRange(LogsAndCrashes.Where(l => l.IsSelected).Select(l => l.Model));

        return plan;
    }

    private void RecalculateStripEstimates()
    {
        long mapsBytes = StripUnusedMaps ? Maps.Where(m => m.IsSelected).Sum(m => m.PhysicalBytes) : 0;
        long sm4Bytes = StripSm4Shaders ? Sm4Shaders.Where(s => s.IsSelected).Sum(s => s.PhysicalBytes) : 0;
        long bloatBytes = StripSingleplayerBloat ? SingleplayerBloat.Where(b => b.IsSelected).Sum(b => b.PhysicalBytes) : 0;
        long langsBytes = StripUnusedLanguages ? Languages.Where(l => !l.KeepSelected && !l.IsProtected).Sum(l => l.PhysicalBytes) : 0;
        long moviesBytes = StripMovies ? Movies.Where(m => m.IsSelected).Sum(m => m.PhysicalBytes) : 0;
        long bakBytes = StripOldBackups ? SaveBackups.Where(b => b.IsSelected && !b.IsProtectedByNewestRule).Sum(b => b.PhysicalBytes) : 0;
        long logsBytes = StripLogsAndCrashes ? LogsAndCrashes.Where(l => l.IsSelected).Sum(l => l.PhysicalBytes) : 0;

        MapsSelectedSizeText = $"{ByteFormatter.Format(mapsBytes)} selected ({Maps.Count(m => m.IsSelected)} maps)";
        Sm4SelectedSizeText = $"{ByteFormatter.Format(sm4Bytes)} selected ({Sm4Shaders.Count(s => s.IsSelected)}/{Sm4Shaders.Count} files)";
        BloatSelectedSizeText = $"{ByteFormatter.Format(bloatBytes)} selected ({SingleplayerBloat.Count(b => b.IsSelected)}/{SingleplayerBloat.Count} files)";
        LanguagesRemoveSizeText = $"{ByteFormatter.Format(langsBytes)} to remove ({Languages.Count(l => !l.KeepSelected && !l.IsProtected)} languages)";
        MoviesSelectedSizeText = $"{ByteFormatter.Format(moviesBytes)} selected ({Movies.Count(m => m.IsSelected)}/{Movies.Count})";
        BackupsSelectedSizeText = $"{ByteFormatter.Format(bakBytes)} selected ({SaveBackups.Count(b => b.IsSelected && !b.IsProtectedByNewestRule)}/{SaveBackups.Count})";
        LogsSelectedSizeText = $"{ByteFormatter.Format(logsBytes)} selected ({LogsAndCrashes.Count(l => l.IsSelected)}/{LogsAndCrashes.Count})";

        EstimatedStripSavingsText = ByteFormatter.Format(mapsBytes + sm4Bytes + bloatBytes + langsBytes + moviesBytes + bakBytes + logsBytes);
    }

    private CompressionOptions BuildCompressionOptions() => new()
    {
        Algorithm = SelectedAlgorithm.Algorithm,
        MaxThreads = CompressionThreads,
        SkipAlreadyCompressedSameAlgorithm = SkipAlreadyCompressed,
        SkipIncompressibleExtensions = SkipIncompressibleExtensions
    };

    private bool CheckArkNotRunning()
    {
        RefreshFolderStatus();
        if (!IsArkRunning)
            return true;

        MessageBox.Show(
            "ARK (ShooterGame.exe) is currently running. Please close the game before modifying, deduplicating, or compressing its files.",
            "ARK Is Running",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
        return false;
    }

    private static bool ConfirmStripPlan(SafeStripPlan plan)
    {
        var dialog = new ConfirmStripDialog(plan)
        {
            Owner = Application.Current.MainWindow
        };
        return dialog.ShowDialog() == true;
    }

    private async Task RunGuardedAsync(Func<CancellationToken, Task> action)
    {
        if (IsBusy) return;
        IsBusy = true;
        ProgressPercent = 0;
        IsProgressIndeterminate = false;
        ProgressStatsText = string.Empty;
        _cts = new CancellationTokenSource();
        NotifyCommands();

        try
        {
            await action(_cts.Token);
        }
        catch (OperationCanceledException)
        {
            CurrentStage = "Operation cancelled.";
            AppendLog("Operation cancelled by user.");
        }
        catch (Exception ex)
        {
            CurrentStage = "Operation failed.";
            AppendLog($"ERROR: {ex.Message}");
            MessageBox.Show(ex.Message, "Operation Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            IsBusy = false;
            IsProgressIndeterminate = false;
            CurrentItem = string.Empty;
            RefreshFolderStatus();
        }
    }

    private IProgress<OptimizationProgress> CreateProgressReporter()
    {
        return new Progress<OptimizationProgress>(p =>
        {
            CurrentStage = p.Stage;
            CurrentItem = p.CurrentItem;

            if (p.TotalCount > 0)
            {
                IsProgressIndeterminate = false;
                ProgressPercent = p.Percent;
            }
            else
            {
                IsProgressIndeterminate = true;
            }

            var parts = new List<string>();
            if (p.TotalCount > 0)
                parts.Add($"{p.ProcessedCount:N0} / {p.TotalCount:N0} ({p.Percent:0.0}%)");
            else if (p.ProcessedCount > 0)
                parts.Add($"{p.ProcessedCount:N0} files");

            if (p.BytesSavedSoFar > 0)
                parts.Add($"Saved: {ByteFormatter.Format(p.BytesSavedSoFar)}");

            if (p.ThroughputBytesPerSec > 0)
                parts.Add(ByteFormatter.FormatRate(p.ThroughputBytesPerSec));

            if (p.EstimatedRemaining is { TotalSeconds: >= 1 } eta)
                parts.Add($"ETA: {eta:hh\\:mm\\:ss}");

            ProgressStatsText = string.Join("   •   ", parts);
        });
    }

    private void AppendLog(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        _logBuilder.AppendLine(line);
        ActivityLog = _logBuilder.ToString();
    }

    private void LogWarnings(IEnumerable<string> warnings)
    {
        foreach (var w in warnings.Take(15))
            AppendLog($"  WARN: {w}");
    }
}
