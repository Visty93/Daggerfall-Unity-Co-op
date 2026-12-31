// Optional, party-scoped VANILLA regional/faction simulation. No external mod hooks.
// The server stores and relays validated snapshots; it never runs the simulation.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;
using Mirror;
using DaggerfallConnect;
using DaggerfallConnect.Arena2;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.Entity;
using DaggerfallWorkshop.Game.Serialization;

public struct MpWorldStateRequest : NetworkMessage
{
    public ulong party, epoch, token, revision;
}

// Reliable, bounded chunks: large rumor lists must not exceed the transport's
// single-message limit. The server assigns revisions; uploads use revision=0.
public struct MpWorldStateChunk : NetworkMessage
{
    public ulong party, epoch, transfer, revision;
    public uint leader;
    public int length, index;
    public bool seed;
    public byte[] data;
}

public struct MpWorldStateGrant : NetworkMessage
{
    public ulong party, epoch, token, revision, transfer;
    public uint leader;
}

public sealed class WorldStateCatcher : MonoBehaviour
{
    const string Prefix = "[WorldStateMP] ";
    const int ChunkBytes = 4096;
    const int MaxBytes = 2 * 1024 * 1024;
    const int MaxFactions = 8192, MaxRumors = 8192, MaxVariants = 32, MaxTokens = 512, MaxTextBytes = 8192;
    const int RegionCount = 62, RegionFlags = 29, RegionGroups = 14;
    const int FormatVersion = 1;

    static WorldStateCatcher instance;
    bool serverRegistered, clientRegistered, routeActive, leaderReady, loading, incompatible;
    bool dirty;
    ulong localParty, localEpoch, localRevision, rejectedRevision, requestToken, nextTransfer, awaitingTransfer;
    uint localId, localLeader;
    float nextRequest, nextCapture, nextRetry, nextErrorLog, nextSweep;
    int dailyUpdates, powerUpdates, conditionsUpdates;
    byte[] lastSent;
    string lastError, lastAppliedChecksum;
    ReceiveBuffer clientReceive;
    MpWorldStateChunk pendingHeader;
    byte[] pendingData;
    ulong serverRevision;
    readonly Dictionary<ulong, CachedState> serverCache = new Dictionary<ulong, CachedState>();
    readonly Dictionary<ulong, ReceiveBuffer> serverReceive = new Dictionary<ulong, ReceiveBuffer>();
    readonly Dictionary<int, float> nextServerRequest = new Dictionary<int, float>();

    sealed class CachedState
    {
        public uint source;
        public ulong revision;
        public byte[] data;
    }

    sealed class ReceiveBuffer
    {
        public MpWorldStateChunk header;
        public byte[] data;
        public int nextIndex;
        public float expires;
        public uint source;
    }

    // Only the simulation-owned fields are serialized. In particular NO rep,
    // guild membership, faction flags, legal rep, punishment or player timers.
    sealed class FactionState
    {
        public int id, power, ally1, ally2, ally3, enemy1, enemy2, enemy3, rulerPowerBonus;
        public uint rulerNameSeed;
    }

    sealed class RegionState
    {
        public byte[] values;
        public bool[] flags, groups;
        public ushort price, persecutedTemple;
    }

    sealed class Snapshot
    {
        public List<FactionState> factions = new List<FactionState>();
        public RegionState[] regions;
        public List<TalkManager.RumorMillEntry> rumors = new List<TalkManager.RumorMillEntry>();
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Boot()
    {
        if (instance != null) return;
        var go = new GameObject("MP World Simulation Sync");
        DontDestroyOnLoad(go);
        go.AddComponent<WorldStateCatcher>();
    }

    void Awake()
    {
        if (instance != null && instance != this) { Destroy(gameObject); return; }
        instance = this;
        Mirror.NetworkManager.ServerExtensionsReady += RegisterServer;
        Mirror.NetworkManager.ClientExtensionsReady += RegisterClient;
        Mirror.NetworkManager.SessionStopped += SessionStopped;
        SaveLoadManager.OnStartLoad += StartLoad;
        SaveLoadManager.OnLoad += FinishLoad;
        MultiplayerPartyManager.PartyStateChanged += RefreshRoute;
        if (NetworkServer.active) RegisterServer();
        if (NetworkClient.active) RegisterClient();
    }

    void OnDestroy()
    {
        if (instance != this) return;
        Mirror.NetworkManager.ServerExtensionsReady -= RegisterServer;
        Mirror.NetworkManager.ClientExtensionsReady -= RegisterClient;
        Mirror.NetworkManager.SessionStopped -= SessionStopped;
        SaveLoadManager.OnStartLoad -= StartLoad;
        SaveLoadManager.OnLoad -= FinishLoad;
        MultiplayerPartyManager.PartyStateChanged -= RefreshRoute;
        if (serverRegistered && NetworkServer.active)
        {
            NetworkServer.UnregisterHandler<MpWorldStateRequest>();
            NetworkServer.UnregisterHandler<MpWorldStateChunk>();
        }
        if (clientRegistered && NetworkClient.active)
        {
            NetworkClient.UnregisterHandler<MpWorldStateChunk>();
            NetworkClient.UnregisterHandler<MpWorldStateGrant>();
        }
        instance = null;
    }

