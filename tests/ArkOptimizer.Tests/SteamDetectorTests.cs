using ArkOptimizer.Core.Services;

namespace ArkOptimizer.Tests;

public sealed class SteamDetectorTests
{
    [Fact]
    public void ParseLibraryFoldersVdf_ParsesModernFormat()
    {
        const string vdf = """
            "libraryfolders"
            {
                "0"
                {
                    "path"      "C:\\Program Files (x86)\\Steam"
                    "label"     ""
                }
                "1"
                {
                    "path"      "D:\\SteamLibrary"
                    "label"     "GamesSSD"
                }
            }
            """;

        var libs = SteamDetector.ParseLibraryFoldersVdf(vdf);
        Assert.Equal(2, libs.Count);
        Assert.Contains(@"C:\Program Files (x86)\Steam", libs);
        Assert.Contains(@"D:\SteamLibrary", libs);
    }

    [Fact]
    public void ParseLibraryFoldersVdf_ParsesLegacyFormat()
    {
        const string legacyVdf = """
            "LibraryFolders"
            {
                "TimeNextStatsReport"   "1600000000"
                "1"     "E:\\Games\\Steam"
                "2"     "F:\\ARK_Library"
            }
            """;

        var libs = SteamDetector.ParseLibraryFoldersVdf(legacyVdf);
        Assert.Equal(2, libs.Count);
        Assert.Contains(@"E:\Games\Steam", libs);
        Assert.Contains(@"F:\ARK_Library", libs);
    }
}
