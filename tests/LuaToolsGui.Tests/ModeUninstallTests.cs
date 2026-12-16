using System.IO;
using LuaToolsGui.Services;
using Xunit;

namespace LuaToolsGui.Tests;

/// <summary>Uninstalling a mode deletes from the Steam root, so it must hit only that mode's files.</summary>
public class ModeUninstallTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("luatools-uninstall").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Touch(params string[] names)
    {
        foreach (string n in names) File.WriteAllText(Path.Combine(_root, n), "x");
    }

    private string[] Remaining() => [.. Directory.GetFiles(_root).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    [Fact]
    public void RemovesFilesAndSwapLeftovers_KeepsEverythingElse()
    {
        Touch("dwmapi.dll", "dwmapi.dll.old", "dwmapi.dll.old.abc123", "dwmapi.dll.new",
            "dwmapi.dll.bak", "opensteamtool.toml", "steam.exe", "winmm.dll");

        // xinput1_4.dll is absent: already gone is not a failure.
        Assert.Empty(UnlockerService.RemoveModeFiles(_root, ["dwmapi.dll", "xinput1_4.dll"]));
        Assert.Equal(["dwmapi.dll.bak", "opensteamtool.toml", "steam.exe", "winmm.dll"], Remaining());
    }

    [Fact]
    public void LockedFile_IsReported_AndTheRestStillGo()
    {
        Touch("dwmapi.dll", "xinput1_4.dll");
        using (File.Open(Path.Combine(_root, "dwmapi.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(["dwmapi.dll"], UnlockerService.RemoveModeFiles(_root, ["dwmapi.dll", "xinput1_4.dll"]));
        Assert.Equal(["dwmapi.dll"], Remaining());
    }
}
