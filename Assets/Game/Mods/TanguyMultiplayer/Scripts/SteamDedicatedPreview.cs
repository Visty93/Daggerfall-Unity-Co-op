using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Steamworks;
using UnityEngine;

// Public metadata uses a separate Steam virtual port. Mirror owns gameplay on virtual port 0.
internal sealed class SteamDedicatedPreview
{
    const int VirtualPort = 1;
    const int Schema = 1;
    const int MaxPayload = ServerBrowserModels.MaxDetailsBytes + 2048;
    const int MaxPeers = 8;
    const float Timeout = 15f;

    [Serializable]
    internal sealed class Payload
    {
        public int schema;
        public string name;
        public string transport;
        public bool password;
        public int players;
        public int limit;
        public ServerDetails details;
    }

    HSteamListenSocket listener = HSteamListenSocket.Invalid;
    Callback<SteamNetConnectionStatusChangedCallback_t> incoming;
    readonly Dictionary<HSteamNetConnection, float> peers = new Dictionary<HSteamNetConnection, float>();
    readonly List<HSteamNetConnection> expired = new List<HSteamNetConnection>();
    byte[] published;
    float retryListenAt, acceptWindowEnds;
    int acceptedThisWindow;

    HSteamNetConnection client = HSteamNetConnection.Invalid;
    readonly IntPtr[] messages = new IntPtr[1];
    float clientDeadline;

    internal void Publish(ServerListing row, ServerDetails details)
    {
        var payload = new Payload {
            schema = Schema, name = row.name, transport = row.transport, password = row.password,
            players = row.players, limit = row.limit, details = details
        };
        published = Encoding.UTF8.GetBytes(JsonUtility.ToJson(payload));
        if (published.Length > MaxPayload)
        {
            StopHosting();
            return;
        }
        if (listener != HSteamListenSocket.Invalid || Time.unscaledTime < retryListenAt) return;
        retryListenAt = Time.unscaledTime + 30;
        listener = SteamGameServerNetworkingSockets.CreateListenSocketP2P(VirtualPort, 0, null);
        if (listener == HSteamListenSocket.Invalid)
        {
            Debug.LogWarning("[DFUSteam] Could not open the public preview socket. Retrying.");
            return;
        }
        incoming = Callback<SteamNetConnectionStatusChangedCallback_t>.CreateGameServer(OnPeerStatus);
        Debug.Log("[DFUSteam] Public preview available over Steam.");
    }

    void OnPeerStatus(SteamNetConnectionStatusChangedCallback_t change)
    {
        if (listener == HSteamListenSocket.Invalid || change.m_info.m_hListenSocket != listener) return;
        HSteamNetConnection peer = change.m_hConn;
        switch (change.m_info.m_eState)
        {
            case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting:
                if (Time.unscaledTime >= acceptWindowEnds)
                {
                    acceptWindowEnds = Time.unscaledTime + 5;
                    acceptedThisWindow = 0;
                }
                if (published == null || !Mirror.NetworkServer.active || peers.Count >= MaxPeers ||
                    acceptedThisWindow >= MaxPeers || !change.m_info.m_identityRemote.GetSteamID().BIndividualAccount() ||
                    SteamGameServerNetworkingSockets.AcceptConnection(peer) != EResult.k_EResultOK)
                {
                    ClosePeer(peer);
                    return;
                }
                acceptedThisWindow++;
                peers[peer] = Time.unscaledTime + Timeout;
                break;
            case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected:
                if (published == null || !Mirror.NetworkServer.active || !peers.ContainsKey(peer) ||
                    SendPreview(peer, published) != EResult.k_EResultOK)
                    ClosePeer(peer);
                break;
            case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer:
            case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally:
                ClosePeer(peer);
                break;
        }
    }