    void RegisterServer()
    {
        if (serverRegistered) return;
        NetworkServer.RegisterHandler<MpWorldStateRequest>(ServerRequest);
        NetworkServer.RegisterHandler<MpWorldStateChunk>(ServerChunk);
        serverRegistered = true;
    }

    void RegisterClient()
    {
        if (clientRegistered) return;
        NetworkClient.RegisterHandler<MpWorldStateChunk>(ClientChunk);
        NetworkClient.RegisterHandler<MpWorldStateGrant>(ClientGrant);
        clientRegistered = true;
    }

    void SessionStopped()
    {
        serverRegistered = clientRegistered = false;
        serverCache.Clear();
        serverReceive.Clear();
        nextServerRequest.Clear();
        serverRevision = 0;
        ResetLocal();
        loading = false;
    }

    void StartLoad(SaveData_v1 data)
    {
        loading = true;
        ResetLocal();
    }

    void FinishLoad(SaveData_v1 data)
    {
        loading = false;
        ResetLocal();
        RefreshRoute();
    }

    // Called by the party manager on disabling/enabling or when only a solo
    // player remains. A solo player can advance their world independently.
    public static void ClearServerParty(ulong party)
    {
        if (instance == null) return;
        instance.serverCache.Remove(party);
        instance.serverReceive.Remove(party);
    }

    void ResetLocal()
    {
        routeActive = leaderReady = incompatible = false;
        localParty = localEpoch = localRevision = rejectedRevision = awaitingTransfer = 0UL;
        localId = localLeader = 0U;
        ResetTransfers();
    }

    void ResetTransfers()
    {
        if (++requestToken == 0UL) ++requestToken;
        clientReceive = null;
        pendingData = lastSent = null;
        lastAppliedChecksum = null;
        awaitingTransfer = 0UL;
        dailyUpdates = powerUpdates = conditionsUpdates = 0;
        nextRequest = nextCapture = nextRetry = 0;
        dirty = true;
        lastError = null;
    }

    static bool IsLoading()
    {
        return SaveLoadManager.HasInstance && SaveLoadManager.Instance.LoadInProgress;
    }

    void RefreshRoute()
    {
        ulong party = 0UL, epoch = 0UL;
        uint leader = 0U, playerId = 0U;
        bool active = NetworkClient.active && NetworkClient.ready && !loading && !IsLoading() &&
            MultiplayerPartyManager.TryGetLocalWorldSimulationRoute(out playerId, out party, out leader, out epoch);
        if (!active)
        {
            if (routeActive)
            {
                Debug.Log(Prefix + "Shared simulation ended; retaining last local world state.");
                ResetLocal();
            }
            return;
        }
        if (routeActive && localParty == party && localEpoch == epoch &&
            localLeader == leader && localId == playerId) return;

        bool sameReadyLeader = routeActive && localParty == party &&
            localId == playerId && localLeader == playerId && leader == playerId && leaderReady;
        routeActive = true;
        localParty = party;
        localEpoch = epoch;
        localId = playerId;
        localLeader = leader;
        localRevision = rejectedRevision = 0UL;
        leaderReady = sameReadyLeader;
        incompatible = false;
        ResetTransfers();
        Debug.Log(Prefix + "Route party=" + localParty + " epoch=" + localEpoch +
            " leader=" + localLeader + " local=" + localId + " ready=" + leaderReady);
    }

    // Used only by the periodic background calls in PlayerEntity.Update.
    // New-character initialization, personal progression and singleplayer are unchanged.
    public static bool ShouldRunLocalSimulation
    {
        get
        {
            if (instance == null || !NetworkClient.active) return true;
            instance.RefreshRoute();
            if (!instance.routeActive || instance.incompatible) return true;
            return instance.localId == instance.localLeader && instance.leaderReady;
        }
    }

    public static bool IsSharedSimulationActive
    {
        get { return instance != null && instance.routeActive && !instance.incompatible; }
    }

    public static void MarkSimulationUpdate(int daily, int power, int conditions)
    {
        if (instance == null || !instance.routeActive || instance.localId != instance.localLeader ||
            !instance.leaderReady) return;
        instance.dirty = true;
        instance.nextCapture = Mathf.Min(instance.nextCapture, Time.realtimeSinceStartup + 0.25f);
        instance.dailyUpdates += daily;
        instance.powerUpdates += power;
        instance.conditionsUpdates += conditions;
    }

