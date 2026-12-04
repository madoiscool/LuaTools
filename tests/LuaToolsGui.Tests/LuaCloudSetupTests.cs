using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LuaToolsGui.Services;
using Xunit;

namespace LuaToolsGui.Tests;

/// <summary>
/// LuaCloud setup rewrites CloudRedirect's config.json. A mistake there is silent and costly: a dropped
/// key turns off a user's setting, a bad creds file means saves quietly stop syncing.
/// </summary>
public class LuaCloudSetupTests
{
    private const string User = "865e06be-d693-4934-bcb9-dea0841d0e3d";
    private const string KeyId = "lcff9a49a563c36621e0ca4f71";
    private const string Secret = "s3cr3t_-AbC";

    private static string Token(string raw) =>
        "lc_" + Convert.ToBase64String(Encoding.UTF8.GetBytes(raw)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Fact]
    public void Decodes_paste_key()
    {
        Assert.True(LuaCloudSetup.TryDecode(Token($"{User}:{KeyId}:{Secret}"), out var u, out var k, out var s));
        Assert.Equal((User, KeyId, Secret), (u, k, s));
    }

    [Theory]
    [InlineData("")]
    [InlineData("lc_")]
    [InlineData("lc_!!!notbase64")]
    [InlineData("abc")]
    public void Rejects_garbage(string token) => Assert.False(LuaCloudSetup.TryDecode(token, out _, out _, out _));

    [Fact]
    public void Rejects_wrong_part_count()
    {
        Assert.False(LuaCloudSetup.TryDecode(Token($"{User}:{KeyId}"), out _, out _, out _));
        Assert.False(LuaCloudSetup.TryDecode(Token($"{User}::{Secret}"), out _, out _, out _));
    }

    [Fact]
    public void Apply_switches_provider_and_keeps_everything_else()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lc-setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "config.json"), """
                { "provider": "gdrive", "token_path": "g.json", "token_paths": { "gdrive": "g.json" }, "sync_achievements": true }
                """);
            Assert.Null(LuaCloudSetup.CurrentUserId(dir));

            LuaCloudSetup.Apply(dir, Token($"{User}:{KeyId}:{Secret}"));

            var credPath = Path.Combine(dir, "s3_credentials.json");
            var config = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "config.json")))!;
            Assert.Equal("s3", (string?)config["provider"]);
            Assert.Equal(credPath, (string?)config["token_path"]);
            Assert.Equal("g.json", (string?)config["token_paths"]!["gdrive"]);
            Assert.Equal(credPath, (string?)config["token_paths"]!["s3"]);
            Assert.True((bool?)config["sync_achievements"]);

            var raw = File.ReadAllBytes(credPath);
            Assert.NotEqual((byte)'{', raw[0]); // encrypted, like CloudRedirect writes it
            var cred = JsonNode.Parse(ProtectedData.Unprotect(raw, null, DataProtectionScope.CurrentUser))!;
            Assert.Equal(KeyId, (string?)cred["access_key_id"]);
            Assert.Equal(Secret, (string?)cred["secret_access_key"]);
            Assert.Equal(User, (string?)cred["key_prefix"]);
            Assert.Equal("luacloud", (string?)cred["bucket"]);
            Assert.Equal("https://cloud.lua.tools", (string?)cred["endpoint"]);
            Assert.Equal("auto", (string?)cred["region"]);

            Assert.Equal(User, LuaCloudSetup.CurrentUserId(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Apply_works_with_no_existing_config()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lc-setup-" + Guid.NewGuid().ToString("N"));
        try
        {
            LuaCloudSetup.Apply(dir, Token($"{User}:{KeyId}:{Secret}"));
            Assert.Equal(User, LuaCloudSetup.CurrentUserId(dir));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
