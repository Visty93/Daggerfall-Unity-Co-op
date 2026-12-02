using System;
using System.IO;
using System.Text;
using System.Security.Cryptography;
using UnityEngine;

[Flags]
public enum ServerDiscoverySource
{
    None = 0, Internet = 1, SteamFavorites = 2, LAN = 4, SteamLobby = 8, SteamDirectory = 16, LocalNetwork = 32
}

// Search origins belong to this client and refresh, never to a saved or published listing.
[Serializable]
public sealed class ServerListing
{
    public string id = "";
    public string name = "";
    public string transport = "";
    public string address = "";
    public bool gameServer;
    public string listingLobby = "";
    [NonSerialized] public ServerDiscoverySource discoveredBy;
    [NonSerialized] public bool steamDirectoryOnly;
    public uint queryIP;
    public int queryPort;
    public string build = "";
    public string revision = "";
    public string mode = "relaxed";
    public int protocol;
    public int players;
    public int limit;
    public bool dedicated;
    public bool password;
}

[Serializable]
public sealed class ServerDetails
{
    public string description = "";
    public string settings = "";
    public string build = "";
    public int protocol;
    public ModCompatibilityPolicy policy;
    public ModCompatibilityPolicy.ModDescriptor[] mods;

    public string CheckLocal()
    {
        if (policy == null || mods == null || mods.Length > 1024)
            throw new FormatException("Invalid server mod details.");
        policy.Validate();
        string shapeError = new ModCompatibilityPolicy().Check(new ModCompatibilityPolicy.ModDescriptor[0], mods);
        if (shapeError != null) throw new FormatException(shapeError);
        if ((description ?? "").Length > 1000 || (settings ?? "").Length > 2000)
            throw new FormatException("Oversized server description.");
        if (protocol != ServerBrowserModels.Protocol || build != ServerBrowserModels.Build)
            return "Different Co-op build/protocol. Server: " + build + "; yours: " + ServerBrowserModels.Build;
        return policy.Check(mods, ModCompatibilityPolicy.InstalledEnabledMods());
    }
}

[Serializable]
public class ServerBrowserSettings
{
    public string name = "DFU Co-op server";
    public string description = "";
    public bool listed = false;
    public int maxPlayers = 8;
    public string password = "";
    public string transport = "KCP";
    public int queryPort = 27016;

    public static string DefaultDirectory
    {
        get { return Path.Combine(DaggerfallWorkshop.DaggerfallUnity.Settings.PersistentDataPath, "Multiplayer"); }
    }
    public static CoopHostBrowserSettings Load(string directory, bool playerHosted = true)
    {
        string path = Path.Combine(directory, "ServerBrowser.json");
        if (!File.Exists(path)) return new CoopHostBrowserSettings { transport = playerHosted ? "KCP" : "Steam" };
        var settings = new CoopHostBrowserSettings();
        string json = File.ReadAllText(path).Trim();
        if (!json.StartsWith("{") || !json.EndsWith("}")) throw new FormatException("Expected an object in ServerBrowser.json.");
        JsonUtility.FromJsonOverwrite(json, settings);
        settings.Validate(playerHosted);
        return settings;
    }
    public void Save(string directory)
    {
        Validate();
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "ServerBrowser.json"), JsonUtility.ToJson(this, true));
    }
    public void Validate(bool playerHosted = true)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || (description ?? "").Length > 1000)
            throw new FormatException("Server name must be 1-80 characters; description at most 1000.");
        if (playerHosted && (maxPlayers < 1 || maxPlayers > 250)) throw new FormatException("Player limit must be 1-250.");
        if (transport != "Steam" && transport != "KCP") throw new FormatException("Select Steam or KCP transport.");
        if (queryPort < 1 || queryPort > 65534) throw new FormatException("Steam query port must be 1-65534.");
        if ((password ?? "").Length > 128) throw new FormatException("Password must be at most 128 characters.");
    }
}

[Serializable]
public sealed class CoopHostBrowserSettings : ServerBrowserSettings
{
    public bool showInLanBrowser;

    internal CoopHostBrowserSettings Copy()
    {
        return (CoopHostBrowserSettings)MemberwiseClone();
    }
}

public static class ServerBrowserModels
{
    // Bump with incompatible network changes. Platform-independent: Windows/Linux must match.
    public const int Protocol = 2;
    public const string CoopRelease = "1.14";
    public const string GameKey = "visty93.dfu-coop";
    public const int MaxDetailsBytes = 131072;
    public static string Build { get { return CoopRelease; } }
    public static string Hash(string value)
    {
        using (var hash = SHA256.Create())
            return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(value ?? ""))).Replace("-", "").ToLowerInvariant();
    }
    public static string PasswordProof(string password, string nonce, string manifest, string build)
    {
        using (var mac = new HMACSHA256(Encoding.UTF8.GetBytes(password ?? "")))
            return Convert.ToBase64String(mac.ComputeHash(Encoding.UTF8.GetBytes(nonce + "\n" + build + "\n" + Hash(manifest))));
    }
    public static bool EqualProof(string expected, string actual)
    {
        if (actual == null || expected.Length != actual.Length) return false;
        int difference = 0;
        for (int i = 0; i < expected.Length; i++) difference |= expected[i] ^ actual[i];
        return difference == 0;
    }
}