    static bool TryGame(out PlayerEntity player, out TalkManager talk)
    {
        player = null;
        talk = null;
        if (IsLoading() || !GameManager.HasInstance || GameManager.Instance == null ||
            GameManager.Instance.StateManager == null || !GameManager.Instance.StateManager.GameInProgress)
            return false;
        player = GameManager.Instance.PlayerEntity;
        talk = GameManager.Instance.TalkManager;
        return player != null && talk != null;
    }

    void Update()
    {
        if (NetworkServer.active)
        {
            if (!serverRegistered) RegisterServer();
            if (Time.realtimeSinceStartup >= nextSweep)
            {
                nextSweep = Time.realtimeSinceStartup + 5f;
                SweepServer();
            }
        }
        if (!NetworkClient.active) return;
        if (!clientRegistered) RegisterClient();
        RefreshRoute();
        if (!routeActive || loading || IsLoading()) return;

        PlayerEntity player;
        TalkManager talk;
        if (!TryGame(out player, out talk)) return;
        if (!TimeCatcher.IsPostLoadAuthoritativeTimeReady) return;

        if (pendingData != null)
        {
            byte[] data = pendingData;
            MpWorldStateChunk header = pendingHeader;
            pendingData = null;
            if (MatchesLocal(header.party, header.epoch, header.leader) &&
                header.revision >= localRevision &&
                (localId != localLeader || (header.seed && !leaderReady)))
            {
                try
                {
                    Apply(player, talk, Decode(data));
                    localRevision = header.revision;
                    rejectedRevision = 0UL;
                    incompatible = false;
                    lastError = null;
                    if (header.seed)
                    {
                        leaderReady = true;
                        dirty = true;
                        nextCapture = 0;
                    }
                    // Verify the live fields after applying, not merely the received bytes.
                    string expectedChecksum = Checksum(data);
                    lastAppliedChecksum = expectedChecksum;
                    string liveChecksum = "unavailable";
                    try { liveChecksum = Checksum(Encode(Capture(player, talk))); }
                    catch (Exception ex) { Debug.LogWarning(Prefix + "Post-apply diagnostic failed: " + ex.Message); }
                    Debug.Log(Prefix + (header.seed ? "Leadership seed applied" : "Snapshot applied") +
                        " party=" + localParty + " revision=" + localRevision + " checksum=" + liveChecksum +
                        " expected=" + expectedChecksum);
                    if (liveChecksum != expectedChecksum)
                        Debug.LogWarning(Prefix + "Post-apply checksum differs from the accepted snapshot.");
                }
                catch (Exception ex)
                {
                    // A mismatched custom faction set cannot be safely merged.
                    // Keep the character's own simulation rather than freezing forever.
                    incompatible = true;
                    rejectedRevision = header.revision;
                    // If the promoted leader cannot consume the old seed, let that
                    // leader publish their own state, with a clear diagnostic.
                    if (localId == localLeader) { leaderReady = true; dirty = true; }
                    ReportError("Could not apply snapshot: " + ex.Message);
                }
            }
        }

        float now = Time.realtimeSinceStartup;
        if (localId != localLeader || !leaderReady)
        {
            if (now >= nextRequest)
            {
                nextRequest = now + (!leaderReady && localId == localLeader || (localRevision == 0UL && rejectedRevision == 0UL) ? 2f : 20f);
                ulong knownRevision = Math.Max(localRevision, rejectedRevision);
                if (localId != localLeader && localRevision != 0UL && rejectedRevision == 0UL &&
                    lastAppliedChecksum != null)
                {
                    // Reconcile local drift even if the leader's data has not changed.
                    try
                    {
                        if (Checksum(Encode(Capture(player, talk))) != lastAppliedChecksum)
                        {
                            knownRevision = 0UL;
                            Debug.LogWarning(Prefix + "Local world simulation drift detected; requesting fresh snapshot.");
                        }
                    }
                    catch (Exception ex)
                    {
                        knownRevision = 0UL;
                        ReportError("Could not verify local world state: " + ex.Message);
                    }
                }
                NetworkClient.Send(new MpWorldStateRequest
                {
                    party = localParty, epoch = localEpoch, token = requestToken, revision = knownRevision
                });
            }
        }
    }

