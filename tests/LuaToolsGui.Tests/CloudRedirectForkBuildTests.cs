using System.Text;
using LuaToolsGui.Services;
using Xunit;

namespace LuaToolsGui.Tests;

/// <summary>
/// The startup CloudRedirect migration replaces only non-fork builds, so this check decides whether a
/// user's cloud_redirect.dll is overwritten. Fork builds embed their releases URL as UTF-16 (it is passed
/// to WinHttp); upstream builds embed upstream's.
/// </summary>
public class CloudRedirectForkBuildTests
{
    private static byte[] DllWith(string updateUrl) =>
        [.. Encoding.ASCII.GetBytes("MZ\0\0padding"), .. Encoding.Unicode.GetBytes(updateUrl), 0, 0];

    [Fact]
    public void ForkBuild_IsRecognised() =>
        Assert.True(UnlockerService.IsForkBuild(DllWith($"/repos/{AppConfig.CloudRedirectRepo}/releases")));

    [Theory]
    [InlineData("/repos/crghofficial/cloudredirect/releases")]
    [InlineData("/repos/Selectively11/CloudRedirect/releases")]
    public void UpstreamBuild_IsNotAForkBuild(string url) =>
        Assert.False(UnlockerService.IsForkBuild(DllWith(url)));

    [Fact]
    public void Utf8CopyOfTheUrl_DoesNotCount() =>
        // The updater's URL is a wide string; an incidental narrow copy elsewhere must not match.
        Assert.False(UnlockerService.IsForkBuild(
            [.. Encoding.UTF8.GetBytes($"/repos/{AppConfig.CloudRedirectRepo}/releases")]));

    [Theory]
    [InlineData("/repos/crghofficial/cloudredirect/releases")]
    [InlineData("/repos/Selectively11/CloudRedirect/releases")]
    public void LegacyUpstreamBuild_IsRecognisedForMigration(string url) =>
        Assert.True(UnlockerService.IsLegacyUpstreamBuild(DllWith(url)));

    [Theory]
    [InlineData("/repos/madoiscool/CloudRedirect/releases")]
    [InlineData("/repos/example/CloudRedirect/releases")]
    [InlineData("")]
    public void ForkAndCustomBuilds_AreNotMigrated(string url) =>
        Assert.False(UnlockerService.IsLegacyUpstreamBuild(DllWith(url)));
}
