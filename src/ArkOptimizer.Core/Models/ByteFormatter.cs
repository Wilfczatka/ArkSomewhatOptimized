namespace ArkOptimizer.Core.Models;

public static class ByteFormatter
{
    private static readonly string[] Suffixes = ["B", "KB", "MB", "GB", "TB"];

    public static string Format(long bytes)
    {
        if (bytes < 0)
            return "-" + Format(-bytes);

        double val = bytes;
        int idx = 0;
        while (val >= 1024 && idx < Suffixes.Length - 1)
        {
            val /= 1024;
            idx++;
        }

        return idx == 0 ? $"{val:0} {Suffixes[idx]}" : $"{val:0.##} {Suffixes[idx]}";
    }

    public static string FormatRate(double bytesPerSec)
    {
        if (bytesPerSec <= 0)
            return "0 MB/s";
        return $"{Format((long)bytesPerSec)}/s";
    }
}