    void LateUpdate()
    {
        if (!routeActive || localId != localLeader || !leaderReady || loading ||
            !NetworkClient.active || !NetworkClient.ready || !TimeCatcher.IsPostLoadAuthoritativeTimeReady) return;
        RefreshRoute();
        if (!routeActive || localId != localLeader || !leaderReady) return;

        float now = Time.realtimeSinceStartup;
        // Daily/game-time changes are batched into one snapshot after the frame.
        // Also check periodically for externally changed vanilla fields.
        if (now < nextCapture) return;
        if (!dirty && awaitingTransfer != 0UL && now < nextRetry) return;
        PlayerEntity player;
        TalkManager talk;
        if (!TryGame(out player, out talk)) return;
        try
        {
            byte[] data = Encode(Capture(player, talk));
            bool retry = awaitingTransfer != 0UL && now >= nextRetry;
            bool changed = lastSent == null || !data.SequenceEqual(lastSent);
            nextCapture = now + (awaitingTransfer != 0UL ? 5f : 10f);
            if (!changed && !retry)
            {
                dirty = false;
                dailyUpdates = powerUpdates = conditionsUpdates = 0;
                return;
            }

            ulong transfer = ++nextTransfer;
            if (transfer == 0UL) transfer = ++nextTransfer;
            awaitingTransfer = transfer;
            nextRetry = now + 5f;
            nextCapture = Math.Min(nextCapture, nextRetry);
            lastSent = data;
            dirty = false;
            SendChunks(data, localParty, localEpoch, localLeader, transfer, 0UL, false,
                chunk => NetworkClient.Send(chunk));
            Debug.Log(Prefix + "Published party=" + localParty + " transfer=" + transfer +
                " daily=" + dailyUpdates + " power=" + powerUpdates + " conditions=" + conditionsUpdates +
                " bytes=" + data.Length + " checksum=" + Checksum(data));
            dailyUpdates = powerUpdates = conditionsUpdates = 0;
        }
        catch (Exception ex)
        {
            nextCapture = now + 5f;
            ReportError("Could not capture world state: " + ex.Message);
        }
    }

    bool MatchesLocal(ulong party, ulong epoch, uint leader)
    {
        return routeActive && localParty == party && localEpoch == epoch && localLeader == leader;
    }

    static bool PeerRoute(NetworkConnection connection, ulong party, ulong epoch, out uint leader)
    {
        leader = 0U;
        ulong p, e;
        return connection != null && connection.identity != null && connection.isReady &&
            connection.isAuthenticated &&
            MultiplayerPartyManager.ServerTryGetWorldSimulationRoute(connection.identity.netId, out p, out leader, out e) &&
            p == party && e == epoch;
    }

    void ServerRequest(NetworkConnection connection, MpWorldStateRequest request)
    {
        uint leader;
        if (request.token == 0UL || !PeerRoute(connection, request.party, request.epoch, out leader)) return;
        float now = Time.realtimeSinceStartup;
        float next;
        if (nextServerRequest.TryGetValue(connection.connectionId, out next) && now < next) return;
        nextServerRequest[connection.connectionId] = now + 0.5f;

        CachedState cache;
        serverCache.TryGetValue(request.party, out cache);
        if (connection.identity.netId == leader)
        {
            // A promoted leader must first inherit the last server-accepted snapshot.
            if (cache != null && cache.source != leader)
                SendCache(connection, request.party, request.epoch, leader, cache, true);
            else
                connection.Send(new MpWorldStateGrant
                {
                    party = request.party, epoch = request.epoch, leader = leader,
                    token = request.token, revision = cache != null ? cache.revision : 0UL
                });
        }
        else if (cache != null && cache.revision != request.revision)
            SendCache(connection, request.party, request.epoch, leader, cache, false);
    }

    void ClientGrant(MpWorldStateGrant grant)
    {
        RefreshRoute();
        if (loading || IsLoading() || !MatchesLocal(grant.party, grant.epoch, grant.leader) ||
            localId != localLeader) return;
        if (grant.transfer == 0UL)
        {
            if (grant.token != requestToken || leaderReady) return;
            leaderReady = true;
            localRevision = 0UL;
            dirty = true;
            nextCapture = 0;
        }
        else if (grant.transfer == awaitingTransfer)
        {
            awaitingTransfer = 0UL;
            localRevision = grant.revision;
            Debug.Log(Prefix + "Snapshot accepted by server party=" + localParty +
                " revision=" + localRevision + " checksum=" + (lastSent == null ? "unknown" : Checksum(lastSent)));
        }
    }

    void ServerChunk(NetworkConnection connection, MpWorldStateChunk chunk)
    {
        uint leader;
        if (!PeerRoute(connection, chunk.party, chunk.epoch, out leader) ||
            connection.identity.netId != leader || chunk.leader != leader ||
            chunk.revision != 0UL || chunk.seed || chunk.transfer == 0UL) return;
        ReceiveBuffer buffer;
        serverReceive.TryGetValue(chunk.party, out buffer);
        byte[] completed;
        if (!Receive(ref buffer, chunk, leader, out completed))
        {
            serverReceive.Remove(chunk.party);
            return;
        }
        if (completed == null)
        {
            serverReceive[chunk.party] = buffer;
            return;
        }
        serverReceive.Remove(chunk.party);
        try
        {
            // Validate the entire wire structure even on a headless server.
            Decode(completed);
            ulong revision = ++serverRevision;
            if (revision == 0UL) revision = ++serverRevision;
            var cache = new CachedState { source = leader, revision = revision, data = completed };
            serverCache[chunk.party] = cache;
            connection.Send(new MpWorldStateGrant
            {
                party = chunk.party, epoch = chunk.epoch, leader = leader,
                transfer = chunk.transfer, revision = revision
            });
            foreach (NetworkConnection peer in MultiplayerPartyManager.ServerGetPartyConnections(leader))
            {
                uint currentLeader;
                if (peer != connection && PeerRoute(peer, chunk.party, chunk.epoch, out currentLeader) &&
                    currentLeader == leader && peer.identity.netId != leader)
                    SendCache(peer, chunk.party, chunk.epoch, leader, cache, false);
            }
            Debug.Log(Prefix + "Server accepted party=" + chunk.party + " revision=" + revision +
                " bytes=" + completed.Length + " checksum=" + Checksum(completed));
        }
        catch (Exception ex) { Debug.LogWarning(Prefix + "Server rejected snapshot: " + ex.Message); }
    }