    static EResult SendPreview(HSteamNetConnection peer, byte[] bytes)
    {
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            long messageNumber;
            return SteamGameServerNetworkingSockets.SendMessageToConnection(peer, pinned.AddrOfPinnedObject(),
                (uint)bytes.Length, Constants.k_nSteamNetworkingSend_ReliableNoNagle, out messageNumber);
        }
        finally { pinned.Free(); }
    }

    void ClosePeer(HSteamNetConnection peer)
    {
        peers.Remove(peer);
        SteamGameServerNetworkingSockets.CloseConnection(peer, 0, "DFU preview finished", false);
    }

    internal void UpdateHosting()
    {
        if (listener == HSteamListenSocket.Invalid) return;
        if (!Mirror.NetworkServer.active)
        {
            StopHosting();
            return;
        }
        expired.Clear();
        foreach (var peer in peers)
            if (peer.Value <= Time.unscaledTime) expired.Add(peer.Key);
        foreach (var peer in expired) ClosePeer(peer);
    }

    internal void StopHosting()
    {
        published = null;
        retryListenAt = acceptWindowEnds = 0;
        acceptedThisWindow = 0;
        incoming?.Dispose();
        incoming = null;
        if (listener != HSteamListenSocket.Invalid && DfuSteamGameServer.Initialized)
            SteamGameServerNetworkingSockets.CloseListenSocket(listener);
        listener = HSteamListenSocket.Invalid;
        peers.Clear();
    }

    internal bool Connect(ServerListing row)
    {
        ulong id;
        if (!SteamManager.Initialized || !ulong.TryParse(row.id, out id)) return false;
        var server = new CSteamID(id);
        if (!server.IsValid() || !server.BGameServerAccount()) return false;
        var identity = new SteamNetworkingIdentity();
        identity.SetSteamID(server);
        SteamNetworkingUtils.InitRelayNetworkAccess();
        client = SteamNetworkingSockets.ConnectP2P(ref identity, VirtualPort, 0, null);
        clientDeadline = Time.unscaledTime + Timeout;
        return client != HSteamNetConnection.Invalid;
    }

    // A false result means the preview is still pending. A null payload after completion means it is unavailable.
    internal bool TryFinish(ServerListing row, out Payload payload)
    {
        payload = null;
        if (client == HSteamNetConnection.Invalid || !SteamManager.Initialized) return true;
        if (SteamNetworkingSockets.ReceiveMessagesOnConnection(client, messages, messages.Length) > 0)
        {
            IntPtr pointer = messages[0];
            messages[0] = IntPtr.Zero;
            try
            {
                var message = SteamNetworkingMessage_t.FromIntPtr(pointer);
                if (message.m_cbSize > 0 && message.m_cbSize <= MaxPayload)
                {
                    byte[] bytes = new byte[message.m_cbSize];
                    Marshal.Copy(message.m_pData, bytes, 0, bytes.Length);
                    payload = Decode(row, bytes);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[ServerBrowser] Steam relay preview: " + ex.Message);
            }
            finally { SteamNetworkingMessage_t.Release(pointer); }
            return true;
        }
        SteamNetConnectionInfo_t info;
        if (Time.unscaledTime >= clientDeadline || !SteamNetworkingSockets.GetConnectionInfo(client, out info)) return true;
        return info.m_eState != ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting &&
            info.m_eState != ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_FindingRoute &&
            info.m_eState != ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected;
    }

    internal static Payload Decode(ServerListing row, byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0 || bytes.Length > MaxPayload)
            throw new InvalidDataException("Invalid Steam preview length.");
        var payload = JsonUtility.FromJson<Payload>(new UTF8Encoding(false, true).GetString(bytes));
        if (payload == null || payload.schema != Schema || payload.transport != row.transport ||
            string.IsNullOrWhiteSpace(payload.name) || payload.name.Length > 80 || payload.details == null ||
            payload.limit < 1 || payload.limit > 1024 || payload.players < 0 || payload.players > payload.limit)
            throw new InvalidDataException("Invalid Steam preview metadata.");
        payload.details.CheckLocal();
        return payload;
    }

    internal void Cancel()
    {
        if (client == HSteamNetConnection.Invalid) return;
        if (SteamManager.Initialized)
            SteamNetworkingSockets.CloseConnection(client, 0, "DFU preview finished", false);
        client = HSteamNetConnection.Invalid;
    }
}
