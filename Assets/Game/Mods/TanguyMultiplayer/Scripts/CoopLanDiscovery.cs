using System;
using System.Collections.Generic;
using System.Net;
using Mirror;
using Mirror.Discovery;
using UnityEngine;

public struct CoopLanRequest : NetworkMessage
{
    public long scan;
}

public struct CoopLanResponse : NetworkMessage
{
    public long scan;
    public int port, players, limit;
    public string name, build, mode;
    public bool password, dedicated;
}

public sealed class CoopLanDiscovery : NetworkDiscoveryBase<CoopLanRequest, CoopLanResponse>
{
    const float ScanInterval = 2f;
    const float Lifetime = 8f;
    sealed class Entry
    {
        public ServerListing row;
        public float expires;
    }

    readonly Dictionary<string, Entry> found = new Dictionary<string, Entry>();
    readonly List<string> expired = new List<string>();
    ServerListing advertised;
    int port;
    long scan;
    float nextScan;
    bool scanning;
    public event Action<ServerListing[]> Results;

    public override void Start()
    {
        // The browser and dedicated bootstrap control when to advertise.
        secretHandshake = 0x444655434F4F5032L;
        enableActiveDiscovery = false;
    }

    public void Publish(ServerListing row, int gamePort)
    {
        if (serverUdpClient == null)
        {
            AdvertiseServer();
            Debug.Log("[ServerBrowser] KCP server discoverable on the local network.");
        }
        advertised = row;
        port = gamePort;
    }

    public void Scan()
    {
        StartDiscovery();
        found.Clear();
        scan = RandomLong();
        scanning = true;
        nextScan = Time.unscaledTime + ScanInterval;
        BroadcastDiscoveryRequest();
    }

    public void StopScan()
    {
        if (!scanning) return;
        scanning = false;
        found.Clear();
        StopDiscovery();
    }

    public void StopAdvertising()
    {
        advertised = null;
        if (serverUdpClient != null) StopDiscovery();
    }

    protected override CoopLanRequest GetRequest() => new CoopLanRequest { scan = scan };

    protected override void ProcessClientRequest(CoopLanRequest request, IPEndPoint endpoint)
    {
        if (advertised != null && NetworkServer.active) base.ProcessClientRequest(request, endpoint);
    }

    protected override CoopLanResponse ProcessRequest(CoopLanRequest request, IPEndPoint endpoint)
    {
        var row = advertised;
        return new CoopLanResponse { scan = request.scan, port = port, name = row.name, players = row.players,
            limit = row.limit, build = row.build, mode = row.mode, password = row.password, dedicated = row.dedicated };
    }

    protected override void ProcessResponse(CoopLanResponse response, IPEndPoint endpoint)
    {
        if (!scanning || response.scan != scan || response.port < 1 || response.port > 65535 ||
            response.limit < 1 || response.limit > 1024 || response.players < 0 || response.players > response.limit ||
            string.IsNullOrWhiteSpace(response.name) || response.name.Length > 80 || string.IsNullOrEmpty(response.build) ||
            response.build.Length > 48 || (response.mode != "relaxed" && response.mode != "exact" && response.mode != "approved")) return;
        string address = new UriBuilder("kcp", endpoint.Address.ToString(), response.port).Uri.Authority;
        if (!found.TryGetValue(address, out var entry))
        {
            if (found.Count >= 100) return;
            entry = new Entry { row = new ServerListing { id = "lan/" + address, transport = "KCP", address = address,
                gameServer = true, discoveredBy = ServerDiscoverySource.LocalNetwork } };
            found.Add(address, entry);
        }
        var row = entry.row;
        row.name = response.name;
        row.players = response.players;
        row.limit = response.limit;
        row.build = response.build;
        row.mode = response.mode;
        row.dedicated = response.dedicated;
        row.password = response.password;
        entry.expires = Time.unscaledTime + Lifetime;
        Report();
    }

    void Report()
    {
        var rows = new List<ServerListing>(found.Count);
        foreach (var entry in found.Values) rows.Add(entry.row);
        rows.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.name, b.name));
        Results?.Invoke(rows.ToArray());
    }

    void Update()
    {
        if (!scanning || Time.unscaledTime < nextScan) return;
        nextScan = Time.unscaledTime + ScanInterval;
        BroadcastDiscoveryRequest();
        expired.Clear();
        foreach (var entry in found)
            if (entry.Value.expires <= Time.unscaledTime) expired.Add(entry.Key);
        foreach (string key in expired) found.Remove(key);
        if (expired.Count > 0) Report();
    }
}