    static void SendCache(NetworkConnection connection, ulong party, ulong epoch, uint leader,
        CachedState cache, bool seed)
    {
        SendChunks(cache.data, party, epoch, leader, cache.revision, cache.revision, seed,
            chunk => connection.Send(chunk));
    }

    void ClientChunk(MpWorldStateChunk chunk)
    {
        RefreshRoute();
        if (loading || IsLoading() || !MatchesLocal(chunk.party, chunk.epoch, chunk.leader) ||
            chunk.revision == 0UL || chunk.revision < localRevision || chunk.revision == rejectedRevision || chunk.transfer != chunk.revision ||
            (chunk.seed ? localId != localLeader || leaderReady : localId == localLeader)) return;
        if (pendingData != null && chunk.revision < pendingHeader.revision) return;
        byte[] complete;
        if (!Receive(ref clientReceive, chunk, chunk.leader, out complete))
        {
            clientReceive = null;
            ReportError("Invalid snapshot chunk; will request again.");
            return;
        }
        if (complete != null)
        {
            pendingHeader = chunk;
            pendingData = complete;
            clientReceive = null;
        }
    }

    static void SendChunks(byte[] data, ulong party, ulong epoch, uint leader,
        ulong transfer, ulong revision, bool seed, Action<MpWorldStateChunk> send)
    {
        for (int offset = 0, index = 0; offset < data.Length; offset += ChunkBytes, ++index)
        {
            var bytes = new byte[Math.Min(ChunkBytes, data.Length - offset)];
            Buffer.BlockCopy(data, offset, bytes, 0, bytes.Length);
            send(new MpWorldStateChunk
            {
                party = party, epoch = epoch, leader = leader, transfer = transfer,
                revision = revision, seed = seed, length = data.Length, index = index, data = bytes
            });
        }
    }

    static bool Receive(ref ReceiveBuffer buffer, MpWorldStateChunk chunk, uint source, out byte[] complete)
    {
        complete = null;
        if (chunk.length <= 0 || chunk.length > MaxBytes || chunk.index < 0 ||
            chunk.index >= (chunk.length + ChunkBytes - 1) / ChunkBytes || chunk.data == null)
            return false;
        int offset = chunk.index * ChunkBytes;
        if (chunk.data.Length != Math.Min(ChunkBytes, chunk.length - offset)) return false;
        if (chunk.index == 0)
            buffer = new ReceiveBuffer
            {
                header = chunk, data = new byte[chunk.length], source = source,
                expires = Time.realtimeSinceStartup + 30f
            };
        if (buffer == null || buffer.source != source || buffer.header.party != chunk.party ||
            buffer.header.epoch != chunk.epoch || buffer.header.transfer != chunk.transfer ||
            buffer.header.revision != chunk.revision || buffer.header.leader != chunk.leader ||
            buffer.header.seed != chunk.seed || buffer.header.length != chunk.length ||
            buffer.nextIndex != chunk.index || Time.realtimeSinceStartup > buffer.expires) return false;
        Buffer.BlockCopy(chunk.data, 0, buffer.data, offset, chunk.data.Length);
        ++buffer.nextIndex;
        buffer.expires = Time.realtimeSinceStartup + 30f;
        if (offset + chunk.data.Length == chunk.length)
        {
            complete = buffer.data;
            buffer = null;
        }
        return true;
    }

    void SweepServer()
    {
        float now = Time.realtimeSinceStartup;
        foreach (ulong party in new List<ulong>(serverReceive.Keys))
        {
            ReceiveBuffer b = serverReceive[party];
            ulong p, epoch;
            uint leader;
            if (now > b.expires || !MultiplayerPartyManager.ServerTryGetWorldSimulationRoute(
                b.source, out p, out leader, out epoch) || p != party ||
                epoch != b.header.epoch || leader != b.source)
                serverReceive.Remove(party);
        }
        foreach (int id in new List<int>(nextServerRequest.Keys))
            if (!NetworkServer.connections.ContainsKey(id)) nextServerRequest.Remove(id);
    }

