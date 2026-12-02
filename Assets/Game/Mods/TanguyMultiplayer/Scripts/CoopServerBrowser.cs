using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using Mirror;
using Steamworks;
using DaggerfallWorkshop.Game;

// Installed at runtime: no scene/prefab edits. Shares the pause menu's input lifecycle.
public sealed class CoopServerBrowser : MonoBehaviour
{
    NetworkManager manager;
    MultiplayerManager coordinator;
    ModCompatibilityAuthenticator auth;
    SteamLobby lobby;
    SteamServerDirectory steam;
    SteamGameServerDirectory gameServers;
    CoopLanDiscovery lan;
    CoopHostBrowserSettings settings;
    CoopHostBrowserSettings hostingDraft;
    string settingsDirectory;
    readonly List<ServerListing> rows = new List<ServerListing>();
    ServerListing[] lobbyRows = new ServerListing[0], queryRows = new ServerListing[0];
    IReadOnlyList<ServerListing> lanRows = Array.Empty<ServerListing>();
    ushort gamePort;
    readonly Dictionary<string, ServerDetails> cache = new Dictionary<string, ServerDetails>();
    [Serializable] public sealed class FavoriteList { public List<ServerListing> servers = new List<ServerListing>(); }
    FavoriteList favorites = new FavoriteList();
    readonly List<ServerListing> favoriteRows = new List<ServerListing>();
    const string SelectionPrompt = "Select a server to see its mod requirements.";
    const string SteamVisibilityLabel = "List Steam host publicly";
    const string LanVisibilityLabel = "Show in LAN browser";
    ServerListing selected;
    ServerDetails details;
    bool allowJoinWithoutPreview;
    string compatibility = SelectionPrompt;
    string detailsText = "";
    string status = "";
    string password = "";
    string maxPlayers = "8";
    string search = "";
    bool favoritesOnly;
    bool hostingFromMenu;
    bool lanTab;
    bool playersOpen;
    CoopPlayerRoster.Player? kickSelection;
    bool menuVisible;
    bool gameUiWasEnabled;
    bool wasServer;
    bool sessionPublic;
    bool sessionLan;
    bool manualJoin;
    bool lobbyListed;
    string manualSteamId = "";
    float listingDeadline;
    bool listingDelayReported;
    float nextPublish;
    float nextRefresh;
    float nextRosterPublish;
    Vector2 listScroll, detailScroll, hostScroll, playerScroll;
    GUIStyle textStyle, buttonStyle;
    public bool Visible { get; private set; }
    public CoopHostBrowserSettings Settings { get { return settings; } }

