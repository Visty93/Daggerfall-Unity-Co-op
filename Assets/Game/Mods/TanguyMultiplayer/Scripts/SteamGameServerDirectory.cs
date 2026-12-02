using Mirror;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Steamworks;
using UnityEngine;
using UnityEngine.Networking;

// Each Steam search supplies its own reachable address for the game and query ports.
public sealed class SteamGameServerDirectory : MonoBehaviour
{
    const string Tag = "dfucoop2";
    const int PartSize = 48;
    const int LegacyPartSize = 200;
    const int MaxEncodedChars = 36000;
    const int MaxParts = MaxEncodedChars / PartSize;
    const int MaxSteamLookupsPerRefresh = 8;
    const string SteamAddressLookupUrl = "https://api.steampowered.com/ISteamApps/GetServersAtAddress/v1/?addr=";
    public event Action<ServerListing[]> Results;
    public event Action<ServerListing, ServerDetails> Details;
    public event Action<ServerListing, string, bool> PreviewFailed;
    public event Action<string> Error;
    readonly List<ServerListing> found = new List<ServerListing>();
    readonly SteamDedicatedPreview relayPreview = new SteamDedicatedPreview();
    readonly List<ServerListing> foundByAddress = new List<ServerListing>();
    readonly Queue<servernetadr_t> addressesToLookUp = new Queue<servernetadr_t>();
    readonly HashSet<string> addressesQueued = new HashSet<string>();
    readonly Dictionary<string, string> rules = new Dictionary<string, string>();
    sealed class Search
    {
        public readonly ServerDiscoverySource source;
        public HServerListRequest handle = HServerListRequest.Invalid;
        public string outcome;
        public readonly HashSet<int> accepted = new HashSet<int>();
        public int replies, failed;

        public Search(ServerDiscoverySource source) { this.source = source; }
    }
    readonly Search[] searches = { new Search(ServerDiscoverySource.Internet), new Search(ServerDiscoverySource.LAN),
        new Search(ServerDiscoverySource.SteamFavorites) };
    public string SearchStatus { get; private set; }
    public string InternetStatus { get; private set; }
    public string AddressLookupStatus { get; private set; }
    UnityWebRequest addressLookup;
    UnityWebRequestAsyncOperation addressLookupOperation;
    servernetadr_t lookupAddress;
    uint searchAppId;
    HServerQuery query = HServerQuery.Invalid;
    ISteamMatchmakingServerListResponse listResponse;
    ISteamMatchmakingRulesResponse rulesResponse;
    float listDeadline, queryDeadline;
    int queryGeneration;
    bool resultsChanged;
    ServerListing inspecting;
    ServerListing relayInspecting;
    string publishedRevision;
    bool advertised;
    public bool Submitted { get { return advertised && DfuSteamGameServer.Initialized && SteamGameServer.BLoggedOn(); } }
    CSteamID publishedId;

