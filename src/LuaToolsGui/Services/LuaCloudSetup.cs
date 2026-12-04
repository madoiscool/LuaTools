using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LuaToolsGui.Services;

/// <summary>
/// Points CloudRedirect at LuaCloud by writing the same files the CloudRedirect app writes
/// (ui/Pages/CloudProviderPage.xaml.cs SaveS3CredsAsync + SaveConfigSilent):
/// a DPAPI-encrypted s3_credentials.json and config.json with provider "s3". LuaCloud is plain S3 at
/// cloud.lua.tools; the paste key "lc_" + base64url(userId:keyId:secret) carries everything else.
/// </summary>
public static class LuaCloudSetup
{
    public const string Endpoint = "https://cloud.lua.tools";

    public static string ConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CloudRedirect");

    public static bool TryDecode(string? token, out string userId, out string keyId, out string secret)
    {
        userId = keyId = secret = "";
        token = token?.Trim() ?? "";
        if (!token.StartsWith("lc_")) return false;
        try
        {
            var b64 = token[3..].Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(b64)).Split(':');
            if (parts.Length != 3 || parts.Any(string.IsNullOrEmpty)) return false;
            (userId, keyId, secret) = (parts[0], parts[1], parts[2]);
            return true;
        }
        catch (FormatException) { return false; }
    }

    /// <summary>Save the key and switch CloudRedirect to it. Other config keys are kept.</summary>
    public static void Apply(string configDir, string token)
    {
        if (!TryDecode(token, out var userId, out var keyId, out var secret))
            throw new ArgumentException("Not a LuaCloud key", nameof(token));
        Directory.CreateDirectory(configDir);

        var credPath = Path.Combine(configDir, "s3_credentials.json");
        var cred = new JsonObject
        {
            ["access_key_id"] = keyId,
            ["secret_access_key"] = secret,
            ["bucket"] = "luacloud",
            ["endpoint"] = Endpoint,
            ["region"] = "auto",
            ["key_prefix"] = userId,
        };
        var blob = ProtectedData.Protect(Encoding.UTF8.GetBytes(cred.ToJsonString()), null, DataProtectionScope.CurrentUser);
        AtomicWrite(credPath, blob);

        var configPath = Path.Combine(configDir, "config.json");
        JsonObject config;
        try { config = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject ?? []; }
        catch { config = []; } // missing or unreadable: start fresh, like CloudRedirect's ConfigHelper
        config["provider"] = "s3";
        config["token_path"] = credPath;
        if (config["token_paths"] is not JsonObject paths) config["token_paths"] = paths = [];
        paths["s3"] = credPath;
        AtomicWrite(configPath, Encoding.UTF8.GetBytes(config.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
    }

    /// <summary>The LuaCloud user id CloudRedirect is currently using, or null if it isn't on LuaCloud.</summary>
    public static string? CurrentUserId(string configDir)
    {
        try
        {
            var config = JsonNode.Parse(File.ReadAllText(Path.Combine(configDir, "config.json")));
            if ((string?)config?["provider"] != "s3" || (string?)config["token_path"] is not { } credPath) return null;
            var raw = File.ReadAllBytes(credPath);
            if (raw.Length == 0) return null;
            var json = raw[0] == (byte)'{' ? raw : ProtectedData.Unprotect(raw, null, DataProtectionScope.CurrentUser);
            var cred = JsonNode.Parse(json);
            return ((string?)cred?["endpoint"] ?? "").Contains("cloud.lua.tools", StringComparison.OrdinalIgnoreCase)
                ? (string?)cred?["key_prefix"]
                : null;
        }
        catch { return null; }
    }

    private static void AtomicWrite(string path, byte[] bytes)
    {
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, overwrite: true);
    }
}