    void ReportError(string message)
    {
        lastError = message;
        if (Time.realtimeSinceStartup < nextErrorLog) return;
        nextErrorLog = Time.realtimeSinceStartup + 5f;
        Debug.LogWarning(Prefix + message);
    }

    static Snapshot Capture(PlayerEntity player, TalkManager talk)
    {
        var result = new Snapshot();
        var dict = player.FactionData.FactionDict;
        if (dict == null || dict.Count == 0 || dict.Count > MaxFactions)
            throw new InvalidDataException("Faction data not ready or too large.");
        foreach (int id in dict.Keys.OrderBy(x => x))
        {
            var f = dict[id];
            result.factions.Add(new FactionState
            {
                id = id, power = f.power, ally1 = f.ally1, ally2 = f.ally2, ally3 = f.ally3,
                enemy1 = f.enemy1, enemy2 = f.enemy2, enemy3 = f.enemy3,
                rulerPowerBonus = f.rulerPowerBonus, rulerNameSeed = f.rulerNameSeed
            });
        }
        var regions = player.RegionData;
        if (regions == null || regions.Length != RegionCount)
            throw new InvalidDataException("Regional data not ready.");
        result.regions = new RegionState[RegionCount];
        for (int i = 0; i < regions.Length; ++i)
        {
            var r = regions[i];
            if (r.Values == null || r.Values.Length != RegionFlags || r.Flags == null ||
                r.Flags.Length != RegionFlags || r.Flags2 == null || r.Flags2.Length != RegionGroups)
                throw new InvalidDataException("Region arrays not initialized: " + i);
            result.regions[i] = new RegionState
            {
                values = (byte[])r.Values.Clone(), flags = (bool[])r.Flags.Clone(),
                groups = (bool[])r.Flags2.Clone(), price = r.PriceAdjustment,
                persecutedTemple = r.IDOfPersecutedTemple
            };
        }
        result.rumors = talk.GetCommonWorldRumors();
        return result;
    }

    static void Apply(PlayerEntity player, TalkManager talk, Snapshot snapshot)
    {
        // Check all IDs and regional structure before mutating ANY local state.
        var dict = player.FactionData.FactionDict;
        if (dict == null || dict.Count != snapshot.factions.Count ||
            snapshot.factions.Any(f => !dict.ContainsKey(f.id)))
            throw new InvalidDataException("Faction IDs differ from party leader (check faction-altering mods).");
        var regions = player.RegionData;
        if (regions == null || regions.Length != snapshot.regions.Length)
            throw new InvalidDataException("Regional data is not initialized.");

        foreach (var f in snapshot.factions)
        {
            var current = dict[f.id];
            current.power = f.power;
            current.ally1 = f.ally1; current.ally2 = f.ally2; current.ally3 = f.ally3;
            current.enemy1 = f.enemy1; current.enemy2 = f.enemy2; current.enemy3 = f.enemy3;
            current.rulerPowerBonus = f.rulerPowerBonus;
            current.rulerNameSeed = f.rulerNameSeed;
            dict[f.id] = current; // rep and all other character/quest fields stay local
        }
        for (int i = 0; i < regions.Length; ++i)
        {
            var current = regions[i];
            var r = snapshot.regions[i];
            // Preserve references to existing arrays when possible (including for mods).
            current.Values = Copy(r.values, current.Values);
            current.Flags = Copy(r.flags, current.Flags);
            current.Flags2 = Copy(r.groups, current.Flags2);
            current.PriceAdjustment = r.price;
            current.IDOfPersecutedTemple = r.persecutedTemple;
            regions[i] = current; // LegalRep and SeverePunishmentFlags stay local
        }
        talk.ReplaceCommonWorldRumors(snapshot.rumors);
    }

    static T[] Copy<T>(T[] source, T[] destination)
    {
        if (destination == null || destination.Length != source.Length) return (T[])source.Clone();
        Array.Copy(source, destination, source.Length);
        return destination;
    }

