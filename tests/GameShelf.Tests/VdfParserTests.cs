using GameShelf.Core.Discovery;
using Xunit;

namespace GameShelf.Tests;

public sealed class VdfParserTests
{
    [Fact]
    public void Parse_ModernLibraryFoldersVdf_ExtractsEscapedMultiDrivePaths()
    {
        const string vdfText = """
            // Steam library configuration
            "libraryfolders"
            {
                "0"
                {
                    "path"      "C:\\Program Files (x86)\\Steam"
                    "label"     ""
                    "apps"
                    {
                        "730"   "34567890"
                    }
                }
                "1"
                {
                    "path"      "D:\\Games\\Steam Library (SSD)"
                    "apps"
                    {
                        "1086940" "140000000"
                    }
                }
                "2"
                {
                    "path"      "E:\\Café & Indie's SteamLib"
                }
            }
            """;

        var root = VdfParser.Parse(vdfText);
        var folders = root["libraryfolders"];

        Assert.NotNull(folders);
        Assert.Equal(@"C:\Program Files (x86)\Steam", folders!["0"]?.GetString("path"));
        Assert.Equal(@"D:\Games\Steam Library (SSD)", folders["1"]?.GetString("path"));
        Assert.Equal(@"E:\Café & Indie's SteamLib", folders["2"]?.GetString("path"));
    }

    [Fact]
    public void Parse_LegacyLibraryFoldersAndAppManifest_HandlesEscapesAndMalformedTail()
    {
        const string acfText = """
            "AppState"
            {
                "appid"         "1245620"
                "name"          "ELDEN RING \"Shadow Edition\""
                "StateFlags"    "4"
                "installdir"    "ELDEN RING"
            }
            """;

        var root = VdfParser.Parse(acfText);
        var state = root["AppState"];

        Assert.NotNull(state);
        Assert.Equal("1245620", state!.GetString("appid"));
        Assert.Equal("ELDEN RING \"Shadow Edition\"", state.GetString("name"));
        Assert.Equal("4", state.GetString("StateFlags"));
        Assert.Equal("ELDEN RING", state.GetString("installdir"));

        // Empty or truncated should never throw
        var empty = VdfParser.Parse("   ");
        Assert.Empty(empty.Children);
        var truncated = VdfParser.Parse("\"AppState\" { \"appid\" \"42\"");
        Assert.Equal("42", truncated["AppState"]?.GetString("appid"));
    }
}
