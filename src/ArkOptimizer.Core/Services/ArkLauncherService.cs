using System.Diagnostics;

namespace ArkOptimizer.Core.Services;

public sealed class ArkLauncherService
{
    public static string GetExecutablePath(string arkRootPath) =>
        Path.Combine(Path.GetFullPath(arkRootPath), "ShooterGame", "Binaries", "Win64", "ShooterGame.exe");

    public static bool ExecutableExists(string? arkRootPath) =>
        !string.IsNullOrWhiteSpace(arkRootPath) && File.Exists(GetExecutablePath(arkRootPath));

    public void LaunchSingleplayerNoBattlEye(string arkRootPath, string extraArgs = "")
    {
        var args = string.IsNullOrWhiteSpace(extraArgs)
            ? "-NoBattlEye"
            : $"-NoBattlEye {extraArgs.Trim()}";
        Launch(arkRootPath, args);
    }

    public void Launch(string arkRootPath, string arguments)
    {
        var exePath = GetExecutablePath(arkRootPath);
        if (!File.Exists(exePath))
            throw new FileNotFoundException($"ARK executable not found at: {exePath}");

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = arguments?.Trim() ?? string.Empty,
            WorkingDirectory = Path.GetDirectoryName(exePath)!,
            UseShellExecute = true
        };

        Process.Start(psi);
    }
}