    public void Begin(string appId, ushort port, ServerBrowserSettings settings, bool dedicated)
    {
        string gameDirectory = "dfucoop";
        if (dedicated)
            gameDirectory = settings.transport == "Steam" ? DfuSteamGameServer.SteamDedicatedDirectory :
                DfuSteamGameServer.KcpDedicatedDirectory;
        DfuSteamGameServer.Open(appId, port, (ushort)settings.queryPort, dedicated, gameDirectory);
        Debug.Log("[DFUSteam] Game-server App ID=" + appId + " game UDP=" + port + " query UDP=" + settings.queryPort);
        publishedRevision = null;
        advertised = false;
    }
    public void StopHosting()
    {
        relayPreview.StopHosting();
        DfuSteamGameServer.Close();
        advertised = false;
        publishedRevision = null;
    }
    public void Publish(ServerListing row, ServerDetails details)
    {
        if (!DfuSteamGameServer.Initialized || !SteamGameServer.BLoggedOn()) return;
        var id = SteamGameServer.GetSteamID();
        if (row.revision != publishedRevision || publishedId != id)
        {
            string encoded = Encode(JsonUtility.ToJson(details));
            int count = (encoded.Length + PartSize - 1) / PartSize;
            if (count > MaxParts)
            {
                SteamGameServer.EnableHeartbeats(false);
                advertised = false;
                Error?.Invoke("Mod preview exceeds the Steam server rules limit. This session is unlisted.");
                return;
            }
            SteamGameServer.ClearAllKeyValues();
            SteamGameServer.SetKeyValue("dfu_id", id.ToString());
            for (int i = 0; i < count; i++)
                SteamGameServer.SetKeyValue("dfu_" + i, encoded.Substring(i * PartSize, Math.Min(PartSize, encoded.Length - i * PartSize)));
            SteamGameServer.SetKeyValue("dfu_parts", count.ToString());
            SteamGameServer.SetKeyValue("dfu_length", encoded.Length.ToString());
            // Small values for the current reader; keep the combined digest for v2 clients.
            SteamGameServer.SetKeyValue("dfu_hash0", row.revision.Substring(0, 32));
            SteamGameServer.SetKeyValue("dfu_hash1", row.revision.Substring(32));
            SteamGameServer.SetKeyValue("dfu_revision", row.revision);
            publishedRevision = row.revision;
            publishedId = id;
        }
        SteamGameServer.SetServerName(row.name);
        SteamGameServer.SetMaxPlayerCount(row.limit);
        SteamGameServer.SetPasswordProtected(row.password);
        SteamGameServer.SetMapName("Iliac Bay");
        SteamGameServer.SetGameTags(string.Join(",", new[] { Tag, row.transport.ToLowerInvariant(), row.dedicated ? "dedicated" : "listen",
            "mode_" + row.mode, "build_" + row.build, "players_" + row.players, "limit_" + row.limit }));
        if (!advertised)
        {
            SteamGameServer.EnableHeartbeats(true);
            SteamGameServer.ForceHeartbeat();
            advertised = true;
            Debug.Log("[DFUSteam] Public listing submitted to Steam.");
        }
        if (row.dedicated) relayPreview.Publish(row, details);
    }
    static string Encode(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > ServerBrowserModels.MaxDetailsBytes) throw new FormatException("Mod preview exceeds the size limit.");
        using (var compressed = new MemoryStream())
        {
            using (var gzip = new GZipStream(compressed, CompressionMode.Compress, true)) gzip.Write(bytes, 0, bytes.Length);
            return Convert.ToBase64String(compressed.ToArray());
        }
    }
    public void Refresh()
    {
        CancelAddressLookups();
        foreach (var search in searches) Release(search);
        found.Clear();
        foundByAddress.Clear();
        resultsChanged = true;
        var app = SteamUtils.GetAppID();
        searchAppId = app.m_AppId;
        var filters = new[] { new MatchMakingKeyValuePair_t { m_szKey = "gametagsand", m_szValue = Tag } };
        listResponse = new ISteamMatchmakingServerListResponse(Responded, Failed, Completed);
        listDeadline = Time.unscaledTime + 25;
        foreach (var search in searches)
        {
            search.accepted.Clear();
            search.replies = search.failed = 0;
            search.outcome = null;
            switch (search.source)
            {
                case ServerDiscoverySource.Internet:
                    search.handle = SteamMatchmakingServers.RequestInternetServerList(app, filters, 1, listResponse);
                    break;
                case ServerDiscoverySource.LAN:
                    search.handle = SteamMatchmakingServers.RequestLANServerList(app, listResponse);
                    break;
                case ServerDiscoverySource.SteamFavorites:
                    // Stored endpoints are queried directly. Check the returned app and Co-op tags locally.
                    search.handle = SteamMatchmakingServers.RequestFavoritesServerList(app, null, 0, listResponse);
                    break;
            }
            if (search.handle == HServerListRequest.Invalid)
            {
                search.outcome = "unavailable";
                Debug.LogWarning("[ServerBrowser] Could not start " + SourceName(search.source) + " search.");
            }
        }
        UpdateStatus();
    }
    Search FindSearch(HServerListRequest handle)
    {
        if (handle == HServerListRequest.Invalid) return null;
        foreach (var search in searches) if (search.handle == handle) return search;
        return null;
    }
    void Completed(HServerListRequest handle, EMatchMakingServerResponse result)
    {
        var search = FindSearch(handle);
        if (search != null) search.outcome = result.ToString();
    }
    void Failed(HServerListRequest handle, int index)
    {
        var search = FindSearch(handle);
        if (search == null) return;
        search.failed++;
        if (search.source != ServerDiscoverySource.Internet || addressesQueued.Count >= MaxSteamLookupsPerRefresh ||
            index < 0 || index >= SteamMatchmakingServers.GetServerCount(handle)) return;
        var item = SteamMatchmakingServers.GetServerDetails(handle, index);
        if (item == null || item.m_NetAdr.GetIP() == 0 ||
            item.m_NetAdr.GetQueryPort() == 0 || item.m_NetAdr.GetQueryPort() == 65535) return;
        string endpoint = item.m_NetAdr.GetQueryAddressString();
        if (!addressesQueued.Add(endpoint)) return;
        Debug.Log("[ServerBrowser] No Internet query reply from " + endpoint);
        addressesToLookUp.Enqueue(item.m_NetAdr);
    }
    void Responded(HServerListRequest handle, int index)
    {
        var search = FindSearch(handle);
        if (search == null) return;
        search.replies++;
        var item = SteamMatchmakingServers.GetServerDetails(handle, index);
        var row = ReadRow(item, SteamUtils.GetAppID().m_AppId);
        if (row == null) return;
        search.accepted.Add(index);
        Merge(row, search.source);
        resultsChanged = true;
    }
    static ServerListing ReadRow(gameserveritem_t item, uint appId)
    {
        if (item == null || item.m_nAppID != appId) return null;
        var tags = new HashSet<string>(item.GetGameTags().Split(','), StringComparer.OrdinalIgnoreCase);
        string build = TagValue(tags, "build_");
        string mode = TagValue(tags, "mode_");
        int players, limit;
        if (!tags.Contains(Tag) || tags.Contains("steam") == tags.Contains("kcp") ||
            tags.Contains("dedicated") == tags.Contains("listen") || build.Length == 0 || mode.Length == 0 ||
            !int.TryParse(TagValue(tags, "players_"), out players) || !int.TryParse(TagValue(tags, "limit_"), out limit) ||
            players < 0 || limit < 1 || limit > 1024 || players > limit) return null;
        var net = item.m_NetAdr;
        if (net.GetIP() == 0 || net.GetQueryPort() == 0 || net.GetQueryPort() == 65535) return null;
        // Some list responses omit the server ID. The v2 rules include its Steam ID before Join is enabled.
        string id = item.m_steamID.IsValid() && item.m_steamID.BGameServerAccount()
            ? item.m_steamID.ToString() : "query/" + net.GetQueryAddressString();
        return new ServerListing { id = id, gameServer = true, name = item.GetServerName(),
            transport = tags.Contains("steam") ? "Steam" : "KCP", dedicated = tags.Contains("dedicated"), mode = mode, build = build,
            password = item.m_bPassword, address = net.GetConnectionAddressString(), queryIP = net.GetIP(),
            queryPort = net.GetQueryPort(), players = players, limit = limit };
    }
    void Merge(ServerListing row, ServerDiscoverySource source)
    {
        ServerListing existing = found.Find(x => SameServer(x, row));
        if (existing == null)
        {
            if (found.Count < 750) { row.discoveredBy = source; found.Add(row); }
            return;
        }
        // Prefer the LAN route on this network, then the responding favorite, then the public address.
        if (source == ServerDiscoverySource.LAN ||
            (source == ServerDiscoverySource.SteamFavorites && (existing.discoveredBy & ServerDiscoverySource.LAN) == 0) ||
            existing.discoveredBy == ServerDiscoverySource.Internet)
        {
            existing.address = row.address;
            existing.queryIP = row.queryIP;
            existing.queryPort = row.queryPort;
        }
        if (existing.id.StartsWith("query/") && !row.id.StartsWith("query/")) existing.id = row.id;
        existing.discoveredBy |= source;
    }
    public static bool SameServer(ServerListing a, ServerListing b)
    {
        if (a == null || b == null || a.gameServer != b.gameServer || a.transport != b.transport) return false;
        if (string.IsNullOrEmpty(a.id) || string.IsNullOrEmpty(b.id)) return false;
        if (a.id == b.id) return true;
        return a.gameServer && a.queryIP != 0 && a.queryIP == b.queryIP && a.queryPort == b.queryPort &&
            (a.id.StartsWith("query/") || b.id.StartsWith("query/"));
    }
    public static string SourceName(ServerDiscoverySource source)
    {
        return source.ToString().Replace("SteamFavorites", "Steam Favorites").Replace("SteamLobby", "Steam lobby")
            .Replace("SteamDirectory", "Steam address lookup");
    }

    [Serializable] sealed class AddressLookupEnvelope { public AddressLookupResponse response; }
    [Serializable] sealed class AddressLookupResponse { public bool success; public AddressLookupServer[] servers; }
    [Serializable] sealed class AddressLookupServer
    {
        public string addr;
        public string steamid;
        public string gamedir;
        public uint appid;
        public bool lan;
        public int gameport;
    }

    static ServerListing ReadAddressLookupRow(AddressLookupServer item, uint appId, servernetadr_t candidate)
    {
        if (item == null || item.addr != candidate.GetQueryAddressString() || item.lan || item.appid != appId)
            return null;
        bool steam = item.gamedir == DfuSteamGameServer.SteamDedicatedDirectory;
        if (!steam && (item.gamedir != DfuSteamGameServer.KcpDedicatedDirectory || item.gameport < 1 || item.gameport > 65535))
            return null;
        ulong number;
        if (!ulong.TryParse(item.steamid, out number)) return null;
        var id = new CSteamID(number);
        if (!id.IsValid() || !id.BGameServerAccount()) return null;
        string serverId = id.ToString();
        return new ServerListing
        {
            id = serverId, name = "DFU Co-op dedicated (" + serverId.Substring(Math.Max(0, serverId.Length - 6)) + ")",
            transport = steam ? "Steam" : "KCP", gameServer = true, dedicated = true, steamDirectoryOnly = true,
            address = steam ? "" : servernetadr_t.ToString(candidate.GetIP(), (ushort)item.gameport),
            queryIP = candidate.GetIP(), queryPort = candidate.GetQueryPort(),
            discoveredBy = ServerDiscoverySource.SteamDirectory
        };
    }
    void UpdateAddressLookups()
    {
        if (addressLookup != null && addressLookupOperation.isDone)
        {
            using (var request = addressLookup)
            {
                addressLookup = null;
                addressLookupOperation = null;
                string endpoint = lookupAddress.GetQueryAddressString();
                if (!request.isNetworkError && !request.isHttpError && request.downloadedBytes <= 65536)
                {
                    try
                    {
                        var reply = JsonUtility.FromJson<AddressLookupEnvelope>(request.downloadHandler.text)?.response;
                        int matched = foundByAddress.Count;
                        if (reply != null && reply.success && reply.servers != null)
                            foreach (var item in reply.servers)
                            {
                                var row = ReadAddressLookupRow(item, searchAppId, lookupAddress);
                                if (row != null && !foundByAddress.Exists(existing => SameServer(existing, row)))
                                    foundByAddress.Add(row);
                            }
                        Debug.Log("[ServerBrowser] Steam address lookup for " + endpoint + " found " +
                            (foundByAddress.Count - matched) + " DFU dedicated server(s).");
                    }
                    catch (ArgumentException ex)
                    {
                        Debug.LogWarning("[ServerBrowser] Invalid Steam address lookup response: " + ex.Message);
                    }
                }
                else Debug.LogWarning("[ServerBrowser] Steam address lookup failed for " + endpoint + " (HTTP " + request.responseCode + ").");
                resultsChanged = true;
            }
        }
        if (addressLookup != null || addressesToLookUp.Count == 0) return;
        lookupAddress = addressesToLookUp.Dequeue();
        addressLookup = UnityWebRequest.Get(SteamAddressLookupUrl + Uri.EscapeDataString(lookupAddress.GetQueryAddressString()));
        addressLookup.timeout = 5;
        addressLookup.redirectLimit = 0;
        addressLookupOperation = addressLookup.SendWebRequest();
        resultsChanged = true;
    }
    void CancelAddressLookups()
    {
        addressesToLookUp.Clear();
        addressesQueued.Clear();
        if (addressLookup == null) return;
        addressLookup.Abort();
        addressLookup.Dispose();
        addressLookup = null;
        addressLookupOperation = null;
    }
    void UpdateStatus()
    {
        var summary = new List<string>();
        foreach (var search in searches)
        {
            string count = search.accepted.Count.ToString();
            if (search.outcome == null) count += "…";
            else if (search.outcome == "timeout" || search.outcome == "unavailable" ||
                search.outcome == EMatchMakingServerResponse.eServerFailedToRespond.ToString()) count += " (no response)";
            summary.Add(SourceName(search.source) + " " + count);
        }
        SearchStatus = string.Join("  |  ", summary.ToArray());
        InternetStatus = DescribeInternetSearch(searches[0]);
        AddressLookupStatus = addressLookup != null ? "Checking unanswered entries with Steam…" :
            addressesQueued.Count > 0 ? "Steam address lookup found " + foundByAddress.Count + " dedicated server(s)." : "";
    }
    static string DescribeInternetSearch(Search search)
    {
        if (search.outcome == null || search.accepted.Count > 0) return "";
        if (search.outcome == EMatchMakingServerResponse.eNoServersListedOnMasterServer.ToString())
            return "Steam reported no public listings matching this search.";
        if (search.outcome == "unavailable") return "Steam could not start the Internet search.";
        if (search.outcome == "timeout") return "The Steam Internet search timed out.";
        if (search.replies > 0) return "Internet replies: " + search.replies + ". None passed the Co-op listing checks.";
        if (search.failed > 0) return "Steam returned Internet entries, but none answered the query from this client.";
        if (search.outcome == EMatchMakingServerResponse.eServerFailedToRespond.ToString())
            return "Steam reported no response to the Internet search.";
        return "Steam finished the Internet search without a matching Co-op reply.";
    }
    static string TagValue(HashSet<string> tags, string prefix)
    {
        foreach (string tag in tags) if (tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return tag.Substring(prefix.Length);
        return "";
    }
    public void Inspect(ServerListing row)
    {
        CancelInspection();
        if (row.steamDirectoryOnly)
        {
            if (relayPreview.Connect(row)) relayInspecting = row;
            else PreviewFailed?.Invoke(row, "The server's Steam preview is unavailable.", true);
            return;
        }
        if (!SteamManager.Initialized || row.queryIP == 0 || row.queryPort < 1 || row.queryPort > 65534)
        { PreviewFailed?.Invoke(row, "Steam server details are unavailable. Refresh the list and try again.", false); return; }
        inspecting = row;
        int generation = queryGeneration;
        rules.Clear();
        rulesResponse = new ISteamMatchmakingRulesResponse(
            (key, value) => { if (generation == queryGeneration && inspecting != null) AddRule(key, value); },
            () => { if (generation == queryGeneration && inspecting != null) FinishRules(false); },
            () => { if (generation == queryGeneration && inspecting != null) FinishRules(true); });
        queryDeadline = Time.unscaledTime + 15;
        query = SteamMatchmakingServers.ServerRules(row.queryIP, (ushort)row.queryPort, rulesResponse);
        if (query == HServerQuery.Invalid) FinishRules(false);
    }
    void AddRule(string key, string value)
    {
        if (key != null && value != null && key.Length <= 16 && key.StartsWith("dfu_", StringComparison.Ordinal) &&
            value.Length <= LegacyPartSize && rules.Count < MaxParts + 8) rules[key] = value;
    }
    void FinishRules(bool success)
    {
        query = HServerQuery.Invalid;
        var row = inspecting;
        if (row == null) return;
        inspecting = null;
        if (!success)
        {
            PreviewFailed?.Invoke(row, "The server did not answer the mod preview query.", true);
            return;
        }
        string identity;
        ulong id;
        if (!rules.TryGetValue("dfu_id", out identity) || !ulong.TryParse(identity, out id) ||
            !new CSteamID(id).IsValid() || !new CSteamID(id).BGameServerAccount() ||
            (!row.id.StartsWith("query/") && identity != row.id))
        {
            PreviewFailed?.Invoke(row, "The server identity could not be verified. Refresh and select it again.", false);
            return;
        }
        row.id = identity;
        try
        {
            string json = ReadPreview(rules);
            var value = JsonUtility.FromJson<ServerDetails>(json);
            if (value == null) throw new FormatException("The server returned an empty preview.");
            value.CheckLocal();
            Details?.Invoke(row, value);
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[ServerBrowser] Steam preview " + identity + ": " + ex.Message);
            PreviewFailed?.Invoke(row, "Steam returned an incomplete or unreadable mod preview.", true);
        }
    }
    static string ReadPreview(Dictionary<string, string> data)
    {
        string text;
        int count;
        if (!data.TryGetValue("dfu_parts", out text) || !int.TryParse(text, out count) || count < 1 || count > MaxParts)
            throw new FormatException("Invalid preview part count.");

        int expectedLength = 0;
        if (data.TryGetValue("dfu_length", out text) && (!int.TryParse(text, out expectedLength) ||
            expectedLength < 4 || expectedLength > MaxEncodedChars || expectedLength % 4 != 0))
            throw new FormatException("Invalid preview length.");

        var encoded = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            if (!data.TryGetValue("dfu_" + i, out text) || string.IsNullOrEmpty(text) ||
                text.Length > LegacyPartSize || encoded.Length + text.Length > MaxEncodedChars)
                throw new FormatException("Missing or invalid preview part " + (i + 1) + "/" + count + ".");
            encoded.Append(text);
        }
        // Steam rules from older publishers can arrive without final Base64 padding.
        // Only reconstruct padding. The original JSON digest must still match before use.
        int padding = (4 - encoded.Length % 4) % 4;
        if (padding == 3 || (expectedLength != 0 && encoded.Length + padding != expectedLength))
            throw new FormatException("Incomplete encoded preview (" + encoded.Length + " characters, " + count + " parts).");
        encoded.Append('=', padding);
        string json;
        using (var gzip = new GZipStream(new MemoryStream(Convert.FromBase64String(encoded.ToString())), CompressionMode.Decompress))
        using (var output = new MemoryStream())
        {
            var buffer = new byte[4096];
            int size;
            while ((size = gzip.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (output.Length + size > ServerBrowserModels.MaxDetailsBytes) throw new FormatException("Oversized server preview.");
                output.Write(buffer, 0, size);
            }
            json = Encoding.UTF8.GetString(output.ToArray());
        }
        string first, second;
        if (data.TryGetValue("dfu_hash0", out first) && data.TryGetValue("dfu_hash1", out second))
            text = first + second;
        else
            data.TryGetValue("dfu_revision", out text);
        if (ServerBrowserModels.Hash(json) != text)
            throw new FormatException("Incomplete or changed preview digest.");
        return json;
    }
    static void Release(Search search)
    {
        var handle = search.handle;
        search.handle = HServerListRequest.Invalid;
        if (handle != HServerListRequest.Invalid && SteamManager.Initialized) SteamMatchmakingServers.ReleaseRequest(handle);
    }
    public void CancelInspection()
    {
        relayInspecting = null;
        relayPreview.Cancel();
        queryGeneration++;
        inspecting = null;
        if (query != HServerQuery.Invalid)
        {
            if (SteamManager.Initialized) SteamMatchmakingServers.CancelServerQuery(query);
            query = HServerQuery.Invalid;
        }
        rulesResponse = null;
    }
    void Update()
    {
        DfuSteamGameServer.Pump();
        relayPreview.UpdateHosting();
        SteamDedicatedPreview.Payload payload;
        if (relayInspecting != null && relayPreview.TryFinish(relayInspecting, out payload))
        {
            var row = relayInspecting;
            CancelInspection();
            if (payload == null)
                PreviewFailed?.Invoke(row, "The server did not provide a Steam preview.", true);
            else
            {
                row.name = payload.name;
                row.password = payload.password;
                row.players = payload.players;
                row.limit = payload.limit;
                row.mode = payload.details.policy.mode;
                row.build = payload.details.build;
                Details?.Invoke(row, payload.details);
            }
        }
        UpdateAddressLookups();
        foreach (var search in searches)
        {
            if (search.handle == HServerListRequest.Invalid) continue;
            if (search.outcome == null && Time.unscaledTime > listDeadline) search.outcome = "timeout";
            if (search.outcome == null) continue;
            Debug.Log("[ServerBrowser] " + SourceName(search.source) + " search: " + search.outcome +
                "; replies=" + search.replies + ", unreachable=" + search.failed + ", matched=" + search.accepted.Count);
            Release(search);
            resultsChanged = true;
        }
        if (resultsChanged)
        {
            resultsChanged = false;
            UpdateStatus();
            var rows = new List<ServerListing>(found);
            foreach (var entry in foundByAddress)
            {
                var full = found.Find(row => SameServer(row, entry));
                if (full != null) full.discoveredBy |= ServerDiscoverySource.SteamDirectory;
                else rows.Add(entry);
            }
            Results?.Invoke(rows.ToArray());
        }
        if (query != HServerQuery.Invalid && Time.unscaledTime > queryDeadline)
        {
            var row = inspecting;
            CancelInspection();
            if (row != null) PreviewFailed?.Invoke(row, "The mod preview query timed out.", true);
        }
    }
    void OnDestroy()
    {
        CancelInspection();
        CancelAddressLookups();
        foreach (var search in searches) Release(search);
        listResponse = null;
        var transport = Mirror.Transport.activeTransport;
        if (DfuDedicatedServerOptions.Requested && DfuSteamGameServer.Initialized && transport != null && transport.ServerActive())
            transport.ServerStop();
        StopHosting();
    }
}