    void Awake()
    {
        manager = GetComponent<NetworkManager>();
        coordinator = GetComponent<MultiplayerManager>();
        auth = GetComponent<ModCompatibilityAuthenticator>();
        lobby = GetComponent<SteamLobby>();
        lan = gameObject.AddComponent<CoopLanDiscovery>();
        lan.Results += ReplaceLanRows;
        gameServers = gameObject.AddComponent<SteamGameServerDirectory>();
        gameServers.Results += values => ReplaceRows(true, values);
        gameServers.Details += (row, value) => ReceiveDetails(row.transport, row.id, value);
        gameServers.PreviewFailed += ShowPreviewFailure;
        gameServers.Error += SetError;
        steam = gameObject.AddComponent<SteamServerDirectory>();
        steam.Results += values => ReplaceRows(false, values);
        steam.Details += ReceiveLobbyDetails;
        steam.Error += SetError;
        // Dedicated startup supplies its own configuration directory.
        if (DfuDedicatedServerOptions.Requested) return;
        Configure(ServerBrowserSettings.DefaultDirectory);
        try
        {
            string path = Path.Combine(ServerBrowserSettings.DefaultDirectory, "ServerFavorites.json");
            if (File.Exists(path)) favorites = JsonUtility.FromJson<FavoriteList>(File.ReadAllText(path)) ?? new FavoriteList();
            if (favorites.servers == null) favorites.servers = new List<ServerListing>();
            favorites.servers.RemoveAll(row => row == null || (!row.gameServer && row.transport != "Steam"));
        }
        catch (Exception ex) { SetError("Could not read favorites: " + ex.Message); }
    }
    void SetError(string value) { status = value; Debug.LogWarning("[ServerBrowser] " + value); }
    public void Configure(string path)
    {
        settingsDirectory = path;
        try { settings = ServerBrowserSettings.Load(path, !DfuDedicatedServerOptions.Requested); }
        catch (Exception ex) { if (DfuDedicatedServerOptions.Requested) throw; settings = new CoopHostBrowserSettings(); SetError(ex.Message); }
        sessionPublic = DfuDedicatedServerOptions.Requested && settings.listed && settings.transport == "Steam";
        sessionLan = false;
        if (auth != null) auth.ServerPassword = settings.password;
    }
    public void SetMenuVisible(bool value)
    {
        menuVisible = value;
        if (!value && Visible) Close();
    }
    void ReplaceRows(bool gameServer, ServerListing[] values)
    {
        bool selectedWasLive = selected != null && rows.Contains(selected);
        if (gameServer) queryRows = values; else lobbyRows = values;
        rows.Clear();
        foreach (var row in queryRows)
        {
            if (row == null || row.transport != "Steam" || (row.name ?? "").Length > 80 ||
                (row.id ?? "").Length > 100 || (row.address ?? "").Length > 300) continue;
            row.discoveredBy &= ~ServerDiscoverySource.SteamLobby;
            rows.Add(row);
        }
        foreach (var row in lobbyRows)
        {
            if (row == null || row.transport != "Steam") continue;
            var direct = row.gameServer ? rows.Find(item => SteamGameServerDirectory.SameServer(item, row)) : null;
            if (direct == null) rows.Add(row);
            else if (direct.steamDirectoryOnly)
            {
                row.discoveredBy = ServerDiscoverySource.SteamLobby | ServerDiscoverySource.SteamDirectory;
                rows[rows.IndexOf(direct)] = row;
            }
            else direct.discoveredBy |= ServerDiscoverySource.SteamLobby;
        }
        if (selectedWasLive && !rows.Contains(selected)) ClearSelection();
        RebuildFavorites();
        if (!lanTab && !playersOpen && hostingDraft == null)
            status = rows.Count == 1 ? "1 Internet server." : rows.Count + " Internet servers.";
    }
    void ReplaceLanRows(ServerListing[] values)
    {
        lanRows = values;
        if (!lanTab || hostingDraft != null) return;
        ClearHiddenSelection();
        if (selected != null) ShowLanDetails(selected);
        status = values.Length == 1 ? "1 LAN server." : values.Length + " LAN servers.";
    }
    IReadOnlyList<ServerListing> VisibleRows()
    {
        if (lanTab) return lanRows;
        return favoritesOnly ? favoriteRows : rows;
    }
    void ClearSelection()
    {
        if (selected != null)
        {
            if (selected.gameServer && string.IsNullOrEmpty(selected.listingLobby)) gameServers?.CancelInspection();
            else steam?.CancelInspection();
        }
        selected = null;
        details = null;
        detailsText = "";
        compatibility = SelectionPrompt;
        allowJoinWithoutPreview = false;
        password = "";
        detailScroll = Vector2.zero;
    }
    bool MatchesSearch(ServerListing row)
    {
        return string.IsNullOrEmpty(search) || (row.name ?? "").IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0;
    }
    void ClearHiddenSelection()
    {
        if (selected == null) return;
        var visibleRows = VisibleRows();
        for (int i = 0; i < visibleRows.Count; i++)
            if (ReferenceEquals(visibleRows[i], selected) && MatchesSearch(selected)) return;
        ClearSelection();
    }
    void Select(ServerListing row)
    {
        ClearSelection();
        selected = row;
        compatibility = "Checking server details...";
        detailsText = "Loading mod list...";
        ServerDetails known;
        if (row.discoveredBy == ServerDiscoverySource.LocalNetwork) ShowLanDetails(row);
        else if (!row.gameServer && row.transport == "Steam" && !string.IsNullOrEmpty(row.revision) && cache.TryGetValue(row.transport + ":" + row.id + ":" + row.revision, out known))
            ReceiveDetails(row.transport, row.id, known);
        else if (!string.IsNullOrEmpty(row.listingLobby)) steam.Inspect(row.listingLobby);
        else if (row.gameServer) gameServers.Inspect(row);
        else steam.Inspect(row.id);
    }
    void ShowLanDetails(ServerListing row)
    {
        allowJoinWithoutPreview = row.build == ServerBrowserModels.Build && HasJoinAddress(row);
        detailsText = "Mod matching: " + row.mode + ".";
        compatibility = allowJoinWithoutPreview ? "The host checks your mods and password when you join." :
            "This LAN game requires DFU Co-op " + row.build + ".";
    }
    void ShowPreviewFailure(ServerListing row, string message, bool mayConnect)
    {
        if (!ReferenceEquals(selected, row)) return;
        details = null;
        bool matchingBuild = row.build == ServerBrowserModels.Build || (row.steamDirectoryOnly && string.IsNullOrEmpty(row.build));
        allowJoinWithoutPreview = mayConnect && row.gameServer && matchingBuild &&
            rows.Exists(live => SteamGameServerDirectory.SameServer(row, live)) && HasJoinAddress(row);
        detailsText = message;
        compatibility = allowJoinWithoutPreview ? "The server will check your build, mods and password when you join."
            : "Reload details or refresh the server list.";
    }
    static bool HasJoinAddress(ServerListing row)
    {
        if (row.transport == "Steam")
        {
            ulong id;
            return ulong.TryParse(row.id, out id) && new CSteamID(id).IsValid() && new CSteamID(id).BGameServerAccount();
        }
        Uri address;
        return row.transport == "KCP" && MultiplayerManager.TryParseDirectClientUri(row.address, out address) && address.Port > 0;
    }
    void ReceiveLobbyDetails(string lobbyId, ServerListing current, ServerDetails value)
    {
        if (selected == null || (string.IsNullOrEmpty(selected.listingLobby) ? selected.id : selected.listingLobby) != lobbyId) return;
        if (!SteamGameServerDirectory.SameServer(selected, current) || selected.address != current.address)
        {
            ClearSelection();
            SetError("The lobby's advertised server changed. Refresh and select it again.");
            return;
        }
        ReceiveDetails(selected.transport, selected.id, value);
    }
    void ReceiveDetails(string transport, string id, ServerDetails value)
    {
        if (selected == null || selected.id != id || selected.transport != transport) return;
        allowJoinWithoutPreview = false;
        details = value;
        string json = JsonUtility.ToJson(value);
        string revision = ServerBrowserModels.Hash(json);
        // Cache by the content actually received, never by a potentially stale listing hash.
        if (cache.Count >= 128) cache.Clear();
        cache[transport + ":" + id + ":" + revision] = value;
        selected.revision = revision;
        compatibility = value.CheckLocal();
        var text = new StringBuilder();
        text.AppendLine("Build: " + value.build).AppendLine(value.description).AppendLine(value.settings);
        text.AppendLine("Global mod matching: " + value.policy.mode);
        text.AppendLine("Exact = same active mod set and versions. Required mods always require the exact version.");
        text.AppendLine(value.policy.matchLoadOrder ? "Required mod load order must match." : "Load order is not enforced.");
        text.AppendLine("\nHost/server active mods (" + value.mods.Length + "):");
        foreach (var mod in value.mods)
            text.AppendLine("  " + mod.fileName + "  v" + mod.version + "  [" + mod.guid + "]");
        text.AppendLine("\nYour active mod differences (optional differences can be allowed):");
        var localMods = ModCompatibilityPolicy.InstalledEnabledMods();
        foreach (var remote in value.mods)
        {
            bool found = false;
            foreach (var local in localMods)
                if (ModCompatibilityPolicy.SameMod(remote, local))
                {
                    found = true;
                    if (remote.version != local.version) text.AppendLine("  Version differs: " + remote.fileName + " (server " + remote.version + ", yours " + local.version + ")");
                    break;
                }
            if (!found) text.AppendLine("  Not active locally: " + remote.fileName + " v" + remote.version);
        }
        foreach (var local in localMods)
        {
            bool found = false;
            foreach (var remote in value.mods) if (ModCompatibilityPolicy.SameMod(remote, local)) { found = true; break; }
            if (!found) text.AppendLine("  Only active locally: " + local.fileName + " v" + local.version);
        }
        text.AppendLine("\nPer-mod rules:");
        foreach (var rule in value.policy.rules)
            text.AppendLine("  " + rule.status + ": " + rule.fileName + " " + rule.version);
        text.AppendLine("\n" + (compatibility ?? "Compatible with this server's mod policy."));
        if (compatibility != null) text.AppendLine("Adjust your mods and restart the game, then return to this server.");
        detailsText = text.ToString();
    }
    void Refresh()
    {
        if (lanTab)
        {
            ClearSelection();
            lanRows = Array.Empty<ServerListing>();
            try { lan.Scan(); status = "Looking for LAN games…"; }
            catch (Exception ex) { SetError("Could not start LAN discovery. " + ex.Message); }
            return;
        }
        if (Time.unscaledTime < nextRefresh) return;
        nextRefresh = Time.unscaledTime + 5;
        status = "Refreshing...";
        ClearSelection();
        lobbyRows = queryRows = new ServerListing[0];
        rows.Clear();
        RebuildFavorites();
        if (SteamManager.Initialized) { steam.Refresh(); gameServers.Refresh(); }
        else status = "Open Steam to browse Internet servers.";
    }
    public bool PrepareHost()
    {
        try
        {
            settings.Validate();
            manager.maxConnections = settings.maxPlayers;
            auth.ServerPassword = settings.password;
            return true;
        }
        catch (Exception ex) { SetError(ex.Message); return false; }
    }
    ServerDetails MakeDetails()
    {
        return new ServerDetails {
            description = settings.description, build = ServerBrowserModels.Build, protocol = ServerBrowserModels.Protocol,
            policy = auth.PolicySnapshot(), mods = ModCompatibilityPolicy.InstalledEnabledMods(),
            settings = "Dungeon size: " + (DaggerfallWorkshop.DaggerfallUnity.Settings.SmallerDungeons ? "small" : "large") +
                "; quest sync default: " + OptionsMultiplayer.DefaultQuestSyncMode +
                "; Rest Together default: " + (OptionsMultiplayer.DefaultRestTogether ? "on" : "off") +
                " (radius " + OptionsMultiplayer.restTogetherRadiusMeters + " m); Travel Together default: " +
                (OptionsMultiplayer.DefaultTravelTogether ? "on" : "off") +
                "; client console: " + (OptionsMultiplayer.allowClientConsoleCommands ? "allowed" : "blocked") +
                "; revive hold: " + OptionsMultiplayer.reviveHoldSeconds + "s; respawn wait: " + OptionsMultiplayer.manualRespawnSeconds +
                "s; respawn: " + (OptionsMultiplayer.requireLocalGroupWipe ? "local party wipe, nearest settlement (exterior radius " +
                    OptionsMultiplayer.groupWipeExteriorRadiusMeters + " m)" : OptionsMultiplayer.nearestSanctuaryRespawn ? "nearest settlement" :
                    OptionsMultiplayer.respawnOutsideDungeon ? "outside dungeon" : "inside dungeon") +
                (OptionsMultiplayer.sanctuaryHealingFeeEnabled && (OptionsMultiplayer.requireLocalGroupWipe || OptionsMultiplayer.nearestSanctuaryRespawn)
                    ? "; settlement fee: " + OptionsMultiplayer.sanctuaryGoldPerLevel + " gold/level" : "")
        };
    }
    public void PublishNow()
    {
        if (!NetworkServer.active) return;
        bool isSteam = coordinator.SelectedMode == MultiplayerManager.ConnectionMode.Steam;
        bool playerLobby = isSteam && !DfuDedicatedServerOptions.Requested;
        if (!playerLobby && !sessionPublic && !sessionLan) return;
        int players = CoopPlayerRoster.ReadServerPlayers().Length;
        var value = MakeDetails();
        var row = new ServerListing { name = settings.name,
            transport = isSteam ? "Steam" : "KCP",
            build = ServerBrowserModels.Build, protocol = ServerBrowserModels.Protocol,
            players = players, limit = manager.maxConnections, dedicated = DfuDedicatedServerOptions.Requested,
            password = !string.IsNullOrEmpty(auth.ServerPassword), mode = value.policy.mode,
            revision = ServerBrowserModels.Hash(JsonUtility.ToJson(value)) };
        if (!isSteam && sessionLan && Transport.activeTransport is kcp2k.KcpTransport kcp)
            lan.Publish(row, kcp.Port);
        else if (playerLobby && lobby != null)
        {
            bool published = steam.Publish(lobby.CurrentLobbyId, row, value);
            if (lobby.CurrentLobbyId.m_SteamID != 0)
            {
                bool accepted = SteamMatchmaking.SetLobbyType(lobby.CurrentLobbyId, sessionPublic && published ? ELobbyType.k_ELobbyTypePublic : ELobbyType.k_ELobbyTypeFriendsOnly);
                lobbyListed = sessionPublic && published && accepted;
            }
        }
        else if (sessionPublic)
        {
            gameServers.Publish(row, value);
            steam.PublishServerLobby(row, value, gamePort);
        }
    }
    void Update()
    {
        if (wasServer && !NetworkServer.active)
        {
            lan.StopAdvertising();
            steam.StopServerLobby();
            gameServers.StopHosting();
        }
        if (!wasServer && NetworkServer.active) nextPublish = 0;
        if (NetworkServer.active && Time.unscaledTime >= nextRosterPublish)
        {
            nextRosterPublish = Time.unscaledTime + 1;
            CoopPlayerRoster.Publish(manager.maxConnections);
        }
        if (playersOpen && !NetworkClient.active) Close();
        if (NetworkServer.active && Time.unscaledTime >= nextPublish)
        {
            nextPublish = Time.unscaledTime + 5;
            try { PublishNow(); } catch (Exception ex) { SetError(ex.Message); }
            if (sessionPublic && DfuSteamGameServer.Initialized && !SteamGameServer.BLoggedOn() &&
                !listingDelayReported && Time.unscaledTime >= listingDeadline)
            {
                listingDelayReported = true;
                SetError("Steam game-server logon is pending. Public discovery is unavailable until Steam connects.");
            }
        }
        wasServer = NetworkServer.active;
    }
    public void BeginGameServer(ushort port)
    {
        var fizzy = GetComponent<Mirror.FizzySteam.FizzySteamworks>();
        if (fizzy == null) throw new InvalidOperationException("Missing Steam transport configuration.");
        gameServers.Begin(fizzy.SteamAppID, port, settings, DfuDedicatedServerOptions.Requested);
        gamePort = port;
        listingDeadline = Time.unscaledTime + 30;
        listingDelayReported = false;
    }
    public void StartPlayerHost()
    {
        if (DfuDedicatedServerOptions.Requested || NetworkServer.active || NetworkClient.active || (lobby != null && lobby.IsBusy)) return;
        bool steamMode = coordinator.SelectedMode == MultiplayerManager.ConnectionMode.Steam;
        if (steamMode && !coordinator.PrepareSteamTransport())
        { DaggerfallUI.MessageBox("Open Steam to host a Steam game."); return; }
        if (!PrepareHost()) { DaggerfallUI.MessageBox(status); return; }
        sessionPublic = steamMode && settings.listed;
        sessionLan = !steamMode && settings.showInLanBrowser;
        lobbyListed = false;
        try
        {
            // Also retire the previous listing when a host restarts between two Update calls.
            steam?.StopServerLobby();
            lan?.StopAdvertising();
            if (DfuSteamGameServer.Initialized) gameServers.StopHosting();
            if (steamMode)
                coordinator.HostSteam();
            else if (coordinator.PrepareDirectIPTransport())
            {
                manager.StartHost();
                if (!NetworkServer.active) throw new InvalidOperationException("KCP host did not start.");
            }
            if (Visible && (NetworkServer.active || (lobby != null && lobby.IsBusy))) Close();
        }
        catch (Exception ex)
        {
            if (NetworkServer.active) manager.StopHost();
            gameServers.StopHosting();
            SetError(ex.Message);
            DaggerfallUI.MessageBox(ex.Message);
        }
    }
    bool JoinSteamServer(string value)
    {
        ulong id;
        if (NetworkServer.active || NetworkClient.active || (lobby != null && lobby.IsBusy)) return false;
        if (!ulong.TryParse(value.Trim(), out id) || !new CSteamID(id).IsValid() || !new CSteamID(id).BGameServerAccount())
        { SetError("Enter the Steam server ID shown in the dedicated server log."); return false; }
        if (!coordinator.PrepareSteamTransport()) { SetError("Open Steam before connecting by Steam ID."); return false; }
        manager.networkAddress = id.ToString();
        manager.StartClient();
        return true;
    }
    void Join()
    {
        if (selected == null || NetworkServer.active || NetworkClient.active) return;
        if (details == null)
        {
            if (!allowJoinWithoutPreview) return;
        }
        else
        {
            compatibility = details.CheckLocal();
            if (compatibility != null) { status = compatibility; return; }
        }
        if (selected.gameServer && selected.transport == "Steam")
        {
            auth.JoinPassword = password;
            if (!JoinSteamServer(selected.id)) { auth.JoinPassword = ""; return; }
        }
        else if (selected.transport == "Steam")
        {
            ulong id;
            if (!ulong.TryParse(selected.id, out id) || lobby == null) return;
            if (!lobby.JoinApproved(new CSteamID(id), password)) { SetError("Could not join the Steam lobby."); return; }
        }
        else
        {
            Uri endpoint;
            if (!MultiplayerManager.TryParseDirectClientUri(selected.address, out endpoint))
            { SetError("Invalid server endpoint."); return; }
            if (!coordinator.PrepareDirectIPTransport()) return;
            auth.JoinPassword = password;
            manager.StartClient(endpoint);
        }
        Close();
    }
    void Open()
    {
        if (!Visible)
        {
            gameUiWasEnabled = DaggerfallUI.Instance.enabled;
            DaggerfallUI.Instance.enabled = false;
        }
        Visible = true;
    }
    internal void Close()
    {
        if (Visible) DaggerfallUI.Instance.enabled = gameUiWasEnabled;
        Visible = false;
        lan?.StopScan();
        hostingDraft = null;
        playersOpen = false;
        kickSelection = null;
        ClearSelection();
    }
    void RebuildFavorites()
    {
        favoriteRows.Clear();
        foreach (var row in rows)
        {
            if ((row.discoveredBy & ServerDiscoverySource.SteamFavorites) != 0 ||
                favorites.servers.Exists(saved => SteamGameServerDirectory.SameServer(saved, row)))
                favoriteRows.Add(row);
        }
        foreach (var saved in favorites.servers)
        {
            if (saved.transport != "Steam") continue;
            if (favoriteRows.Exists(row => SteamGameServerDirectory.SameServer(row, saved))) continue;
            saved.discoveredBy = ServerDiscoverySource.None;
            favoriteRows.Add(saved);
        }
        ClearHiddenSelection();
    }
    void ToggleFavorite()
    {
        if (selected == null) return;
        var found = favorites.servers.Find(row => SteamGameServerDirectory.SameServer(row, selected));
        if (found != null) favorites.servers.Remove(found);
        else if (favorites.servers.Count < 100) favorites.servers.Add(selected);
        RebuildFavorites();
        try
        {
            Directory.CreateDirectory(ServerBrowserSettings.DefaultDirectory);
            File.WriteAllText(Path.Combine(ServerBrowserSettings.DefaultDirectory, "ServerFavorites.json"), JsonUtility.ToJson(favorites, true));
        }
        catch (Exception ex) { SetError(ex.Message); }
    }
    void OnGUI()
    {
        if (DfuDedicatedServerOptions.Requested) return;
        if (menuVisible && !Visible && !NetworkClient.active && !NetworkServer.active && (lobby == null || !lobby.IsBusy))
        {
            if (GUI.Button(new Rect(Screen.width - 210, 12, 195, 32), "Server Browser"))
            { Open(); lanTab = !SteamManager.Initialized; Refresh(); }
            if (GUI.Button(new Rect(Screen.width - 210, 49, 195, 32), "Hosting settings"))
                OpenHostingSettings(true);
            if (coordinator.SelectedMode == MultiplayerManager.ConnectionMode.Steam && SteamManager.Initialized)
            {
                bool listed = GUI.Toggle(new Rect(Screen.width - 210, 86, 195, 22), settings.listed, SteamVisibilityLabel);
                if (listed != settings.listed) SaveMenuVisibility(forSteam: true, listed: listed);
            }
        }
        if (menuVisible && !Visible && NetworkClient.isConnected &&
            GUI.Button(new Rect(Screen.width - 210, 52, 195, 32), "Players"))
        { Open(); playersOpen = true; status = ""; }
        if (menuVisible && NetworkServer.active && sessionPublic)
        {
            bool lobbyOnline = lobbyListed || steam.LobbyListed;
            string message = lobbyOnline ? "Public Steam lobby listed." : gameServers.Submitted ?
                "Steam game-server listing submitted." : "Public listing pending on Steam.";
            GUI.Label(new Rect(Screen.width - 285, 12, 275, 42), message, GUI.skin.label);
        }
        if (!Visible || !menuVisible) return;
        if (textStyle == null) textStyle = new GUIStyle(GUI.skin.label) { wordWrap = true, richText = false };
        if (buttonStyle == null) buttonStyle = new GUIStyle(GUI.skin.button) { richText = false, alignment = TextAnchor.MiddleLeft };
        int depth = GUI.depth;
        GUI.depth = -9000;
        float width = Mathf.Min(1000, Screen.width - 16), height = Mathf.Min(700, Screen.height - 16);
        GUILayout.BeginArea(new Rect((Screen.width - width) / 2, (Screen.height - height) / 2, width, height), GUI.skin.box);
        GUILayout.BeginHorizontal();
        if (playersOpen)
            GUILayout.Label("Players");
        else if (hostingDraft != null && hostingFromMenu)
            GUILayout.Label("Hosting settings");
        else
        {
            if (GUILayout.Button("Internet (requires Steam)")) OpenSearch(false);
            if (GUILayout.Button("LAN")) OpenSearch(true);
            if (GUILayout.Button("Hosting settings") && hostingDraft == null) OpenHostingSettings(false);
        }
        if (GUILayout.Button("Close")) Close();
        GUILayout.EndHorizontal();
        if (Visible)
        {
            if (playersOpen) DrawPlayers();
            else if (hostingDraft != null) DrawHosting();
            else DrawBrowser(height);
        }
        GUILayout.Label(status, textStyle);
        GUILayout.EndArea();
        GUI.depth = depth;
    }
    void OpenSearch(bool local)
    {
        bool changed = lanTab != local || hostingDraft != null;
        hostingDraft = null;
        lanTab = local;
        if (changed)
        {
            ClearSelection();
            nextRefresh = 0;
        }
        if (!local) lan.StopScan();
        Refresh();
    }
    void DrawPlayers()
    {
        bool isHost = NetworkServer.active;
        var roster = isHost ? CoopPlayerRoster.ReadServerPlayers() : CoopPlayerRoster.ClientPlayers;
        int limit = isHost ? manager.maxConnections : CoopPlayerRoster.ClientLimit;
        GUILayout.Label(limit > 0 ? roster.Length + "/" + limit + " players" : "Waiting for the server roster.", textStyle);
        if (isHost && kickSelection.HasValue)
        {
            var player = kickSelection.Value;
            GUILayout.BeginHorizontal();
            GUILayout.Label("Disconnect " + player.name + " (#" + player.id + ")?", textStyle);
            if (GUILayout.Button("Kick player"))
            {
                status = CoopPlayerRoster.Kick(player.id) ? "Player kicked." : "That player has already disconnected.";
                kickSelection = null;
            }
            if (GUILayout.Button("Cancel")) kickSelection = null;
            GUILayout.EndHorizontal();
        }
        playerScroll = GUILayout.BeginScrollView(playerScroll);
        foreach (var player in roster)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(player.name + (player.host ? " (Host)" : isHost ? " (#" + player.id + ")" : ""), textStyle);
            if (isHost && !player.host && GUILayout.Button("Kick", GUILayout.Width(80))) kickSelection = player;
            GUILayout.EndHorizontal();
        }
        GUILayout.EndScrollView();
    }
    void OpenHostingSettings(bool fromMenu)
    {
        Open();
        lan?.StopScan();
        ClearSelection();
        hostingFromMenu = fromMenu;
        hostingDraft = settings.Copy();
        maxPlayers = hostingDraft.maxPlayers.ToString();
        hostScroll = Vector2.zero;
        status = "";
    }
    void DrawHosting()
    {
        hostScroll = GUILayout.BeginScrollView(hostScroll);
        GUILayout.Label("Host mode: " + coordinator.GetSelectedModeDisplayName());
        if (GUILayout.Button("Switch Steam / KCP"))
        {
            if (coordinator.SelectedMode == MultiplayerManager.ConnectionMode.Steam) coordinator.SelectDirectIPMode();
            else coordinator.SelectSteamMode();
        }
        bool steamSelected = coordinator.SelectedMode == MultiplayerManager.ConnectionMode.Steam;
        if (steamSelected)
            hostingDraft.listed = GUILayout.Toggle(hostingDraft.listed, SteamVisibilityLabel);
        else
            hostingDraft.showInLanBrowser = GUILayout.Toggle(hostingDraft.showInLanBrowser, LanVisibilityLabel);
        GUILayout.Label("Server name");
        hostingDraft.name = GUILayout.TextField(hostingDraft.name, 80);
        GUILayout.Label("Description");
        hostingDraft.description = GUILayout.TextArea(hostingDraft.description, 1000);
        GUILayout.Label("Player limit (includes you when hosting)");
        maxPlayers = GUILayout.TextField(maxPlayers, 3);
        GUILayout.Label("Password (empty = open)");
        hostingDraft.password = GUILayout.PasswordField(hostingDraft.password, '*', 128);
        bool exact = GUILayout.Toggle(auth.ListenHostExact, "Exact active mod list and versions (off = Relaxed + rules)");
        if (exact != auth.ListenHostExact) auth.SetListenHostExact(exact);
        if (GUILayout.Button("Save settings")) SaveSettings();
        string hostLabel = steamSelected
            ? (hostingDraft.listed ? "Host publicly (Steam)" : "Host privately (Steam)")
            : "Host (Direct IP)";
        if (GUILayout.Button(hostLabel) && SaveSettings()) StartPlayerHost();
        GUILayout.EndScrollView();
    }
    internal void DrawLanVisibilityOption()
    {
        bool listed = GUILayout.Toggle(settings.showInLanBrowser, LanVisibilityLabel);
        if (listed != settings.showInLanBrowser) SaveMenuVisibility(forSteam: false, listed: listed);
    }
    void SaveMenuVisibility(bool forSteam, bool listed)
    {
        var updated = settings.Copy();
        if (forSteam) updated.listed = listed;
        else updated.showInLanBrowser = listed;
        if (!SaveHostSettings(updated)) DaggerfallUI.MessageBox("Could not save the hosting setting. " + status);
    }
    bool SaveSettings()
    {
        int count;
        if (!int.TryParse(maxPlayers, out count)) { status = "Enter a player limit from 1 to 250."; return false; }
        hostingDraft.maxPlayers = count;
        if (!SaveHostSettings(hostingDraft.Copy())) return false;
        status = "Settings saved.";
        return true;
    }
    bool SaveHostSettings(CoopHostBrowserSettings updated)
    {
        try
        {
            updated.Save(settingsDirectory);
            settings = updated;
            return true;
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
            return false;
        }
    }
    void DrawBrowser(float height)
    {
        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Refresh", GUILayout.Width(90))) Refresh();
        bool showFavorites = lanTab ? favoritesOnly : GUILayout.Toggle(favoritesOnly, "Favorites", GUILayout.Width(100));
        GUILayout.Label("Search", GUILayout.Width(50));
        string newSearch = GUILayout.TextField(search, 80);
        if (showFavorites != favoritesOnly || newSearch != search)
        {
            favoritesOnly = showFavorites;
            search = newSearch;
            ClearHiddenSelection();
        }
        GUILayout.EndHorizontal();
        if (!lanTab) manualJoin = GUILayout.Toggle(manualJoin, "Join a Steam dedicated server by ID");
        if (!lanTab && manualJoin)
        {
            GUILayout.BeginHorizontal();
            manualSteamId = GUILayout.TextField(manualSteamId, 20);
            if (GUILayout.Button("Connect by ID", GUILayout.Width(120)) && JoinSteamServer(manualSteamId)) Close();
            GUILayout.EndHorizontal();
        }
        GUILayout.Label("Name | Type | Players | Build | Mods | Access", textStyle);
        listScroll = GUILayout.BeginScrollView(listScroll, GUILayout.Height(Mathf.Max(80, height * 0.24f)));
        var visibleRows = VisibleRows();
        foreach (var row in visibleRows)
        {
            if (!MatchesSearch(row)) continue;
            string info = row.steamDirectoryOnly && row.limit == 0 ? " | ? | ? | ? | ?" : " | " + row.players + "/" + row.limit +
                " | " + row.build + " | " + row.mode + " | " + (row.password ? "Password" : "Open");
            if (GUILayout.Button(row.name + (row.dedicated ? " | Dedicated" : " | Player host") + info, buttonStyle)) Select(row);
        }
        GUILayout.EndScrollView();
        detailScroll = GUILayout.BeginScrollView(detailScroll);
        GUILayout.Label(detailsText, textStyle);
        GUILayout.EndScrollView();
        GUILayout.BeginHorizontal();
        GUI.enabled = selected != null;
        bool savedInGame = selected != null && favorites.servers.Exists(row => SteamGameServerDirectory.SameServer(row, selected));
        if (!lanTab && GUILayout.Button(savedInGame ? "Remove DFU favorite" : "Save DFU favorite")) ToggleFavorite();
        if (!lanTab && GUILayout.Button("Copy mod checklist")) GUIUtility.systemCopyBuffer = detailsText;
        if (!lanTab && GUILayout.Button("Reload details") && selected != null)
        { cache.Clear(); Select(selected); }
        GUI.enabled = true;
        GUILayout.EndHorizontal();
        GUILayout.BeginHorizontal();
        GUI.enabled = selected != null;
        GUILayout.Label("Password", GUILayout.Width(80)); password = GUILayout.PasswordField(password, '*', 128);
        GUI.enabled = selected != null && (details != null ? compatibility == null : allowJoinWithoutPreview) && !NetworkClient.active && !NetworkServer.active;
        bool skipPreview = allowJoinWithoutPreview && !lanTab;
        if (GUILayout.Button(skipPreview ? "Join without preview" : "Join", GUILayout.Width(skipPreview ? 160 : 100))) Join();
        GUI.enabled = true;
        GUILayout.EndHorizontal();
        string summary = compatibility;
        if (details != null)
        {
            if (summary == null)
                summary = "Compatible. Server checks again when joining.";
            else
            {
                int lineEnd = summary.IndexOf('\n');
                if (lineEnd >= 0)
                    summary = summary.Substring(0, lineEnd).TrimEnd(':') + ". See details above.";
            }
        }
        GUILayout.Label(summary, textStyle);
    }
}
