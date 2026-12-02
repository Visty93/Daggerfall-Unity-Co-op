using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Mirror;
using UnityEngine;

public static class CoopPlayerRoster
{
    [Serializable]
    public struct Player
    {
        public uint id;
        public string name;
        public bool host;
    }

    public struct RosterChunk : NetworkMessage
    {
        public int total, limit, offset;
        public Player[] players;
    }

    const int ChunkSize = 32;
    const int MaxPlayers = 1024;
    static readonly HashSet<NetworkConnection> subscribers = new HashSet<NetworkConnection>();
    static readonly HashSet<NetworkConnection> delivered = new HashSet<NetworkConnection>();
    static Player[] published = Array.Empty<Player>();
    static int publishedLimit;
    static Player[] receiving;
    static int received;
    public static Player[] ClientPlayers { get; private set; } = Array.Empty<Player>();
    public static int ClientLimit { get; private set; }

    public static Player[] ReadServerPlayers()
    {
        var players = new List<Player>();
        foreach (var client in NetworkServer.connections.Values)
        {
            if (client == null || !client.isAuthenticated || client.identity == null ||
                client.identity.GetComponent<PlayerMultiplayer>() == null) continue;
            var assets = client.identity.GetComponent<PlayerAssets>();
            players.Add(new Player { id = client.identity.netId, name = DisplayName(assets != null ? assets.playerName : null),
                host = client == NetworkServer.localConnection });
        }
        players.Sort((left, right) => left.id.CompareTo(right.id));
        return players.ToArray();
    }

    static string DisplayName(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "Unnamed player";
        var clean = new StringBuilder();
        for (int i = 0; i < value.Length && clean.Length < 80; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                if (clean.Length == 79) break;
                clean.Append(c).Append(value[++i]);
            }
            else if (!char.IsControl(c) && !char.IsSurrogate(c) &&
                char.GetUnicodeCategory(c) != UnicodeCategory.Format && char.GetUnicodeCategory(c) != UnicodeCategory.LineSeparator &&
                char.GetUnicodeCategory(c) != UnicodeCategory.ParagraphSeparator)
                clean.Append(c);
        }
        string name = clean.ToString().Trim();
        return name.Length == 0 ? "Unnamed player" : name;
    }

    public static bool Kick(uint playerId)
    {
        if (!NetworkServer.active || playerId == 0) return false;
        NetworkConnection target = null;
        foreach (var client in NetworkServer.connections.Values)
            if (client != null && client != NetworkServer.localConnection && client.isAuthenticated &&
                client.identity != null && client.identity.netId == playerId &&
                client.identity.GetComponent<PlayerMultiplayer>() != null)
            {
                target = client;
                break;
            }
        if (target == null) return false;
        target.Disconnect();
        Debug.Log("[DFUAdmin] Kicked player #" + playerId);
        return true;
    }

    public static void Subscribe(NetworkConnection client)
    {
        subscribers.Add(client);
    }

    public static void ResetServer()
    {
        subscribers.Clear();
        delivered.Clear();
        published = Array.Empty<Player>();
        publishedLimit = 0;
    }

    public static void Publish(int limit)
    {
        if (subscribers.Count == 0) return;
        subscribers.RemoveWhere(client => !NetworkServer.connections.TryGetValue(client.connectionId, out var live) || live != client);
        delivered.IntersectWith(subscribers);
        var players = ReadServerPlayers();
        bool changed = publishedLimit != limit || players.Length != published.Length;
        for (int i = 0; !changed && i < players.Length; i++)
            changed = players[i].id != published[i].id || players[i].name != published[i].name || players[i].host != published[i].host;
        if (changed) delivered.Clear();
        foreach (var client in subscribers)
        {
            if (!client.isAuthenticated || !client.isReady || !delivered.Add(client)) continue;
            for (int offset = 0; offset < Math.Max(1, players.Length); offset += ChunkSize)
            {
                var chunk = new Player[Math.Min(ChunkSize, players.Length - offset)];
                Array.Copy(players, offset, chunk, 0, chunk.Length);
                client.Send(new RosterChunk { total = players.Length, limit = limit, offset = offset, players = chunk });
            }
        }
        published = players;
        publishedLimit = limit;
    }

    public static void ResetClient()
    {
        receiving = null;
        received = 0;
        ClientPlayers = Array.Empty<Player>();
        ClientLimit = 0;
    }

    public static void Receive(RosterChunk chunk)
    {
        if (chunk.total < 0 || chunk.total > MaxPlayers || chunk.limit < chunk.total || chunk.limit > MaxPlayers ||
            chunk.players == null || chunk.players.Length > ChunkSize || chunk.offset < 0 ||
            chunk.offset > chunk.total || chunk.players.Length > chunk.total - chunk.offset ||
            (chunk.total > 0 && chunk.players.Length == 0)) return;
        if (chunk.offset == 0)
        {
            receiving = new Player[chunk.total];
            received = 0;
        }
        if (receiving == null || chunk.offset != received || receiving.Length != chunk.total) return;
        for (int i = 0; i < chunk.players.Length; i++)
        {
            var player = chunk.players[i];
            player.name = DisplayName(player.name);
            receiving[received + i] = player;
        }
        received += chunk.players.Length;
        if (received == receiving.Length)
        {
            ClientPlayers = receiving;
            ClientLimit = chunk.limit;
            receiving = null;
        }
    }
}
