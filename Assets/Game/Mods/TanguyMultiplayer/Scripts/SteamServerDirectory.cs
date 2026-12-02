using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Mirror;
using Steamworks;
using UnityEngine;

// Lobby discovery and previews. The browser chooses the transport when the player joins.
public sealed class SteamServerDirectory : MonoBehaviour
{
    public event Action<ServerListing[]> Results;
    public event Action<string, ServerListing, ServerDetails> Details;
    public event Action<string> Error;
    CallResult<LobbyMatchList_t> search;
    Callback<LobbyDataUpdate_t> data;
    readonly Dictionary<ulong, float> requested = new Dictionary<ulong, float>();
    bool searching;
    float searchDeadline;
    const int ChunkSize = 2000;
    const int MaxChunks = 64;
    const string Prefix = "dfuc_";
    string lastRevision = "";
    ulong publishedLobby;
    bool ownsSteamClient;
    public bool LobbyListed { get; private set; }
    string listingStatus;
    CSteamID advertisingLobby;
    CallResult<LobbyCreated_t> createListing;
    float nextListingAttempt;

    bool Initialize()
    {
        if (!SteamManager.Initialized) { Fail("Steam is unavailable."); return false; }
        if (search == null) search = CallResult<LobbyMatchList_t>.Create(OnResults);
        if (data == null) data = Callback<LobbyDataUpdate_t>.Create(OnData);
        return true;
    }
    void Fail(string message) { if (Error != null) Error(message); }
    public void Refresh()
    {
        if (!Initialize() || searching) return;
        SteamMatchmaking.AddRequestLobbyListStringFilter(Prefix + "game", ServerBrowserModels.GameKey, ELobbyComparison.k_ELobbyComparisonEqual);
        SteamMatchmaking.AddRequestLobbyListDistanceFilter(ELobbyDistanceFilter.k_ELobbyDistanceFilterWorldwide);
        SteamMatchmaking.AddRequestLobbyListResultCountFilter(50);
        searching = true;
        searchDeadline = Time.unscaledTime + 20;
        search.Set(SteamMatchmaking.RequestLobbyList());
    }
    void OnResults(LobbyMatchList_t result, bool failed)
    {
        searching = false;
        if (failed) { Fail("Steam server search failed."); return; }
        var rows = new List<ServerListing>();
        for (int i = 0; i < Math.Min(50, result.m_nLobbiesMatching); i++)
        {
            var id = SteamMatchmaking.GetLobbyByIndex(i);
            if (SteamMatchmaking.GetLobbyData(id, Prefix + "game") != ServerBrowserModels.GameKey) continue;
            try
            {
                var row = ReadListing(id);
                if (row != null) rows.Add(row);
            }
            catch (Exception) { /* Ignore unrelated or malformed shared-AppID lobbies. */ }
        }
        if (Results != null) Results(rows.ToArray());
    }
    static ServerListing ReadListing(CSteamID lobbyId)
    {
        string json = SteamMatchmaking.GetLobbyData(lobbyId, Prefix + "summary");
        if (string.IsNullOrEmpty(json) || json.Length > 7000) return null;
        return LobbyListing(lobbyId, JsonUtility.FromJson<ServerListing>(json));
    }
    static ServerListing LobbyListing(CSteamID lobbyId, ServerListing row)
    {
        if (row == null || (row.name ?? "").Length > 80) return null;
        row.listingLobby = lobbyId.ToString();
        row.discoveredBy = ServerDiscoverySource.SteamLobby;
        row.queryIP = 0;
        row.queryPort = 0;
        if (row.gameServer)
        {
            ulong number;
            if ((!row.dedicated && row.transport != "KCP") || !ulong.TryParse(row.id, out number)) return null;
            var server = new CSteamID(number);
            if (!server.IsValid() || !server.BGameServerAccount()) return null;
            if (row.transport == "KCP") return ValidKcpAddress(row.address) ? row : null;
        }
        else
        {
            if (row.dedicated) return null;
            row.id = lobbyId.ToString();
        }
        if (row.transport != "Steam") return null;
        row.address = "";
        return row;
    }
    static bool ValidKcpAddress(string address)
    {
        Uri endpoint;
        IPAddress ip;
        if (string.IsNullOrEmpty(address) || address.Length > 30 ||
            !MultiplayerManager.TryParseDirectClientUri(address, out endpoint) || endpoint.Port < 1 ||
            !IPAddress.TryParse(endpoint.Host, out ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            address != ip + ":" + endpoint.Port) return false;
        var b = ip.GetAddressBytes();
        return b[0] > 0 && b[0] < 224 && b[0] != 10 && b[0] != 127 &&
            !(b[0] == 169 && b[1] == 254) && !(b[0] == 192 && b[1] == 168) &&
            !(b[0] == 172 && b[1] >= 16 && b[1] <= 31) && !(b[0] == 100 && b[1] >= 64 && b[1] <= 127);
    }
    public void CancelInspection() { requested.Clear(); }
    public void Inspect(string value)
    {
        ulong id;
        if (!Initialize() || !ulong.TryParse(value, out id) || id == 0) return;
        requested[id] = Time.unscaledTime + 15;
        if (!SteamMatchmaking.RequestLobbyData(new CSteamID(id)))
        { requested.Remove(id); Fail("Steam lobby is no longer available."); }
    }
    void OnData(LobbyDataUpdate_t update)
    {
        if (!requested.ContainsKey(update.m_ulSteamIDLobby) || update.m_ulSteamIDLobby != update.m_ulSteamIDMember) return;
        var id = new CSteamID(update.m_ulSteamIDLobby);
        if (update.m_bSuccess == 0) { requested.Remove(update.m_ulSteamIDLobby); Fail("Could not read Steam server details."); return; }
        try
        {
            if (SteamMatchmaking.GetLobbyData(id, Prefix + "game") != ServerBrowserModels.GameKey)
                throw new FormatException("This lobby does not publish DFU Co-op browser details. Both peers need the browser build.");
            var row = ReadListing(id);
            if (row == null) throw new FormatException("Invalid or expired Steam lobby listing.");
            int count;
            if (!int.TryParse(SteamMatchmaking.GetLobbyData(id, Prefix + "parts"), out count) || count < 1 || count > MaxChunks)
                throw new FormatException("Invalid Steam mod manifest size.");
            var text = new StringBuilder();
            for (int i = 0; i < count; i++)
            {
                string part = SteamMatchmaking.GetLobbyData(id, Prefix + "part" + i);
                if (part.Length > ChunkSize) throw new FormatException("Oversized Steam mod details.");
                text.Append(part);
            }
            string json = text.ToString();
            string revision = SteamMatchmaking.GetLobbyData(id, Prefix + "revision");
            // Updates can arrive between individual metadata writes. Do not accept a torn snapshot.
            if (ServerBrowserModels.Hash(json) != revision) return; // wait for the completed update or timeout
            var details = JsonUtility.FromJson<ServerDetails>(json);
            if (details == null) throw new FormatException("Missing server details.");
            details.CheckLocal(); // validate policy shape before showing remote text
            requested.Remove(update.m_ulSteamIDLobby);
            if (Details != null) Details(id.ToString(), row, details);
        }
        catch (Exception ex) { requested.Remove(update.m_ulSteamIDLobby); Fail(ex.Message); }
    }
    public bool Publish(CSteamID id, ServerListing row, ServerDetails details)
    {
        if ((!ownsSteamClient && !SteamManager.Initialized) || id.m_SteamID == 0) return false;
        string json = JsonUtility.ToJson(details);
        int count = (json.Length + ChunkSize - 1) / ChunkSize;
        if (count > MaxChunks || Encoding.UTF8.GetByteCount(json) > ServerBrowserModels.MaxDetailsBytes)
        { Fail("Mod list is too large to advertise on Steam."); return false; }
        string revision = ServerBrowserModels.Hash(json);
        bool ok = true;
        if (lastRevision != revision || publishedLobby != id.m_SteamID)
        {
            for (int i = 0; i < count; i++)
                ok &= SteamMatchmaking.SetLobbyData(id, Prefix + "part" + i, json.Substring(i * ChunkSize, Math.Min(ChunkSize, json.Length - i * ChunkSize)));
            ok &= SteamMatchmaking.SetLobbyData(id, Prefix + "parts", count.ToString());
            ok &= SteamMatchmaking.SetLobbyData(id, Prefix + "revision", revision);
            if (ok) { lastRevision = revision; publishedLobby = id.m_SteamID; }
        }
        row.revision = revision;
        ok &= SteamMatchmaking.SetLobbyData(id, Prefix + "summary", JsonUtility.ToJson(row));
        ok &= SteamMatchmaking.SetLobbyData(id, Prefix + "game", ServerBrowserModels.GameKey);
        // Players connect directly to an advertised game server. Its discovery lobby stays visible at capacity.
        ok &= SteamMatchmaking.SetLobbyJoinable(id, row.gameServer || row.players < row.limit);
        return ok;
    }
    public void PublishServerLobby(ServerListing row, ServerDetails details, ushort gamePort)
    {
        if (!NetworkServer.active || (!row.dedicated && row.transport != "KCP")) return;
        if (!DfuSteamGameServer.Initialized || !SteamGameServer.BLoggedOn())
        {
            StopServerLobby();
            return;
        }
        if (Time.unscaledTime < nextListingAttempt) return;
        if (DfuDedicatedServerOptions.Requested && !ownsSteamClient)
        {
            nextListingAttempt = Time.unscaledTime + 30;
            if (!SteamAPI.IsSteamRunning() || !SteamAPI.Init())
            {
                ReportListing("Steam game server is online. Desktop Steam is unavailable for lobby advertising. Retrying.");
                return;
            }
            ownsSteamClient = true;
        }
        if (!DfuDedicatedServerOptions.Requested && !SteamManager.Initialized)
        {
            nextListingAttempt = Time.unscaledTime + 30;
            ReportListing("KCP is running. Start DFU with Steam signed in to advertise a player-host lobby.");
            return;
        }
        if (!SteamUser.BLoggedOn() || SteamUtils.GetAppID() != SteamGameServerUtils.GetAppID())
        {
            StopServerLobby();
            nextListingAttempt = Time.unscaledTime + 30;
            ReportListing("Lobby advertising needs a signed-in Steam client using the server App ID. Retrying.");
            return;
        }
        row.id = SteamGameServer.GetSteamID().ToString();
        row.gameServer = true;
        if (row.transport == "KCP")
        {
            var ip = SteamGameServer.GetPublicIP();
            row.address = ip.IsSet() ? ip.ToString() + ":" + gamePort : "";
            if (!ValidKcpAddress(row.address))
            {
                StopServerLobby();
                nextListingAttempt = Time.unscaledTime + 30;
                ReportListing("Waiting for Steam to report a public IPv4 address for the KCP listing.");
                return;
            }
        }
        if (advertisingLobby.m_SteamID != 0 && SteamMatchmaking.GetLobbyOwner(advertisingLobby) != SteamUser.GetSteamID())
        {
            SteamMatchmaking.LeaveLobby(advertisingLobby);
            advertisingLobby = CSteamID.Nil;
            LobbyListed = false;
        }
        if (advertisingLobby.m_SteamID == 0)
        {
            // Create privately. Only make the listing public after the summary and manifest are ready.
            if (createListing != null)
            {
                StopServerLobby();
                ReportListing("Steam lobby creation timed out. Retrying.");
            }
            else
            {
                var pending = SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypePrivate, 2);
                if (pending == SteamAPICall_t.Invalid) ReportListing("Steam declined the lobby request. Retrying.");
                else
                {
                    var request = CallResult<LobbyCreated_t>.Create();
                    createListing = request;
                    request.Set(pending, (result, failed) => OnListingCreated(request, result, failed));
                }
            }
            nextListingAttempt = Time.unscaledTime + 30;
            return;
        }
        bool ready = Publish(advertisingLobby, row, details);
        if (ready && !LobbyListed)
            LobbyListed = SteamMatchmaking.SetLobbyType(advertisingLobby, ELobbyType.k_ELobbyTypePublic);
        else if (!ready)
        {
            if (LobbyListed) SteamMatchmaking.SetLobbyType(advertisingLobby, ELobbyType.k_ELobbyTypePrivate);
            LobbyListed = false;
        }
        string hostType = row.dedicated ? "dedicated" : "player-host";
        ReportListing(LobbyListed ? "Public " + hostType + " lobby listed on Steam (" + row.transport + ")." :
            "Steam lobby metadata is pending.");
    }
    void ReportListing(string message)
    {
        if (message == listingStatus) return;
        listingStatus = message;
        Debug.Log("[DFUSteam] " + message);
    }
    void OnListingCreated(CallResult<LobbyCreated_t> request, LobbyCreated_t result, bool failed)
    {
        request.Dispose();
        bool created = !failed && result.m_eResult == EResult.k_EResultOK;
        var id = new CSteamID(result.m_ulSteamIDLobby);
        if (!ReferenceEquals(request, createListing))
        {
            // A stopped KCP host may still receive the result on the player's shared Steam session.
            if (created) SteamMatchmaking.LeaveLobby(id);
            return;
        }
        createListing = null;
        if (!created)
        {
            ReportListing("Steam lobby creation failed (" + result.m_eResult + "). Retrying.");
            return;
        }
        advertisingLobby = id;
        nextListingAttempt = 0;
    }
    public void StopServerLobby()
    {
        if (ownsSteamClient && createListing != null) createListing.Dispose();
        createListing = null;
        if (advertisingLobby.m_SteamID != 0 && (ownsSteamClient || SteamManager.Initialized))
        {
            if (SteamMatchmaking.GetLobbyOwner(advertisingLobby) == SteamUser.GetSteamID())
            {
                SteamMatchmaking.SetLobbyJoinable(advertisingLobby, false);
                SteamMatchmaking.DeleteLobbyData(advertisingLobby, Prefix + "game");
                SteamMatchmaking.SetLobbyType(advertisingLobby, ELobbyType.k_ELobbyTypePrivate);
            }
            SteamMatchmaking.LeaveLobby(advertisingLobby);
        }
        advertisingLobby = CSteamID.Nil;
        if (LobbyListed) listingStatus = null;
        LobbyListed = false;
        if (ownsSteamClient)
        {
            ownsSteamClient = false;
            SteamAPI.Shutdown();
        }
        nextListingAttempt = 0;
    }
    void Update()
    {
        if (ownsSteamClient) SteamAPI.RunCallbacks();
        if (searching && Time.unscaledTime > searchDeadline)
        { searching = false; search.Cancel(); Fail("Steam search timed out. Try Refresh."); }
        if (requested.Count == 0) return;
        var expired = new List<ulong>();
        foreach (var pair in requested) if (Time.unscaledTime > pair.Value) expired.Add(pair.Key);
        foreach (ulong id in expired) { requested.Remove(id); Fail("Steam server details timed out. Select the server again."); }
    }
    void OnApplicationQuit() { StopServerLobby(); }
    void OnDestroy()
    {
        StopServerLobby();
        if (search != null) search.Dispose();
        if (data != null) data.Dispose();
    }
}
