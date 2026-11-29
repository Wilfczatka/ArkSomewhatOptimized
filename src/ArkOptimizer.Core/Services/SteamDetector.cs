using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ArkOptimizer.Core.Services;

public sealed partial class SteamDetector
{
    public const string ArkAppId = "346110";
    public const string ArkFolderName = "ARK";

    public string? DetectArkInstallPath()
    {
        var steamPath = GetSteamInstallPath();
        if (string.IsNullOrWhiteSpace(steamPath) || !Directory.Exists(steamPath))
            return null;

        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { steamPath };
        var vdfPath = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdfPath))
        {
            foreach (var lib in ParseLibraryFoldersVdf(File.ReadAllText(vdfPath)))
                libraries.Add(lib);
        }

        foreach (var library in libraries)
        {
            var candidate = Path.Combine(library, "steamapps", "common", ArkFolderName);
            if (IsValidArkDirectory(candidate))
                return candidate;
        }

        // Fallback: check if ARK is currently being downloaded into steamapps/downloading/346110
        foreach (var library in libraries)
        {
            var downloading = Path.Combine(library, "steamapps", "downloading", ArkAppId);
            if (Directory.Exists(Path.Combine(downloading, "ShooterGame")))
                return Path.Combine(library, "steamapps", "common", ArkFolderName);
        }

        return null;
    }

    public static bool IsValidArkDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return false;

        return Directory.Exists(Path.Combine(path, "ShooterGame"));
    }

    public static bool IsArkCurrentlyDownloading(string arkRootPath)
    {
        try
        {
            // steamapps\common\ARK -> ..\..\downloading\346110
            var commonDir = Directory.GetParent(Path.TrimEndingDirectorySeparator(arkRootPath));
            var steamAppsDir = commonDir?.Parent;
            if (steamAppsDir == null)
                return false;

            var downloadDir = Path.Combine(steamAppsDir.FullName, "downloading", ArkAppId);
            if (!Directory.Exists(downloadDir))
                return false;

            return Directory.EnumerateFileSystemEntries(downloadDir).Any();
        }
        catch
        {
            return false;
        }
    }

    public static bool IsArkRunning()
    {
        try
        {
            return Process.GetProcessesByName("ShooterGame").Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public static IReadOnlyList<string> ParseLibraryFoldersVdf(string vdfContent)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Modern Steam VDF format: "path"    "D:\\SteamLibrary"
        foreach (Match m in ModernPathRegex().Matches(vdfContent))
        {
            var unescaped = m.Groups[1].Value.Replace(@"\\", @"\").Trim();
            if (!string.IsNullOrWhiteSpace(unescaped) && seen.Add(unescaped))
                results.Add(unescaped);
        }

        // Legacy Steam VDF format: "1"    "D:\\SteamLibrary"
        foreach (Match m in LegacyPathRegex().Matches(vdfContent))
        {
            var unescaped = m.Groups[1].Value.Replace(@"\\", @"\").Trim();
            if (unescaped.Length >= 3 && unescaped[1] == ':' && seen.Add(unescaped))
                results.Add(unescaped);
        }

        return results;
    }

    private static string? GetSteamInstallPath()
    {
        try
        {
            using var hkcu = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            var path = hkcu?.GetValue("SteamPath") as string;
            if (!string.IsNullOrWhiteSpace(path))
                return path.Replace('/', '\\');
        }
        catch { /* ignore registry errors */ }

        try
        {
            using var hklm = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
            var path = hklm?.GetValue("InstallPath") as string;
            if (!string.IsNullOrWhiteSpace(path))
                return path.Replace('/', '\\');
        }
        catch { /* ignore registry errors */ }

        return null;
    }

    [GeneratedRegex(@"""path""\s+""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex ModernPathRegex();

    [GeneratedRegex(@"""\d+""\s+""([A-Za-z]:\\[^""]+)""")]
    private static partial Regex LegacyPathRegex();
}