    static byte[] Encode(Snapshot snapshot)
    {
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream, Encoding.UTF8))
        {
            writer.Write(FormatVersion);
            writer.Write(snapshot.factions.Count);
            foreach (var f in snapshot.factions)
            {
                writer.Write(f.id); writer.Write(f.power);
                writer.Write(f.ally1); writer.Write(f.ally2); writer.Write(f.ally3);
                writer.Write(f.enemy1); writer.Write(f.enemy2); writer.Write(f.enemy3);
                writer.Write(f.rulerPowerBonus); writer.Write(f.rulerNameSeed);
            }
            writer.Write(snapshot.regions.Length);
            foreach (var r in snapshot.regions)
            {
                if (r.price > 4000 || r.price < 250) throw new InvalidDataException("Invalid regional price.");
                writer.Write(r.values);
                foreach (bool x in r.flags) writer.Write(x);
                foreach (bool x in r.groups) writer.Write(x);
                writer.Write(r.price);
                writer.Write(r.persecutedTemple);
            }
            if (snapshot.rumors.Count > MaxRumors) throw new InvalidDataException("Too many common rumors.");
            writer.Write(snapshot.rumors.Count);
            foreach (var r in snapshot.rumors)
            {
                writer.Write(r.timeLimit);
                writer.Write(r.faction1); writer.Write(r.faction2); writer.Write(r.regionID);
                writer.Write(r.flags); writer.Write(r.type); writer.Write(r.textID);
                var variants = r.listRumorVariants;
                int count = variants != null ? variants.Count : 0;
                if (count == 0 || count > MaxVariants) throw new InvalidDataException("Invalid rumor variant count.");
                writer.Write(count);
                if (variants != null)
                    foreach (var variant in variants)
                    {
                        if (variant == null || variant.Length > MaxTokens)
                            throw new InvalidDataException("Invalid rumor text.");
                        writer.Write(variant.Length);
                        foreach (var token in variant)
                        {
                            writer.Write((int)token.formatting);
                            writer.Write(token.x); writer.Write(token.y);
                            WriteText(writer, token.text);
                            if (stream.Length > MaxBytes) throw new InvalidDataException("World snapshot exceeds size limit.");
                        }
                    }
                if (stream.Length > MaxBytes) throw new InvalidDataException("World snapshot exceeds size limit.");
            }
            writer.Flush();
            if (stream.Length > MaxBytes) throw new InvalidDataException("World snapshot exceeds size limit.");
            return stream.ToArray();
        }
    }

    static Snapshot Decode(byte[] data)
    {
        if (data == null || data.Length == 0 || data.Length > MaxBytes)
            throw new InvalidDataException("Invalid snapshot size.");
        using (var stream = new MemoryStream(data, false))
        using (var reader = new BinaryReader(stream, Encoding.UTF8))
        {
            if (reader.ReadInt32() != FormatVersion) throw new InvalidDataException("Unsupported snapshot format.");
            var snapshot = new Snapshot();
            int factions = ReadCount(reader, MaxFactions);
            if (factions == 0) throw new InvalidDataException("Empty faction data.");
            int lastId = int.MinValue;
            for (int i = 0; i < factions; ++i)
            {
                int id = reader.ReadInt32();
                if (i > 0 && id <= lastId) throw new InvalidDataException("Duplicate or unordered faction IDs.");
                lastId = id;
                snapshot.factions.Add(new FactionState
                {
                    id = id, power = reader.ReadInt32(),
                    ally1 = reader.ReadInt32(), ally2 = reader.ReadInt32(), ally3 = reader.ReadInt32(),
                    enemy1 = reader.ReadInt32(), enemy2 = reader.ReadInt32(), enemy3 = reader.ReadInt32(),
                    rulerPowerBonus = reader.ReadInt32(), rulerNameSeed = reader.ReadUInt32()
                });
            }
            if (reader.ReadInt32() != RegionCount) throw new InvalidDataException("Invalid regional count.");
            snapshot.regions = new RegionState[RegionCount];
            for (int i = 0; i < RegionCount; ++i)
            {
                var r = new RegionState
                {
                    values = ReadBytes(reader, RegionFlags),
                    flags = new bool[RegionFlags],
                    groups = new bool[RegionGroups]
                };
                for (int j = 0; j < r.flags.Length; ++j) r.flags[j] = ReadBool(reader);
                for (int j = 0; j < r.groups.Length; ++j) r.groups[j] = ReadBool(reader);
                r.price = reader.ReadUInt16();
                r.persecutedTemple = reader.ReadUInt16();
                if (r.price > 4000 || r.price < 250) throw new InvalidDataException("Invalid regional price.");
                snapshot.regions[i] = r;
            }
            int rumors = ReadCount(reader, MaxRumors);
            for (int i = 0; i < rumors; ++i)
            {
                var r = new TalkManager.RumorMillEntry
                {
                    rumorType = TalkManager.RumorType.CommonRumor,
                    timeLimit = reader.ReadUInt64(),
                    faction1 = reader.ReadInt32(), faction2 = reader.ReadInt32(), regionID = reader.ReadInt32(),
                    flags = reader.ReadInt32(), type = reader.ReadInt32(), textID = reader.ReadInt32(),
                    listRumorVariants = new List<TextFile.Token[]>()
                };
                int variants = ReadCount(reader, MaxVariants);
                if (variants == 0) throw new InvalidDataException("Rumor has no text variants.");
                for (int v = 0; v < variants; ++v)
                {
                    int tokens = ReadCount(reader, MaxTokens);
                    var variant = new TextFile.Token[tokens];
                    for (int t = 0; t < tokens; ++t)
                    {
                        int formatting = reader.ReadInt32();
                        int x = reader.ReadInt32(), y = reader.ReadInt32();
                        string text = ReadText(reader);
                        variant[t] = new TextFile.Token((TextFile.Formatting)formatting, text, x, y);
                    }
                    r.listRumorVariants.Add(variant);
                }
                snapshot.rumors.Add(r);
            }
            if (stream.Position != stream.Length) throw new InvalidDataException("Extra snapshot data.");
            return snapshot;
        }
    }

    static int ReadCount(BinaryReader reader, int max)
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > max) throw new InvalidDataException("Invalid snapshot count.");
        return count;
    }

    static byte[] ReadBytes(BinaryReader reader, int count)
    {
        byte[] bytes = reader.ReadBytes(count);
        if (bytes.Length != count) throw new EndOfStreamException();
        return bytes;
    }

    static bool ReadBool(BinaryReader reader)
    {
        byte b = reader.ReadByte();
        if (b > 1) throw new InvalidDataException("Invalid flag.");
        return b != 0;
    }

    static void WriteText(BinaryWriter writer, string text)
    {
        if (text == null) { writer.Write(-1); return; }
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > MaxTextBytes) throw new InvalidDataException("Rumor token too long.");
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    static string ReadText(BinaryReader reader)
    {
        int count = reader.ReadInt32();
        if (count == -1) return null;
        if (count < 0 || count > MaxTextBytes) throw new InvalidDataException("Invalid rumor token length.");
        return Encoding.UTF8.GetString(ReadBytes(reader, count));
    }

    static string Checksum(byte[] bytes)
    {
        // Deterministic FNV-1a 64: diagnostic equality check, not authentication.
        unchecked
        {
            ulong hash = 14695981039346656037UL;
            foreach (byte b in bytes) { hash ^= b; hash *= 1099511628211UL; }
            return hash.ToString("X16");
        }
    }

    public static string ConsoleStatus(params string[] args)
    {
        PlayerEntity player;
        TalkManager talk;
        if (!TryGame(out player, out talk)) return "World simulation data is not ready.";
        int region = GameManager.Instance.PlayerGPS != null ? GameManager.Instance.PlayerGPS.CurrentRegionIndex : -1;
        if (args != null && args.Length > 0 && (!int.TryParse(args[0], out region) || args.Length > 1))
            return "Usage: mp_worldstate [region index]";
        try
        {
            var snapshot = Capture(player, talk);
            byte[] bytes = Encode(snapshot);
            var sb = new StringBuilder();
            if (instance != null) instance.RefreshRoute();
            MultiplayerPartyManager.PartyClientState state;
            bool inParty = MultiplayerPartyManager.TryGetLocalWorldSimulationState(out state) && state != null;
            sb.AppendLine("World simulation sync: " + (!inParty ? "inactive" : (state.WorldSimulationSync ? "ON" : "OFF")));
            if (instance != null && instance.routeActive)
            {
                sb.AppendLine("Party " + instance.localParty + " epoch " + instance.localEpoch +
                    " leader " + instance.localLeader + " local " + instance.localId);
                sb.AppendLine("Local snapshot revision: " + instance.localRevision +
                    (instance.incompatible ? " (incompatible; local simulation)" :
                    instance.localId == instance.localLeader && !instance.leaderReady ? " (waiting for leadership seed)" :
                    instance.localRevision == 0UL ? " (waiting for first snapshot)" : ""));
                if (!string.IsNullOrEmpty(instance.lastError)) sb.AppendLine("Last error: " + instance.lastError);
            }
            else sb.AppendLine("Authority: local (solo or sync disabled)");
            sb.AppendLine("Checksum: " + Checksum(bytes) + " | Factions: " + snapshot.factions.Count +
                " | Regions: " + snapshot.regions.Length + " | Common rumors: " + snapshot.rumors.Count);
            if (region >= 0 && region < snapshot.regions.Length)
            {
                var r = snapshot.regions[region];
                sb.AppendLine("Region " + region + " | Price multiplier: " + (r.price / 10f).ToString("0.0") + "%");
                var names = new List<string>();
                for (int i = 0; i < r.flags.Length; ++i)
                    if (r.flags[i]) names.Add(((PlayerEntity.RegionDataFlags)i).ToString());
                sb.AppendLine("Conditions: " + (names.Count == 0 ? "none" : string.Join(", ", names.ToArray())));
                FactionFile.FactionData f;
                if (player.FactionData.FindFactionByTypeAndRegion((int)FactionFile.FactionTypes.Province, region, out f))
                    sb.AppendLine("Regional faction: " + f.name + " | Power: " + f.power +
                        " | Allies: " + f.ally1 + "," + f.ally2 + "," + f.ally3 +
                        " | Enemies: " + f.enemy1 + "," + f.enemy2 + "," + f.enemy3);
            }
            string output = sb.ToString();
            Debug.Log(Prefix + output);
            return output;
        }
        catch (Exception ex) { return "World-state diagnostic failed: " + ex.Message; }
    }
}
