using System;
using Steamworks;
using UnityEngine;

// The SDK has separate user and game-server contexts. A public KCP listen host can use both.
public static class DfuSteamGameServer
{
    public const string SteamDedicatedDirectory = "dfucoop_steam_dedicated";
    public const string KcpDedicatedDirectory = "dfucoop_kcp_dedicated";

    public static bool Initialized { get; private set; }
    static bool wasOnline;
    public static void Open(string appId, ushort gamePort, ushort queryPort, bool dedicated, string gameDirectory)
    {
        if (Initialized) throw new InvalidOperationException("Steam game server is already running.");
        if (gamePort == queryPort) throw new ArgumentException("Use separate UDP game and Steam query ports.");
        if (dedicated) Environment.SetEnvironmentVariable("SteamAppId", appId);
        if (!GameServer.Init(0, gamePort, queryPort, EServerMode.eServerModeAuthentication, "1.13.0.2"))
            throw new InvalidOperationException("Steam game-server initialization failed. Check Steam runtime files, App ID and query port " + queryPort + ".");
        Initialized = true;
        try
        {
            SteamGameServer.EnableHeartbeats(false);
            SteamGameServer.SetProduct(appId);
            SteamGameServer.SetModDir(gameDirectory);
            SteamGameServer.SetGameDescription("Daggerfall Unity Co-op");
            SteamGameServer.SetDedicatedServer(dedicated);
            SteamGameServer.LogOnAnonymous();
            if (dedicated) SteamGameServerNetworkingUtils.InitRelayNetworkAccess();
        }
        catch { Close(); throw; }
    }
    public static void Pump()
    {
        if (!Initialized) return;
        GameServer.RunCallbacks();
        bool online = SteamGameServer.BLoggedOn();
        if (online != wasOnline)
        {
            wasOnline = online;
            Debug.Log(online ? "[DFUSteam] Steam game server online. Steam ID: " + SteamGameServer.GetSteamID()
                : "[DFUSteam] Lost Steam game-server connection. Waiting to reconnect.");
        }
    }
    public static void Close()
    {
        if (!Initialized) return;
        Initialized = false;
        wasOnline = false;
        try { SteamGameServer.EnableHeartbeats(false); SteamGameServer.LogOff(); }
        finally { GameServer.Shutdown(); }
    }
}
