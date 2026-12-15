using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using DaggerfallConnect.Arena2;
using DaggerfallConnect.FallExe;
using Mirror;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game.Items;
using DaggerfallWorkshop.Game.Entity;
using DaggerfallWorkshop.Game.Utility;
using DaggerfallWorkshop.Utility;
using DaggerfallWorkshop.Game.Questing;
using DaggerfallWorkshop.Game.MagicAndEffects;

public class LootCatcher : NetworkBehaviour
{
    public GameObject lootPrefab;
    public Transform[] locations;

    // Server authoritative state. These are static because every PlayerMultiplayer has a LootCatcher.
    static uint nextServerLootId = 1;
    static readonly Dictionary<uint, string> serverLootItemsById = new Dictionary<uint, string>();
    static readonly Dictionary<uint, int> serverLootVersionById = new Dictionary<uint, int>();
    // WorldContainerSync uses the EXISTING loot edit protocol with distinct server IDs.
    // This set affects only newly registered world containers, never corpses or drops.
    static readonly HashSet<uint> sessionWorldContainerIds = new HashSet<uint>();
    // A streamed inventory edit pins its record until the exact commit/ACK is sent.
    static readonly HashSet<uint> deferredWorldContainerForget = new HashSet<uint>();
    // Lifetime only. Each player-owned LootCatcher represents one connection.
    static readonly Dictionary<uint, HashSet<LootCatcher>> droppedLootReaders =
        new Dictionary<uint, HashSet<LootCatcher>>();
    readonly HashSet<uint> openedDroppedLoot = new HashSet<uint>();

    public void SetDroppedLootOpen(uint lootId, bool open)
    {
        if (!isLocalPlayer || lootId == 0 || IsCorpseLootId(lootId))
            return;
        CmdSetDroppedLootOpen(lootId, open);
    }

    [Command]
    void CmdSetDroppedLootOpen(uint lootId, bool open)
    {
        if (lootId == 0 || IsCorpseLootId(lootId))
            return;
        if (open)
        {
            if (!serverLootItemsById.ContainsKey(lootId))
                return;
            HashSet<LootCatcher> readers;
            if (!droppedLootReaders.TryGetValue(lootId, out readers))
            {
                readers = new HashSet<LootCatcher>();
                droppedLootReaders.Add(lootId, readers);
            }
            readers.Add(this);
            openedDroppedLoot.Add(lootId);
        }
        else
        {
            RemoveDroppedLootReader(lootId);
            DeleteEmptyClosedDrop(lootId);
        }
    }

    void RemoveDroppedLootReader(uint lootId)
    {
        openedDroppedLoot.Remove(lootId);
        HashSet<LootCatcher> readers;
        if (!droppedLootReaders.TryGetValue(lootId, out readers))
            return;
        readers.Remove(this);
        if (readers.Count == 0)
            droppedLootReaders.Remove(lootId);
    }

    static bool HasDroppedLootReaders(uint lootId)
    {
        HashSet<LootCatcher> readers;
        return droppedLootReaders.TryGetValue(lootId, out readers) && readers.Count != 0;
    }

    void DeleteEmptyClosedDrop(uint lootId)
    {
        string items;
        if (sessionWorldContainerIds.Contains(lootId) || lootEdits.ContainsKey(lootId) || HasDroppedLootReaders(lootId) ||
            !serverLootItemsById.TryGetValue(lootId, out items) ||
            !string.IsNullOrEmpty(items))
            return;
        serverLootItemsById.Remove(lootId);
        serverLootVersionById.Remove(lootId);
        rpcDisableLootById(lootId);
    }

    public override void OnStopServer()
    {
        ReleaseDisconnectedEdits();
        inboundUploads.Clear();
        completedEdits.Clear();
        // Relay cleanup through a surviving player, not the despawning identity.
        LootCatcher survivor = null;
        foreach (NetworkIdentity identity in NetworkServer.spawned.Values)
        {
            if (identity == null || identity == netIdentity) continue;
            var candidate = identity.GetComponent<LootCatcher>();
            if (candidate != null && candidate.isServer) { survivor = candidate; break; }
        }
        foreach (uint lootId in new List<uint>(openedDroppedLoot))
        {
            RemoveDroppedLootReader(lootId);
            if (survivor != null)
                survivor.DeleteEmptyClosedDrop(lootId);
            else if (!HasDroppedLootReaders(lootId))
            {
                string items;
                if (serverLootItemsById.TryGetValue(lootId, out items) && string.IsNullOrEmpty(items))
                {
                    serverLootItemsById.Remove(lootId);
                    serverLootVersionById.Remove(lootId);
                }
            }
        }
        base.OnStopServer();
    }


    // Local scene state. Also static so RPCs from any player's LootCatcher can find any local loot pile.
    static readonly Dictionary<uint, DaggerfallLoot> localLootById = new Dictionary<uint, DaggerfallLoot>();
    static readonly Dictionary<uint, string> localLootItemsById = new Dictionary<uint, string>();
    static readonly Dictionary<uint, int> localLootVersionById = new Dictionary<uint, int>();

    // Corpse loot uses the enemy NetworkIdentity.netId with a high-bit flag.
    // This keeps corpse loot IDs separate from dropped-loot IDs generated by nextServerLootId.
    const uint CorpseLootIdFlag = 0x80000000u;

    // Server corpse state can arrive before the local corpse marker exists on a client.
    // Store it here and apply it as soon as the local corpse registers.
    static readonly Dictionary<uint, string> pendingCorpseItemsById = new Dictionary<uint, string>();
    static readonly Dictionary<uint, int> pendingCorpseVersionById = new Dictionary<uint, int>();

    // Server-side timing gap: a client can kill/loot a network enemy while the listen-host
    // is paused in a popup/menu and has not yet produced/published its local corpse loot.
    // In that case the server receives a corpse loot update for a valid corpse lootId that
    // is not registered in serverLootItemsById yet. Do NOT reject+disable the client's loot
    // window; remember the client's remaining corpse contents and apply it when the server
    // corpse publish finally arrives.
    static readonly Dictionary<uint, string> serverPendingUnknownCorpseItemsById = new Dictionary<uint, string>();


    // One short edit transaction at a time per container, not an inventory-window lock.
    sealed class LootEdit
    {
        public LootCatcher owner;
        public uint request;
        public float startedRealtime;
    }
    static readonly Dictionary<uint, LootEdit> lootEdits = new Dictionary<uint, LootEdit>();
    uint nextEditRequest;
    static readonly HashSet<uint> clientInitializedCorpses = new HashSet<uint>();

    // Event-only diagnostics: no polling and no change to death/quest scheduling.
    static void TraceLootPause(string phase, uint id, string detail)
    {
        try
        {
            string enemyState = "not-corpse";
            if (IsCorpseLootId(id))
            {
                uint enemyId = id & ~CorpseLootIdFlag;
                NetworkIdentity identity;
                enemyState = "enemyNetId=" + enemyId + " serverEnemy=absent";
                if (NetworkServer.active && NetworkServer.spawned.TryGetValue(enemyId, out identity) && identity != null)
                {
                    var behaviour = identity.GetComponent<DaggerfallEntityBehaviour>();
                    enemyState = "enemyNetId=" + enemyId + " serverEnemy=present active=" + identity.gameObject.activeInHierarchy +
                        " hp=" + (behaviour != null && behaviour.Entity != null ? behaviour.Entity.CurrentHealth.ToString() : "unknown") +
                        " corpseAssigned=" + (behaviour != null && behaviour.CorpseLootContainer != null);
                }
            }
            var ui = DaggerfallUI.UIManager;
            string window = ui != null && ui.TopWindow != null ? ui.TopWindow.GetType().Name : "none";
            Debug.Log("[LootPauseProbe] phase=" + phase + " peer=" + (NetworkServer.active ? "host" : "client") +
                " lootId=" + id + " realtime=" + Time.realtimeSinceStartup.ToString("F3") +
                " gameTime=" + Time.time.ToString("F3") + " timeScale=" + Time.timeScale +
                " window=" + window + " " + enemyState + " " + detail);
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[LootPauseProbe] Diagnostic unavailable: " + ex.Message);
        }
    }

    // Bounded, reliable inventory transfer. A complete serialized item list can be much
    // larger than Mirror 57's WriteString limit. NEVER send it in a single string RPC.
    // One 4 KiB binary fragment per ordered/reliable Command/TargetRpc/ClientRpc.
    const int LootWireFragment = 4096;
    const int LootWireMaxFragments = 2048; // 8 MiB safety ceiling, not a loot-item limit.
    const int LootWireMaxAssemblies = 8; // per player, bounds incomplete transfers
    const byte UploadBegin = 1, UploadCommit = 2, UploadDrop = 3, UploadLegacy = 4, UploadPropertySeed = 5;
    sealed class LootWireAssembly
    {
        public byte[][] parts;
        public int received;
        public int bytes;
        public LootWireAssembly(int count) { parts = new byte[count][]; }
        public bool Add(int index, byte[] part)
        {
            if (index < 0 || index >= parts.Length || part == null || part.Length > LootWireFragment)
                return false;
            if (parts[index] == null)
            {
                parts[index] = part; received++; bytes += part.Length;
            }
            return received == parts.Length;
        }
        public string Read()
        {
            if (received != parts.Length) return null;
            var bytesOut = new byte[bytes];
            int offset = 0;
            foreach (byte[] part in parts)
            {
                Buffer.BlockCopy(part, 0, bytesOut, offset, part.Length);
                offset += part.Length;
            }
            return new System.Text.UTF8Encoding(false, true).GetString(bytesOut);
        }
    }
    readonly Dictionary<string, LootWireAssembly> inboundUploads = new Dictionary<string, LootWireAssembly>();
    readonly Dictionary<uint, LootWireAssembly> inboundDownstream = new Dictionary<uint, LootWireAssembly>();
    uint nextWireToken;
    uint nextNonEditUpload;
    static string UploadKey(uint id, uint request, byte phase)
    {
        return id.ToString() + ":" + request.ToString() + ":" + phase.ToString();
    }
    static byte[][] WireParts(string items)
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(items ?? string.Empty);
        int count = Math.Max(1, (bytes.Length + LootWireFragment - 1) / LootWireFragment);
        if (count > LootWireMaxFragments)
            throw new InvalidOperationException("Loot snapshot exceeds 8 MiB transfer safety limit.");
        byte[][] parts = new byte[count][];
        for (int i = 0; i < count; i++)
        {
            int len = Math.Min(LootWireFragment, bytes.Length - i * LootWireFragment);
            parts[i] = new byte[len];
            if (len > 0) Buffer.BlockCopy(bytes, i * LootWireFragment, parts[i], 0, len);
        }
        return parts;
    }
    void UploadLootText(uint id, uint request, byte phase, string items)
    {
        byte[][] parts = WireParts(items);
        for (int i = 0; i < parts.Length; i++)
            CmdLootUploadChunk(id, request, phase, i, parts.Length, parts[i]);
    }
    [Command]
    void CmdLootUploadChunk(uint id, uint request, byte phase, int index, int count, byte[] chunk)
    {
        if (count < 1 || count > LootWireMaxFragments || index < 0 || index >= count ||
            chunk == null || chunk.Length > LootWireFragment) return;
        if (phase == UploadCommit)
        {
            LootEdit edit;
            if (!lootEdits.TryGetValue(id, out edit) || edit.owner != this || edit.request != request)
                return;
        }
        string key = UploadKey(id, request, phase);
        LootWireAssembly a;
        if (index == 0 || !inboundUploads.TryGetValue(key, out a) || a.parts.Length != count)
        {
            if (!inboundUploads.ContainsKey(key) && inboundUploads.Count >= LootWireMaxAssemblies)
                return;
            a = new LootWireAssembly(count);
            inboundUploads[key] = a;
        }
        a.Add(index, chunk);
    }
    bool TakeUpload(uint id, uint request, byte phase, out string items)
    {
        string key = UploadKey(id, request, phase);
        LootWireAssembly a;
        items = null;
        if (!inboundUploads.TryGetValue(key, out a) || a.received != a.parts.Length)
            return false;
        inboundUploads.Remove(key);
        try { items = a.Read(); return items != null; }
        catch (Exception ex) { Debug.LogError("[LootWire] Invalid upload: " + ex); return false; }
    }
    uint SendTargetLootText(NetworkConnection conn, string items)
    {
        uint token = ++nextWireToken;
        byte[][] parts = WireParts(items);
        for (int i = 0; i < parts.Length; i++)
            TargetLootWireChunk(conn, token, i, parts.Length, parts[i]);
        return token;
    }
    uint SendBroadcastLootText(string items)
    {
        uint token = ++nextWireToken;
        byte[][] parts = WireParts(items);
        for (int i = 0; i < parts.Length; i++)
            RpcLootWireChunk(token, i, parts.Length, parts[i]);
        return token;
    }
    [TargetRpc]
    void TargetLootWireChunk(NetworkConnection conn, uint token, int index, int count, byte[] chunk)
    {
        AcceptDownstreamChunk(token, index, count, chunk);
    }
    [ClientRpc]
    void RpcLootWireChunk(uint token, int index, int count, byte[] chunk)
    {
        AcceptDownstreamChunk(token, index, count, chunk);
    }
    void AcceptDownstreamChunk(uint token, int index, int count, byte[] chunk)
    {
        if (count < 1 || count > LootWireMaxFragments || index < 0 || index >= count ||
            chunk == null || chunk.Length > LootWireFragment) return;
        LootWireAssembly a;
        if (index == 0 || !inboundDownstream.TryGetValue(token, out a) || a.parts.Length != count)
        {
            if (!inboundDownstream.ContainsKey(token) && inboundDownstream.Count >= LootWireMaxAssemblies)
                return;
            a = new LootWireAssembly(count);
            inboundDownstream[token] = a;
        }
        a.Add(index, chunk);
    }
    bool TakeDownstreamText(uint token, out string items)
    {
        items = null;
        LootWireAssembly a;
        if (!inboundDownstream.TryGetValue(token, out a) || a.received != a.parts.Length)
        {
            Debug.LogError("[LootWire] Missing reliable downstream fragments token=" + token);
            return false;
        }
        inboundDownstream.Remove(token);
        try { items = a.Read(); return items != null; }
        catch (Exception ex) { Debug.LogError("[LootWire] Invalid downstream UTF8: " + ex); return false; }
    }

    // Receipts survive a lost/delayed TargetRpc so re-sending the exact same commit
    // yields an ACK, not a second item transfer. Removed only after client confirms.
    sealed class LootCommitReceipt
    {
        public int version;
        public string items;
    }
    readonly Dictionary<ulong, LootCommitReceipt> completedEdits = new Dictionary<ulong, LootCommitReceipt>();
    static ulong EditKey(uint id, uint request) { return ((ulong)id << 32) | request; }
    sealed class PendingClientEdit
    {
        public uint id, request;
        public string items;
        public string[] consumed;
        public float retryAt;
        public int attempts;
    }
    readonly Dictionary<ulong, PendingClientEdit> pendingClientEdits = new Dictionary<ulong, PendingClientEdit>();

    // The player NetworkBehaviour, not the disposable corpse marker, owns retries.
    // Closing an inventory or unloading a corpse therefore never traps an open UI.
    void Update()
    {
        if (!isLocalPlayer || !NetworkClient.active || pendingClientEdits.Count == 0) return;
        foreach (var pair in new List<PendingClientEdit>(pendingClientEdits.Values))
        {
            if (Time.realtimeSinceStartup >= pair.retryAt)
                SendPendingCommit(pair);
        }
    }
    void SendPendingCommit(PendingClientEdit edit)
    {
        edit.retryAt = Time.realtimeSinceStartup + 6f; // retry cadence, NOT a lock expiry.
        ++edit.attempts;
        try
        {
            UploadLootText(edit.id, edit.request, UploadCommit, edit.items);
            CmdCommitLootEdit(edit.id, edit.request, edit.consumed);
            if (edit.attempts > 1)
                Debug.LogWarning("[LootWire] Retried commit id=" + edit.id + " request=" + edit.request + " attempt=" + edit.attempts);
        }
        catch (Exception ex)
        {
            Debug.LogError("[LootWire] Commit transport failure, retry retained: " + ex);
            if (edit.attempts == 1)
                DaggerfallUI.AddHUDText("Loot transfer pending. You may close the inventory; retrying safely.");
        }
    }
    public void RequestPropertyContainer(string scope, string key, string ownerSeed, int archive, int record, int image)
    {
        if (!isLocalPlayer) return;
        uint upload = ++nextNonEditUpload;
        if (ownerSeed != null) UploadLootText(0, upload, UploadPropertySeed, ownerSeed);
        CmdRequestPropertyContainer(scope, key, upload, ownerSeed != null, archive, record, image);
    }

    [Command]
    void CmdRequestPropertyContainer(string scope, string key, uint upload, bool hasSeed, int archive, int record, int image)
    {
        string seed = null;
        if (hasSeed && !TakeUpload(0, upload, UploadPropertySeed, out seed)) return;
        MultiplayerPropertyStorage.ServerRecord property;
        if (!MultiplayerPropertyStorage.ServerRequest(netId, scope, key, seed, archive, record, image, out property)) return;
        int version; string items;
        if (!ServerReadWorldContainer(property.id, out version, out items)) return;
        SendPropertySnapshot(connectionToClient, property, version, items, false);
    }

    void SendPropertySnapshot(NetworkConnection conn, MultiplayerPropertyStorage.ServerRecord property, int version, string items, bool persist)
    {
        TargetPropertySnapshot(conn, property.scope, property.key, property.id, version,
            SendTargetLootText(conn, items), property.archive, property.record, property.image, persist);
    }

    [TargetRpc]
    void TargetPropertySnapshot(NetworkConnection conn, string scope, string key, uint id, int version, uint payload,
        int archive, int record, int image, bool persist)
    {
        string items;
        if (TakeDownstreamText(payload, out items))
            MultiplayerPropertyStorage.ReceiveSnapshot(scope, key, id, version, items, archive, record, image, persist);
    }

    public static bool ServerHasLootEdit(uint id) { return lootEdits.ContainsKey(id); }
    public uint RequestLootEdit(uint id, int version) { return ++nextEditRequest; }

    public void SendLootEditRequest(uint id, int version, uint request, string partySelection = "")
    {
        if (!isLocalPlayer) return;
        var corpse = IsCorpseLootId(id) ? FindLocalLootById(id) : null;
        string corpseItems = corpse != null && version == 0 ? SerializeLootItems(corpse) : string.Empty;
        UploadLootText(id, request, UploadBegin, corpseItems);
        CmdBeginLootEdit(id, version, request, partySelection);
    }

    public void CommitLootEdit(uint id, uint request, string items, string[] partyConsumed = null)
    {
        if (!isLocalPlayer) return;
        ulong key = EditKey(id, request);
        PendingClientEdit pending;
        if (!pendingClientEdits.TryGetValue(key, out pending))
        {
            pending = new PendingClientEdit { id = id, request = request,
                items = items ?? string.Empty, consumed = partyConsumed };
            pendingClientEdits[key] = pending;
        }
        SendPendingCommit(pending);
    }

    // Explicit cancellation is only legal BEFORE the local inventory action ran.
    // A committed local action must be delivered, never silently rolled back.
    public void CancelUnexecutedLootEdit(uint id, uint request)
    {
        if (isLocalPlayer && id != 0 && request != 0)
            CmdCancelUnexecutedLootEdit(id, request);
    }
    [Command]
    void CmdCancelUnexecutedLootEdit(uint id, uint request)
    {
        inboundUploads.Remove(UploadKey(id, request, UploadBegin));
        inboundUploads.Remove(UploadKey(id, request, UploadCommit));
        if (completedEdits.ContainsKey(EditKey(id, request))) return;
        LootEdit edit;
        if (!lootEdits.TryGetValue(id, out edit) || edit.owner != this || edit.request != request)
            return;
        // No client commit was received: this request is declared unexecuted.
        lootEdits.Remove(id);
        PartyQuestLootOverlay.ServerCommit(netId, id, request, null);
        if (deferredWorldContainerForget.Contains(id)) ServerForgetWorldContainer(id);
        Debug.Log("[LootTransaction] canceled unexecuted request=" + request + " lootId=" + id);
    }

    [Command]
    void CmdBeginLootEdit(uint id, int version, uint request, string partySelection)
    {
        string corpseItems;
        if (!TakeUpload(id, request, UploadBegin, out corpseItems))
        {
            Debug.LogError("[LootWire] Incomplete begin snapshot; request=" + request + " lootId=" + id);
            TargetLootEditGrant(connectionToClient, id, request, false, -1, SendTargetLootText(connectionToClient, ""));
            return;
        }
        if (!MultiplayerPropertyStorage.ServerCanEdit(id, netId))
        {
            TargetLootEditGrant(connectionToClient, id, request, false, -1, SendTargetLootText(connectionToClient, ""));
            return;
        }
        if (!serverLootItemsById.ContainsKey(id))
            TryInitializePausedCorpse(id, version, corpseItems);
        string items;
        int current;
        if (!serverLootItemsById.TryGetValue(id, out items) ||
            !serverLootVersionById.TryGetValue(id, out current))
        {
            TraceLootPause("request-rejected", id, "reason=unregistered requester=" + netId + " request=" + request + " clientVersion=" + version);
            TargetLootEditGrant(connectionToClient, id, request, false, -1, SendTargetLootText(connectionToClient, ""));
            return;
        }
        LootEdit edit;
        bool available = !lootEdits.TryGetValue(id, out edit);
        bool sameCorpseContents = current != 0 || !clientInitializedCorpses.Contains(id) ||
            string.Equals(corpseItems, items, StringComparison.Ordinal);
        bool accepted = available && current == version && sameCorpseContents;
        bool overlayRejected = false;
        if (accepted)
        {
            accepted = PartyQuestLootOverlay.ServerReserve(connectionToClient, id, request, partySelection);
            overlayRejected = !accepted;
        }
        if (accepted)
            lootEdits[id] = new LootEdit { owner = this, request = request, startedRealtime = Time.realtimeSinceStartup };
        TraceLootPause(accepted ? "request-granted" : "request-rejected", id,
            "reason=" + (accepted ? "ready" : (!available ? "reserved" : (current != version ? "version-mismatch" :
                (!sameCorpseContents ? "corpse-content-mismatch" : (overlayRejected ? "quest-reservation-refused" : "unknown"))))) +
            " requester=" + netId + " request=" + request + " clientVersion=" + version + " serverVersion=" + current +
            (!available ? " holder=" + (edit.owner != null ? edit.owner.netId.ToString() : "gone") +
                " holderRequest=" + edit.request + " heldSeconds=" + (Time.realtimeSinceStartup - edit.startedRealtime).ToString("F3") : ""));
        Debug.Log("[LootTransaction] request=" + request + " lootId=" + id +
            " accepted=" + accepted + " version=" + current);
        TargetLootEditGrant(connectionToClient, id, request, accepted, current,
            SendTargetLootText(connectionToClient, items));
    }

    // Only bridges the demonstrated paused-host initialization gap. It never
    // replaces an existing record or accepts a living/unknown enemy as loot.
    bool TryInitializePausedCorpse(uint id, int version, string items)
    {
        if (!NetworkServer.active || Time.timeScale != 0f || version != 0 ||
            !IsCorpseLootId(id) || string.IsNullOrEmpty(items) || items.Length > 262144)
            return false;
        NetworkIdentity enemy;
        if (!NetworkServer.spawned.TryGetValue(id & ~CorpseLootIdFlag, out enemy) || enemy == null)
            return false;
        var behaviour = enemy.GetComponent<DaggerfallEntityBehaviour>();
        if (enemy.GetComponent<SetupDemoEnemy>() == null || behaviour == null ||
            behaviour.Entity == null || behaviour.Entity.CurrentHealth > 0 ||
            behaviour.CorpseLootContainer != null)
            return false;

        serverLootItemsById[id] = items;
        serverLootVersionById[id] = 0;
        clientInitializedCorpses.Add(id);
        TraceLootPause("client-corpse-initialized", id, "requester=" + netId);
        rpcRegisterCorpseLoot(id, 0, items);
        return true;
    }

    [TargetRpc]
    void TargetLootEditGrant(NetworkConnection target, uint id, uint request, bool accepted, int version, uint payload)
    {
        string items;
        if (!TakeDownstreamText(payload, out items))
        {
            // Missing grant is NOT permission to execute an inventory action.
            if (accepted) CmdCancelUnexecutedLootEdit(id, request);
            return;
        }
        TraceLootPause("grant-received", id, "request=" + request + " accepted=" + accepted + " serverVersion=" + version);
        var loot = FindLocalLootById(id);
        var sync = loot == null ? null : loot.GetComponent<LootMultiplayer>();
        try
        {
            if (sync != null && sync.ReceiveEditGrant(request, accepted, version, items)) return;
        }
        catch (Exception ex)
        {
            Debug.LogError("[LootTransaction] Grant callback failed, recovering reservation: " + ex);
            if (sync != null && sync.EditGranted)
            {
                // Local action may already have transferred an item. Commit its real state.
                sync.CompleteEdit();
                return;
            }
            // Failure before an approved action ran: safe to cancel.
            if (sync != null) sync.ClearUnexecutedRequest(request);
        }
        // The window/scene vanished before permission arrived. NO action ran.
        if (accepted) CmdCancelUnexecutedLootEdit(id, request);
    }

    [Command]
    void CmdCommitLootEdit(uint id, uint request, string[] partyConsumed)
    {
        ulong key = EditKey(id, request);
        LootCommitReceipt receipt;
        if (completedEdits.TryGetValue(key, out receipt))
        {
            // Re-send exactly the recorded result even if an empty drop has since
            // been deleted, or someone else changed the same loot container.
            TargetLootEditCommitted(connectionToClient, id, request, receipt.version,
                SendTargetLootText(connectionToClient, receipt.items));
            return;
        }
        LootEdit edit;
        if (!lootEdits.TryGetValue(id, out edit) || edit.owner != this || edit.request != request)
        {
            inboundUploads.Remove(UploadKey(id, request, UploadCommit));
            return;
        }
        string items;
        if (!TakeUpload(id, request, UploadCommit, out items))
        {
            Debug.LogWarning("[LootWire] Incomplete commit; reservation retained for exact retry lootId=" + id + " request=" + request);
            return;
        }
        string previous;
        int version;
        if (!serverLootItemsById.TryGetValue(id, out previous) ||
            !serverLootVersionById.TryGetValue(id, out version))
        {
            Debug.LogError("[LootWire] Reserved loot record disappeared id=" + id + " request=" + request);
            return;
        }
        if (!MultiplayerPropertyStorage.ServerAcceptCommit(id, items)) return;
        serverLootItemsById[id] = items;
        if (items != previous) ++version;
        serverLootVersionById[id] = version;
        TraceLootPause("commit", id, "requester=" + netId + " request=" + request + " heldSeconds=" + (Time.realtimeSinceStartup - edit.startedRealtime).ToString("F3"));
        PartyQuestLootOverlay.ServerCommit(netId, id, request, partyConsumed);
        lootEdits.Remove(id);
        completedEdits[key] = new LootCommitReceipt { version = version, items = items };
        Debug.Log("[LootTransaction] committed request=" + request + " lootId=" + id + " version=" + version);
        TargetLootEditCommitted(connectionToClient, id, request, version,
            SendTargetLootText(connectionToClient, items));
        MultiplayerPropertyStorage.ServerRecord property;
        if (MultiplayerPropertyStorage.ServerRecordFor(id, out property))
        {
            foreach (var conn in MultiplayerPropertyStorage.ServerRecipients(property))
                SendPropertySnapshot(conn, property, version, items, true);
        }
        else rpcReplaceLootContents(id, version, items);
        if (deferredWorldContainerForget.Contains(id)) ServerForgetWorldContainer(id);
        else if (!IsCorpseLootId(id)) DeleteEmptyClosedDrop(id);
    }

    [TargetRpc]
    void TargetLootEditCommitted(NetworkConnection target, uint id, uint request, int version, uint payload)
    {
        string items;
        if (!TakeDownstreamText(payload, out items)) return; // sender retains its exact pending commit
        pendingClientEdits.Remove(EditKey(id, request));
        var loot = FindLocalLootById(id);
        var sync = loot == null ? null : loot.GetComponent<LootMultiplayer>();
        if (sync != null) sync.ReceiveEditCommit(request, version, items);
        // Receipt is confirmed after applying; no timeout or guessing is involved.
        CmdConfirmLootEdit(id, request);
    }
    [Command]
    void CmdConfirmLootEdit(uint id, uint request)
    {
        completedEdits.Remove(EditKey(id, request));
    }

    public void ApplyLootEditSnapshot(uint id, int version, string items)
    {
        ApplyReplaceLootContents(id, version, items);
    }

    // Session-world-container registration API. No changes to CmdBeginLootEdit,
    // CmdCommitLootEdit, grants, commits, snapshots, or LootMultiplayer are necessary.
    // Intentionally uses the same server dictionaries and network IDs as normal loot.
    public static uint ServerRegisterWorldContainer(string contents)
    {
        if (!NetworkServer.active || nextServerLootId == 0 || nextServerLootId >= 0x80000000u)
            return 0;
        uint id = nextServerLootId++;
        serverLootItemsById[id] = contents ?? string.Empty;
        serverLootVersionById[id] = 0;
        sessionWorldContainerIds.Add(id);
        return id;
    }

    public static bool ServerReadWorldContainer(uint id, out int version, out string contents)
    {
        version = -1;
        contents = null;
        return NetworkServer.active && sessionWorldContainerIds.Contains(id) &&
               serverLootVersionById.TryGetValue(id, out version) &&
               serverLootItemsById.TryGetValue(id, out contents);
    }

    public static void ServerForgetWorldContainer(uint id)
    {
        if (!NetworkServer.active || !sessionWorldContainerIds.Contains(id)) return;
        if (lootEdits.ContainsKey(id))
        {
            deferredWorldContainerForget.Add(id);
            return;
        }
        deferredWorldContainerForget.Remove(id);
        sessionWorldContainerIds.Remove(id);
        serverLootItemsById.Remove(id);
        serverLootVersionById.Remove(id);
        lootEdits.Remove(id);
    }

    public static void ServerForgetAllWorldContainers()
    {
        foreach (uint id in new List<uint>(sessionWorldContainerIds))
        {
            // A live session can unload an area while an edit is in progress.
            // Full shutdown is different: all peers are gone and no commit can arrive.
            if (NetworkServer.active && lootEdits.ContainsKey(id))
            {
                deferredWorldContainerForget.Add(id);
                continue;
            }
            lootEdits.Remove(id);
            serverLootItemsById.Remove(id);
            serverLootVersionById.Remove(id);
            sessionWorldContainerIds.Remove(id);
            deferredWorldContainerForget.Remove(id);
        }
    }

    // Attach the existing LootMultiplayer to an ordinary, LOCAL non-networked
    // container. The world bridge alone owns area/unload cleanup. Removing
    // a terrain object must never send the usual dropped-pile deletion notice.
    public static bool BindWorldContainer(uint id, int version, DaggerfallLoot loot, string contents)
    {
        if (!NetworkClient.active || id == 0 || IsCorpseLootId(id) || loot == null ||
            WorldContainerSync.RejectSharedFurnitureSnapshot(loot) ||
            (loot.ContainerType != LootContainerTypes.RandomTreasure &&
             loot.ContainerType != LootContainerTypes.HouseContainers))
            return false;
        LootCatcher catcher = FindAnyUsableLootCatcher();
        if (catcher == null) return false;
        LootMultiplayer bound = loot.GetComponent<LootMultiplayer>();
        if (bound != null && bound.lootId != 0 && bound.lootId != id) return false;
        catcher.RegisterLocalLoot(id, version, loot, contents ?? string.Empty);
        bound = loot.GetComponent<LootMultiplayer>();
        if (bound != null) bound.SuppressRemovalNotification();
        catcher.ApplyLootEditSnapshot(id, version, contents ?? string.Empty);
        return true;
    }

    // Same local edit/reservation bridge, but property snapshots are exact save
    // item data and may only be bound to the selected owner-specific container.
    public static bool BindPropertyContainer(uint id, int version, DaggerfallLoot loot, string items)
    {
        if (!NetworkClient.active || id == 0 || loot == null || !MultiplayerPropertyStorage.IsBinding(id, loot)) return false;
        var catcher = FindAnyUsableLootCatcher();
        return catcher != null && catcher.ApplyPropertyContents(id, version, loot, items);
    }

    bool ApplyPropertyContents(uint id, int version, DaggerfallLoot loot, string items)
    {
        if (!MultiplayerPropertyStorage.IsBinding(id, loot) || !MultiplayerPropertyStorage.IsPropertyPayload(items)) return false;
        var sync = loot.GetComponent<LootMultiplayer>();
        if (sync != null && sync.lootId != 0 && sync.lootId != id) return false;
        int applied;
        if (localLootVersionById.TryGetValue(id, out applied) && version < applied) return true;
        if (sync != null && sync.DeferSnapshot(version, items)) return true;
        if (sync != null) sync.BeginNetworkApply();
        try
        {
            MultiplayerPropertyStorage.ApplyExact(loot, items);
            if (sync == null || sync.lootId == 0)
            {
                RegisterLocalLoot(id, version, loot, items, false);
                sync = loot.GetComponent<LootMultiplayer>();
            }
            else
            {
                localLootById[id] = loot;
                localLootVersionById[id] = version;
                localLootItemsById[id] = items;
                sync.ConfigureNetworkLoot(id, version, items);
            }
            if (sync != null) sync.SuppressRemovalNotification();
            TryRefreshOpenLootWindow(loot, "property-snapshot");
            return true;
        }
        catch (Exception ex)
        {
            Debug.LogError("[PropertyStorage] Could not apply inventory: " + ex);
            return false;
        }
        finally { if (sync != null) sync.EndNetworkApply(); }
    }

    public static void UnbindWorldContainer(uint id, DaggerfallLoot loot)
    {
        if (id == 0 || IsCorpseLootId(id)) return;
        DaggerfallLoot registered;
        if (!localLootById.TryGetValue(id, out registered) ||
            (registered != null && registered != loot)) return;
        if (loot != null)
        {
            var sync = loot.GetComponent<LootMultiplayer>();
            if (sync != null && sync.lootId == id)
            {
                sync.SuppressRemovalNotification();
                UnityEngine.Object.Destroy(sync);
            }
        }
        localLootById.Remove(id);
        localLootItemsById.Remove(id);
        localLootVersionById.Remove(id);
    }

    void ReleaseDisconnectedEdits()
    {
        PartyQuestLootOverlay.ServerRelease(netId);
        var remove = new List<uint>();
        foreach (var entry in lootEdits)
            if (entry.Value.owner == this) remove.Add(entry.Key);
        foreach (uint id in remove) lootEdits.Remove(id);
    }

    public static uint BuildCorpseLootId(uint enemyNetId)
    {
        return CorpseLootIdFlag | enemyNetId;
    }

    public static bool IsCorpseLootId(uint lootId)
    {
        return (lootId & CorpseLootIdFlag) != 0;
    }

    static bool TryGetCorpseLootIdFromEnemy(GameObject enemy, out uint corpseLootId)
    {
        corpseLootId = 0;

        if (enemy == null)
            return false;

        if (!NetworkClient.active && !NetworkServer.active)
            return false;

        NetworkIdentity networkIdentity = enemy.GetComponent<NetworkIdentity>();
        if (networkIdentity == null || networkIdentity.netId == 0)
            return false;

        corpseLootId = BuildCorpseLootId(networkIdentity.netId);
        return true;
    }

    static LootCatcher FindAnyUsableLootCatcher()
    {
        if (PlayerMultiplayer.localPlayer != null)
        {
            LootCatcher local = PlayerMultiplayer.localPlayer.GetComponent<LootCatcher>();
            if (local != null)
                return local;
        }

        LootCatcher[] catchers = FindObjectsOfType<LootCatcher>();
        for (int i = 0; i < catchers.Length; i++)
        {
            if (catchers[i] != null && catchers[i].isLocalPlayer)
                return catchers[i];
        }

        if (catchers != null && catchers.Length > 0)
            return catchers[0];

        return null;
    }

    // Called from GameObjectHelper as soon as the local corpse marker exists.
    // This only establishes the local corpse <-> corpseLootId mapping. The server will publish
    // authoritative contents later after the normal DFU death/loot flow has populated the corpse.
    public static void RegisterLocalCorpseLootFromEnemy(GameObject enemy, DaggerfallLoot corpseLoot)
    {
        uint corpseLootId;
        if (!TryGetCorpseLootIdFromEnemy(enemy, out corpseLootId))
            return;

        if (corpseLoot == null)
            return;

        LootCatcher catcher = FindAnyUsableLootCatcher();
        if (catcher == null)
        {
            Debug.LogWarning("[LootCatcher] Could not register local corpse loot because no LootCatcher exists. corpseLootId=" + corpseLootId);
            return;
        }

        TraceLootPause("local-corpse-created", corpseLootId, "items=" + corpseLoot.Items.Count);
        string localItems = SerializeLootItems(corpseLoot);
        catcher.RegisterLocalCorpseLoot(corpseLootId, 0, corpseLoot, localItems, "local-corpse-created");

        // Party quest loot stays out of the global snapshot above. Register the local
        // corpse with the party overlay so only the owning party receives those items.
        PartyQuestLootOverlay.OnLocalCorpseRegistered(enemy, corpseLoot);
    }

    // Called from DaggerfallEntityBehaviour on the server after the normal DFU death event has
    // produced the corpse container. This publishes the authoritative initial corpse contents.
    public static void ServerPublishCorpseLootFromEnemy(GameObject enemy, DaggerfallLoot corpseLoot)
    {
        if (!NetworkServer.active)
            return;

        uint corpseLootId;
        if (!TryGetCorpseLootIdFromEnemy(enemy, out corpseLootId))
            return;

        if (corpseLoot == null)
            return;

        LootCatcher catcher = FindAnyUsableLootCatcher();
        if (catcher == null)
        {
            Debug.LogWarning("[LootCatcher] Could not publish corpse loot because no LootCatcher exists. corpseLootId=" + corpseLootId);
            return;
        }

        string authoritativeItems = SerializeLootItems(corpseLoot);
        catcher.ServerPublishCorpseLoot(corpseLootId, corpseLoot, authoritativeItems);
        CaptureCorpse(enemy, corpseLootId, corpseLoot);
    }

    // Appearance/location only. Inventory remains in the existing authoritative ledger.
    public struct CorpseAppearance
    {
        public uint id;
        public ulong sequence;
        public string area; // D:instance, B:region/location/key, or E (DF world coordinates)
        public Vector3 localPosition;
        public double worldX, worldZ;
        public float exteriorY;
        public float groundProbeY;
        public int mapPixelX, mapPixelY;
        public int archive, record;
        public ulong loadId;
        public string entityName;
        public bool isEnemyClass;
        public bool mirroredX;
    }
    sealed class CorpseLedger
    {
        public DaggerfallDungeon dungeon; // only dungeon lifetime depends on this Unity object
        public readonly List<CorpseAppearance> corpses = new List<CorpseAppearance>();
    }
    sealed class PendingCorpse
    {
        public CorpseAppearance appearance;
        public int version;
        public string items;
    }
    // Exterior buckets are 409.6 Unity units wide, expressed in DF world units.
    // A 225-unit query touches at most 3x3 buckets; no scan of all world corpses.
    const double CorpseCellDF = 16384.0;
    const double CorpseReplayRadiusDF = 225.0 * 40.0;
    static readonly Dictionary<string, CorpseLedger> corpseLedgers = new Dictionary<string, CorpseLedger>();
    static readonly HashSet<uint> capturedCorpseIds = new HashSet<uint>();
    static ulong corpseSequence;
    static readonly HashSet<uint> retiredCorpseIds = new HashSet<uint>();
    // An unoccupied-area grace timer belongs to the individual corpse, not to a shared
    // exterior map pixel. This avoids newly added or actively edited corpses inheriting
    // another corpse's already-expired cleanup timer.
    static readonly Dictionary<uint, float> corpseUnloadedSince = new Dictionary<uint, float>();
    // StreamingWorld exposes TerrainDistance=1..4 locally; it is not network-synced.
    // Preserve exterior corpses across every *possible* client loaded-terrain range,
    // rather than retiring loot still visible to a client with TerrainDistance=4.
    const int CorpseExteriorMaxTerrainDistance = 4;
    static float nextCorpseCleanup;

    readonly Queue<PendingCorpse> pendingCorpses = new Queue<PendingCorpse>();
    // New corpses should not wait behind historical replay pages. Keep the same
    // bounded creation budget, with priority for live publications.
    sealed class LiveCorpse
    {
        public PendingCorpse pending;
        public Transform root;
        public float expires;
    }
    readonly Queue<LiveCorpse> liveCorpses = new Queue<LiveCorpse>();
    readonly Dictionary<uint, DaggerfallLoot> liveCorpseMarkers = new Dictionary<uint, DaggerfallLoot>();
    string replayArea;
    Transform replayRoot;
    int replayWorldX, replayWorldZ;
    uint replayRequest;
    ulong replayCursor;
    bool replayWaiting;
    float replayNextRequest, replayDeadline, serverNextCorpseRequest;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void InstallCorpseReplayReset()
    {
        Mirror.NetworkManager.SessionStopped -= ResetCorpseReplaySession;
        Mirror.NetworkManager.SessionStopped += ResetCorpseReplaySession;
    }
    static void ResetCorpseReplaySession()
    {
        corpseLedgers.Clear(); capturedCorpseIds.Clear(); retiredCorpseIds.Clear(); corpseUnloadedSince.Clear(); nextCorpseCleanup = 0; corpseSequence = 0;
        currentCorpseAreaFrame = -1; cachedCorpseArea = null; cachedCorpseRoot = null;
        // Enemy IDs can be reused in a new session. Other container types are untouched.
        foreach (uint id in new List<uint>(localLootById.Keys))
            if (IsCorpseLootId(id)) localLootById.Remove(id);
        foreach (uint id in new List<uint>(localLootItemsById.Keys))
            if (IsCorpseLootId(id)) localLootItemsById.Remove(id);
        foreach (uint id in new List<uint>(localLootVersionById.Keys))
            if (IsCorpseLootId(id)) localLootVersionById.Remove(id);
        foreach (uint id in new List<uint>(serverLootItemsById.Keys))
            if (IsCorpseLootId(id)) serverLootItemsById.Remove(id);
        foreach (uint id in new List<uint>(serverLootVersionById.Keys))
            if (IsCorpseLootId(id)) serverLootVersionById.Remove(id);
        pendingCorpseItemsById.Clear(); pendingCorpseVersionById.Clear();
        serverPendingUnknownCorpseItemsById.Clear(); clientInitializedCorpses.Clear();
    }
    static string CorpseLocationText(string value)
    {
        value = (value ?? string.Empty).Trim();
        return value.Length <= 96 ? value : value.Substring(0, 96);
    }
    public static string CorpseBuildingArea(string region, string location, int key)
    {
        if (key == 0 || string.IsNullOrEmpty(region) || string.IsNullOrEmpty(location)) return null;
        // Lengths delimit names rather than relying on a character not occurring in them.
        region = CorpseLocationText(region); location = CorpseLocationText(location);
        return "B:" + region.Length + ":" + region + location.Length + ":" + location + ":" + key;
    }
    static int currentCorpseAreaFrame = -1;
    static string cachedCorpseArea;
    static Transform cachedCorpseRoot;
    public static string CurrentCorpseArea(out Transform root)
    {
        // Every corpse culler can share the local context lookup in this frame.
        if (currentCorpseAreaFrame != Time.frameCount)
        {
            cachedCorpseArea = ComputeCurrentCorpseArea(out cachedCorpseRoot);
            currentCorpseAreaFrame = Time.frameCount;
        }
        root = cachedCorpseRoot;
        return cachedCorpseArea;
    }
    static string ComputeCurrentCorpseArea(out Transform root)
    {
        root = null;
        try
        {
        var game = GameManager.Instance;
        var enter = game != null ? game.PlayerEnterExit : null;
        if (enter == null || game.PlayerGPS == null || game.PlayerObject == null) return null;
        if (enter.IsPlayerInsideDungeon)
        {
            var dungeon = enter.Dungeon;
            if (dungeon == null || !dungeon.isSet || string.IsNullOrEmpty(dungeon.DungeonInstanceId)) return null;
            root = dungeon.transform;
            return "D:" + dungeon.DungeonInstanceId;
        }
        if (enter.IsPlayerInsideBuilding)
        {
            if (enter.Interior == null) return null;
            int key = enter.BuildingDiscoveryData.buildingKey;
            if (key == 0) key = enter.Interior.EntryDoor.buildingKey;
            var gps = game.PlayerGPS;
            string region = gps.CurrentLocalizedRegionName;
            if (string.IsNullOrEmpty(region)) region = gps.CurrentRegionName;
            string location = gps.CurrentLocalizedLocationName;
            if (string.IsNullOrEmpty(location) && gps.HasCurrentLocation) location = gps.CurrentLocation.Name;
            root = enter.Interior.transform;
            return CorpseBuildingArea(region, location, key);
        }
        root = game.StreamingTarget != null ? game.StreamingTarget.transform : null;
        return root != null ? "E" : null;
        }
        catch
        {
            // PlayerGPS/building discovery can be between locations during loading.
            // Retry next frame; do not terminate the replay coroutine permanently.
            root = null;
            return null;
        }
    }
    static string ServerCorpseArea(PositionMultiplayer position)
    {
        if (position == null || !position.EnemyInterestLocationKnown) return null;
        switch (position.EnemyInterestState)
        {
            case PositionMultiplayer.PartyLocationState.DungeonInterior:
                return string.IsNullOrEmpty(position.EnemyInterestDungeonId) ? null : "D:" + position.EnemyInterestDungeonId;
            case PositionMultiplayer.PartyLocationState.BuildingInterior:
                return CorpseBuildingArea(position.EnemyInterestRegion, position.EnemyInterestLocation, position.EnemyInterestBuildingKey);
            case PositionMultiplayer.PartyLocationState.Wilderness:
            case PositionMultiplayer.PartyLocationState.ExteriorLocation: return "E";
            default: return null;
        }
    }
    static string CorpseCellKey(int x, int z) { return "E:" + x + ":" + z; }
    static string CorpseCellKey(double x, double z)
    { return CorpseCellKey((int)Math.Floor(x / CorpseCellDF), (int)Math.Floor(z / CorpseCellDF)); }

    // Unity 2019 FindObjectsOfType omits inactive hierarchies. The host retains
    // remote layouts beneath disabled area parents, so corpse recording must include
    // them. Filter out prefab/assets: only components in loaded scenes are eligible.
    // Called on corpse capture/failure only, never from the replay polling loop.
    static IEnumerable<T> FindLoadedCorpseLayouts<T>() where T : Component
    {
        foreach (T candidate in Resources.FindObjectsOfTypeAll<T>())
            if (candidate != null && candidate.gameObject.scene.IsValid() && candidate.gameObject.scene.isLoaded)
                yield return candidate;
    }

    static string DescribeLoadedCorpseLayouts(string area)
    {
        var entries = new List<string>();
        if (area.StartsWith("D:", StringComparison.Ordinal))
        {
            foreach (var layout in FindLoadedCorpseLayouts<DaggerfallDungeon>())
                entries.Add("D:" + layout.DungeonInstanceId + " active=" + layout.gameObject.activeInHierarchy);
        }
        else
        {
            foreach (var layout in FindLoadedCorpseLayouts<DaggerfallInteriorNetwork>())
                entries.Add(CorpseBuildingArea(layout.regionName, layout.locationName, layout.buildingKey) +
                    " active=" + layout.gameObject.activeInHierarchy +
                    " hasLayout=" + (layout.GetComponentInChildren<DaggerfallInterior>(true) != null));
        }
        return entries.Count == 0 ? "<none>" : string.Join("; ", entries.ToArray());
    }

    static void CaptureCorpse(GameObject enemy, uint id, DaggerfallLoot loot)
    {
        if (!NetworkServer.active || enemy == null || loot == null || capturedCorpseIds.Contains(id) || retiredCorpseIds.Contains(id)) return;
        var world = enemy.GetComponent<EnemyWorldPosition>();
        if (world == null) return;
        string area;
        Transform root = null;
        DaggerfallDungeon dungeon = null;
        if (!string.IsNullOrEmpty(world.PresentationDungeonInstanceId))
        {
            area = "D:" + world.PresentationDungeonInstanceId;
            CorpseLedger known;
            if (corpseLedgers.TryGetValue(area, out known)) dungeon = known.dungeon;
            if (dungeon == null)
                foreach (var candidate in FindLoadedCorpseLayouts<DaggerfallDungeon>())
                    if (candidate.DungeonInstanceId == world.PresentationDungeonInstanceId) { dungeon = candidate; break; }
            if (dungeon != null) root = dungeon.transform;
        }
        else if (world.isDungeonSpawn) return; // never misclassify an unstamped dungeon as exterior
        else if (world.isInteriorSpawn)
        {
            int key = world.PresentationBuildingKey;
            string region = world.PresentationRegionName, location = world.PresentationLocationName;
            // Existing older enemy stamps can be empty when party location sharing was off.
            // Recover only from an owner/requester which is still inside a building.
            if (key == 0)
            {
                var identity = enemy.GetComponent<NetworkIdentity>();
                NetworkIdentity player = identity != null && identity.connectionToClient != null
                    ? identity.connectionToClient.identity : null;
                if (player == null && world.requesterNetId != 0)
                    NetworkServer.spawned.TryGetValue(world.requesterNetId, out player);
                var position = player != null ? player.GetComponent<PositionMultiplayer>() : null;
                if (position != null && position.EnemyInterestState == PositionMultiplayer.PartyLocationState.BuildingInterior)
                { key = position.EnemyInterestBuildingKey; region = position.EnemyInterestRegion; location = position.EnemyInterestLocation; }
            }
            area = CorpseBuildingArea(region, location, key);
            if (area == null) return;
        }
        else area = "E";
        if (area.StartsWith("D:", StringComparison.Ordinal) && root == null)
        {
            Debug.LogWarning("[CorpseReplay] No matching loaded layout for " + area + "; corpse=" + id +
                "; loaded scenes (including inactive): " + DescribeLoadedCorpseLayouts(area));
            return;
        }
        if (!area.StartsWith("D:", StringComparison.Ordinal) && !world.initialized) return;
        var data = new CorpseAppearance {
            id = id, area = area, sequence = ++corpseSequence,
            localPosition = root != null ? root.InverseTransformPoint(loot.transform.position) : Vector3.zero,
            archive = loot.TextureArchive, record = loot.TextureRecord, loadId = loot.LoadID,
            entityName = loot.entityName, isEnemyClass = loot.isEnemyClass,
            mirroredX = loot.transform.localScale.x < 0f
        };
        bool dungeonArea = area.StartsWith("D:", StringComparison.Ordinal);
        double finalEnemyX = world.worldX, finalEnemyZ = world.worldZ;
        bool finalMovementSample = false;
        if (!dungeonArea)
        {
            // The corpse is created at the final Unity pose. The last periodic DF
            // coordinate sample may still be from before the killing blow/knockback.
            // Correct only the server-simulated actor's unsampled movement. Remote
            // owner publications remain authoritative across terrain frame seams.
            finalMovementSample = world.TryGetFinalCorpseWorldPosition(out finalEnemyX, out finalEnemyZ);
            data.worldX = finalEnemyX + (double)(loot.transform.position.x - enemy.transform.position.x) * 40.0;
            data.worldZ = finalEnemyZ + (double)(loot.transform.position.z - enemy.transform.position.z) * 40.0;
            float compensationY = GameManager.Instance.StreamingWorld.WorldCompensation.y;
            data.exteriorY = loot.transform.position.y - compensationY;
            data.groundProbeY = enemy.transform.position.y - compensationY;
        }
        Vector3 createdPosition = loot.transform.position;
        // Exterior cleanup should use the same final position as the corpse ledger.
        // Building cleanup uses the city's exterior entrance, never a moving indoor point.
        int pixelWorldX = area == "E" ? Mathf.RoundToInt((float)data.worldX) : world.worldX;
        int pixelWorldZ = area == "E" ? Mathf.RoundToInt((float)data.worldZ) : world.worldZ;
        if (world.isInteriorSpawn && !world.isDungeonSpawn)
        {
            foreach (var identity in NetworkServer.spawned.Values)
            {
                if (identity == null) continue;
                var playerPosition = identity.GetComponent<PositionMultiplayer>();
                if (ServerCorpseArea(playerPosition) != area || !playerPosition.EnemyInterestBuildingAnchorValid) continue;
                pixelWorldX = playerPosition.EnemyInterestBuildingAnchorX;
                pixelWorldZ = playerPosition.EnemyInterestBuildingAnchorZ;
                break;
            }
        }
        var pixel = MapsFile.WorldCoordToMapPixel(pixelWorldX, pixelWorldZ);
        data.mapPixelX = pixel.X; data.mapPixelY = pixel.Y;
        corpseUnloadedSince.Remove(id);
        string bucket = area == "E" ? CorpseCellKey(data.worldX, data.worldZ) : area;
        CorpseLedger ledger;
        if (!corpseLedgers.TryGetValue(bucket, out ledger) || (area.StartsWith("D:", StringComparison.Ordinal) && ledger.dungeon == null))
        { ledger = new CorpseLedger { dungeon = dungeon }; corpseLedgers[bucket] = ledger; }
        capturedCorpseIds.Add(id);
        ledger.corpses.Add(data);
        // DFU's normal death handler parents corpses using the LOCAL player's area.
        // On a listen host this can be an unrelated (soon inactive) interior/exterior,
        // even though the server enemy died in a remote building or dungeon.
        // Keep the authoritative marker with its own layout, preserving its world pose.
        if (root != null && loot.transform.parent != root)
            loot.transform.SetParent(root, true);
        var culler = loot.GetComponent<MPCorpseLocalCuller>();
        if (culler == null) culler = loot.gameObject.AddComponent<MPCorpseLocalCuller>();
        bool worldPlacement = !area.StartsWith("D:", StringComparison.Ordinal);
        culler.InitializeForReplay(data.area, data.worldX, data.worldZ, data.exteriorY, worldPlacement);
        Transform localRoot;
        bool witnessedHere = NetworkClient.active && CurrentCorpseArea(out localRoot) == area &&
            Vector3.Distance(GameManager.Instance.PlayerObject.transform.position, enemy.transform.position) <= 200f;
        if (worldPlacement && !witnessedHere) culler.RequestReplayGrounding(data.groundProbeY);
        Debug.Log($"[CorpsePosition] id={id} enemy='{enemy.name}' area={area} " +
            $"enemyUnity={enemy.transform.position.ToString("F3")} createdUnity={createdPosition.ToString("F3")} " +
            $"afterCapture={loot.transform.position.ToString("F3")} " +
            $"lastEnemyDF={world.worldX}/{world.worldZ} finalEnemyDF={finalEnemyX:F2}/{finalEnemyZ:F2} " +
            $"corpseDF={data.worldX:F2}/{data.worldZ:F2} dungeonLocal={data.localPosition.ToString("F3")} " +
            $"finalMovementSample={finalMovementSample} witnessedHere={witnessedHere}");
        // Send the new record now, before the caller destroys the enemy. Late
        // arrivals still use the unchanged paged area ledger.
        PublishLiveCorpse(data);
    }

    static void PublishLiveCorpse(CorpseAppearance appearance)
    {
        int version; string items;
        if (!serverLootVersionById.TryGetValue(appearance.id, out version) ||
            !serverLootItemsById.TryGetValue(appearance.id, out items)) return;
        foreach (var peer in NetworkServer.connections.Values)
        {
            if (peer == null || peer == NetworkServer.localConnection || !peer.isAuthenticated ||
                !peer.isReady || peer.identity == null) continue;
            var player = peer.identity.GetComponent<PositionMultiplayer>();
            if (ServerCorpseArea(player) != appearance.area) continue;
            if (appearance.area == "E")
            {
                double dx = appearance.worldX - player.x, dz = appearance.worldZ - player.z;
                if (dx * dx + dz * dz > CorpseReplayRadiusDF * CorpseReplayRadiusDF) continue;
            }
            var catcher = peer.identity.GetComponent<LootCatcher>();
            if (catcher == null) continue;
            try
            {
                // Same party filtering and reliable fragmented inventory transport
                // as replay. Do not send a new global appearance broadcast.
                PartyQuestLootOverlay.ServerReplayCorpse(peer, appearance.id & ~CorpseLootIdFlag);
                catcher.TargetLiveCorpse(peer, appearance, version, catcher.SendTargetLootText(peer, items));
            }
            catch (Exception ex)
            {
                // A failed fast-path must not interrupt native enemy cleanup.
                Debug.LogWarning("[CorpseReplay] Live publication failed for " + appearance.id + ": " + ex.Message);
            }
        }
    }

    [TargetRpc]
    void TargetLiveCorpse(NetworkConnection target, CorpseAppearance appearance, int version, uint payload)
    {
        string items;
        if (!TakeDownstreamText(payload, out items)) return;
        if (!isLocalPlayer || NetworkServer.active || retiredCorpseIds.Contains(appearance.id)) return;
        Transform root;
        if (CurrentCorpseArea(out root) != appearance.area || root == null) return;
        var pending = new PendingCorpse { appearance = appearance, version = version, items = items ?? string.Empty };
        DaggerfallLoot existing;
        if (localLootById.TryGetValue(appearance.id, out existing) && existing != null)
        {
            // Correct a witnessed corpse before the ordered despawn, including a
            // locally hidden corpse. This does not activate or duplicate the marker.
            RestoreLiveCorpse(appearance.area, root, pending);
            return;
        }
        // No local corpse yet: wait for the original enemy to disappear, but not
        // for the next half-second area request or a historical replay backlog.
        liveCorpses.Enqueue(new LiveCorpse { pending = pending, root = root,
            expires = Time.realtimeSinceStartup + 5f });
    }

    void RestoreLiveCorpse(string area, Transform root, PendingCorpse pending)
    {
        try
        {
            RestoreCorpse(area, root, pending);
            DaggerfallLoot marker;
            if (localLootById.TryGetValue(pending.appearance.id, out marker) && marker != null &&
                (marker.transform.parent == root || marker.transform.IsChildOf(root)))
                liveCorpseMarkers[pending.appearance.id] = marker;
        }
        catch (Exception ex) { Debug.LogWarning("[CorpseReplay] Live restore failed: " + ex); }
    }

    int ProcessLiveCorpses(string area, Transform root)
    {
        int restored = 0;
        // Rotate waiting entries so one enemy awaiting despawn cannot block others.
        int examined = Math.Min(liveCorpses.Count, 16);
        while (examined-- > 0 && restored < 2)
        {
            var live = liveCorpses.Dequeue();
            var pending = live.pending;
            if (retiredCorpseIds.Contains(pending.appearance.id) || area != pending.appearance.area ||
                root == null || root != live.root || Time.realtimeSinceStartup >= live.expires) continue;
            DaggerfallLoot existing;
            if (NetworkClient.spawned.ContainsKey(pending.appearance.id & ~CorpseLootIdFlag) &&
                (!localLootById.TryGetValue(pending.appearance.id, out existing) || existing == null))
            {
                liveCorpses.Enqueue(live);
                continue;
            }
            RestoreLiveCorpse(area, root, pending);
            restored++;
        }
        return restored;
    }

    IEnumerator ReplayCorpses()
    {
        while (isLocalPlayer && NetworkClient.active)
        {
            Transform currentRoot;
            string current = CurrentCorpseArea(out currentRoot);
            var game = GameManager.Instance;
            int wx = current == "E" ? game.PlayerGPS.WorldX : 0;
            int wz = current == "E" ? game.PlayerGPS.WorldZ : 0;
            double dx = (double)wx - replayWorldX, dz = (double)wz - replayWorldZ;
            if (current != replayArea || currentRoot != replayRoot || (current == "E" && dx * dx + dz * dz >= 800.0 * 800.0))
            {
                replayArea = current; replayRoot = currentRoot; replayWorldX = wx; replayWorldZ = wz;
                ++replayRequest; replayCursor = 0; replayWaiting = false;
                pendingCorpses.Clear(); liveCorpseMarkers.Clear(); replayNextRequest = 0f;
            }
            if (current != null && NetworkClient.ready)
            {
                // Actual client creation queue: packet bunching cannot instantiate a
                // whole area's corpse history in one client frame.
                int liveRestored = ProcessLiveCorpses(current, currentRoot);
                for (int n = liveRestored; n < 2 && pendingCorpses.Count > 0; n++)
                {
                    var pending = pendingCorpses.Peek();
                    if (retiredCorpseIds.Contains(pending.appearance.id)) { pendingCorpses.Dequeue(); continue; }
                    DaggerfallLoot witnessed;
                    if (NetworkClient.spawned.ContainsKey(pending.appearance.id & ~CorpseLootIdFlag) &&
                        (!localLootById.TryGetValue(pending.appearance.id, out witnessed) || witnessed == null)) break;
                    pendingCorpses.Dequeue();
                    // The regular ledger cursor still advances normally. Avoid
                    // applying an identical live snapshot a second time; if the
                    // marker was removed/rebuilt or a newer revision arrived, replay it.
                    DaggerfallLoot liveMarker, localMarker;
                    int appliedVersion;
                    if (liveCorpseMarkers.TryGetValue(pending.appearance.id, out liveMarker))
                    {
                        liveCorpseMarkers.Remove(pending.appearance.id);
                        if (liveMarker != null && localLootById.TryGetValue(pending.appearance.id, out localMarker) &&
                            localMarker == liveMarker && localLootVersionById.TryGetValue(pending.appearance.id, out appliedVersion) &&
                            appliedVersion >= pending.version) continue;
                    }
                    try { RestoreCorpse(current, currentRoot, pending); }
                    catch (Exception ex) { Debug.LogError("[CorpseReplay] Could not restore corpse: " + ex); }
                }
                float now = Time.realtimeSinceStartup;
                if (replayWaiting && now >= replayDeadline) replayWaiting = false;
                if (!replayWaiting && pendingCorpses.Count == 0 && now >= replayNextRequest)
                {
                    replayWaiting = true; replayDeadline = now + 5f; replayNextRequest = now + 0.5f;
                    CmdRequestCorpses(current, replayWorldX, replayWorldZ, replayCursor, ++replayRequest);
                }
            }
            yield return null;
        }
    }
    static int FirstCorpseAfter(List<CorpseAppearance> list, ulong sequence)
    {
        int lo = 0, hi = list.Count;
        while (lo < hi) { int mid = lo + (hi - lo) / 2; if (list[mid].sequence <= sequence) lo = mid + 1; else hi = mid; }
        return lo;
    }
    [Command]
    void CmdRequestCorpses(string area, int worldX, int worldZ, ulong cursor, uint request)
    {
        var position = GetComponent<PositionMultiplayer>();
        double dx = position != null ? (double)position.x - worldX : 0;
        double dz = position != null ? (double)position.z - worldZ : 0;
        if (Time.realtimeSinceStartup < serverNextCorpseRequest || area == null || ServerCorpseArea(position) != area ||
            (area == "E" && dx * dx + dz * dz > 2000.0 * 2000.0))
        {
            // A teleport may arrive before its player-location update. Retry without
            // advancing the cursor, rather than treating the old location as complete.
            TargetCorpsePage(connectionToClient, request, cursor);
            return;
        }
        serverNextCorpseRequest = Time.realtimeSinceStartup + 0.25f;
        var lists = new List<List<CorpseAppearance>>(9);
        CorpseLedger ledger;
        if (area == "E")
        {
            int minX = (int)Math.Floor((worldX - CorpseReplayRadiusDF) / CorpseCellDF);
            int maxX = (int)Math.Floor((worldX + CorpseReplayRadiusDF) / CorpseCellDF);
            int minZ = (int)Math.Floor((worldZ - CorpseReplayRadiusDF) / CorpseCellDF);
            int maxZ = (int)Math.Floor((worldZ + CorpseReplayRadiusDF) / CorpseCellDF);
            for (int x = minX; x <= maxX; x++) for (int z = minZ; z <= maxZ; z++)
                if (corpseLedgers.TryGetValue(CorpseCellKey(x, z), out ledger)) lists.Add(ledger.corpses);
        }
        else if (corpseLedgers.TryGetValue(area, out ledger))
        {
            if (!area.StartsWith("D:", StringComparison.Ordinal) || ledger.dungeon != null) lists.Add(ledger.corpses);
            // Retain the ledger for occupancy cleanup even if its dungeon was unloaded.
        }
        if (cursor > corpseSequence) cursor = 0;
        int[] offsets = new int[lists.Count];
        for (int i = 0; i < offsets.Length; i++) offsets[i] = FirstCorpseAfter(lists[i], cursor);
        int sent = 0;
        for (int examined = 0; examined < 64 && sent < 8; examined++)
        {
            int selected = -1;
            for (int i = 0; i < lists.Count; i++)
                if (offsets[i] < lists[i].Count && (selected < 0 || lists[i][offsets[i]].sequence < lists[selected][offsets[selected]].sequence)) selected = i;
            if (selected < 0) { cursor = corpseSequence; break; }
            var appearance = lists[selected][offsets[selected]++];
            cursor = appearance.sequence;
            dx = appearance.worldX - worldX; dz = appearance.worldZ - worldZ;
            if (area == "E" && dx * dx + dz * dz > CorpseReplayRadiusDF * CorpseReplayRadiusDF) continue;
            int version; string items;
            if (serverLootVersionById.TryGetValue(appearance.id, out version) && serverLootItemsById.TryGetValue(appearance.id, out items))
            {
                PartyQuestLootOverlay.ServerReplayCorpse(connectionToClient, appearance.id & ~CorpseLootIdFlag);
                TargetCorpse(connectionToClient, request, appearance, version,
                    SendTargetLootText(connectionToClient, items));
                sent++;
            }
        }
        TargetCorpsePage(connectionToClient, request, cursor);
    }
    [TargetRpc]
    void TargetCorpse(NetworkConnection target, uint request, CorpseAppearance appearance, int version, uint payload)
    {
        string items;
        if (!TakeDownstreamText(payload, out items)) return;
        Transform root;
        if (request != replayRequest || replayArea == null || CurrentCorpseArea(out root) != replayArea || root != replayRoot) return;
        if (retiredCorpseIds.Contains(appearance.id)) return;
        pendingCorpses.Enqueue(new PendingCorpse { appearance = appearance, version = version, items = items ?? string.Empty });
    }
    [TargetRpc]
    void TargetCorpsePage(NetworkConnection target, uint request, ulong nextCursor)
    {
        if (request != replayRequest) return;
        replayCursor = nextCursor; replayWaiting = false;
    }
    // Synchronize horizontal orientation without replacing the local model/sprite size.
    public static void SetCorpseHorizontalMirror(DaggerfallLoot loot, bool mirrored)
    {
        if (loot == null) return;
        Vector3 scale = loot.transform.localScale;
        scale.x = Mathf.Abs(scale.x) * (mirrored ? -1f : 1f);
        loot.transform.localScale = scale;
    }

    void RestoreCorpse(string area, Transform root, PendingCorpse pending)
    {
        var data = pending.appearance;
        if (retiredCorpseIds.Contains(data.id) || area != data.area || root == null) return;
        var game = GameManager.Instance;
        Vector3 position;
        if (!area.StartsWith("D:", StringComparison.Ordinal))
        {
            double dx = (data.worldX - game.PlayerGPS.WorldX) / 40.0, dz = (data.worldZ - game.PlayerGPS.WorldZ) / 40.0;
            if (area == "E" && dx * dx + dz * dz > 250.0 * 250.0) return;
            Vector3 player = game.PlayerObject.transform.position;
            position = new Vector3(player.x + (float)dx,
                game.StreamingWorld.WorldCompensation.y + data.exteriorY, player.z + (float)dz);
        }
        else position = root.TransformPoint(data.localPosition);
        DaggerfallLoot existing;
        if (localLootById.TryGetValue(data.id, out existing) && existing != null)
        {
            // Reuse witnessed/modded corpses, but do not assume an existing server
            // marker is already in the local player's active layout. Host death handling
            // can have created it under a different area, or the layout was rebuilt.
            // The server record is the final shared corpse position, including ordinary knockback.
            // Exterior replay owns world placement and preserves its locally grounded height.
            bool misplaced = existing.transform.parent != root && !existing.transform.IsChildOf(root);
            if (misplaced)
            {
                existing.transform.SetParent(root, true);
                existing.transform.position = position;
                existing.WorldContext = game.PlayerEnterExit.WorldContext;
            }
            var oldCuller = existing.GetComponent<MPCorpseLocalCuller>();
            if (oldCuller == null) oldCuller = existing.gameObject.AddComponent<MPCorpseLocalCuller>();
            bool repairWorld = !area.StartsWith("D:", StringComparison.Ordinal);
            if (!repairWorld) existing.transform.position = position;
            oldCuller.InitializeForReplay(data.area, data.worldX, data.worldZ, data.exteriorY, repairWorld);
            if (repairWorld) oldCuller.RequestReplayGrounding(data.groundProbeY);
            SetCorpseHorizontalMirror(existing, data.mirroredX);
            ApplyReplaceLootContents(data.id, pending.version, pending.items);
            PartyQuestLootOverlay.ReconcileCorpse(existing);
            return;
        }
        var loot = GameObjectHelper.CreateLootContainer(LootContainerTypes.CorpseMarker,
            InventoryContainerImages.Corpse2, position, root, data.archive, data.record, data.loadId, null, false);
        if (loot == null) return;
        loot.customDrop = true; loot.playerOwned = false;
        SetCorpseHorizontalMirror(loot, data.mirroredX);
        loot.entityName = data.entityName; loot.isEnemyClass = data.isEnemyClass;
        loot.WorldContext = game.PlayerEnterExit.WorldContext;
        var culler = loot.GetComponent<MPCorpseLocalCuller>();
        if (culler == null) culler = loot.gameObject.AddComponent<MPCorpseLocalCuller>();
        culler.InitializeForReplay(data.area, data.worldX, data.worldZ, data.exteriorY, true);
        if (!area.StartsWith("D:", StringComparison.Ordinal)) culler.RequestReplayGrounding(data.groundProbeY);
        RegisterLocalCorpseLoot(data.id, pending.version, loot, pending.items, "area-replay");
        ApplyReplaceLootContents(data.id, pending.version, pending.items);
        PartyQuestLootOverlay.ReconcileCorpse(loot);
        if (area == "E" && game.StreamingWorld != null) game.StreamingWorld.TrackLooseObject(loot.gameObject, true);
    }

    public override void OnStartServer()
    {
        base.OnStartServer();
        StartCoroutine(CleanupUnoccupiedCorpsePixels());
    }

    // Daggerfall's StreamingWorld keeps loose exterior objects until their map pixel
    // leaves the loaded terrain square, not merely until the player steps into the
    // neighboring pixel. The server cannot read each remote client's TerrainDistance;
    // use the maximum supported setting (4) to avoid premature loot loss.
    static bool IsWithinAnyLoadedExteriorTerrain(int corpsePixelX, int corpsePixelY, List<Vector2Int> playerPixels)
    {
        for (int i = 0; i < playerPixels.Count; i++)
        {
            Vector2Int pixel = playerPixels[i];
            if (Math.Abs(corpsePixelX - pixel.x) <= CorpseExteriorMaxTerrainDistance &&
                Math.Abs(corpsePixelY - pixel.y) <= CorpseExteriorMaxTerrainDistance)
                return true;
        }
        return false;
    }

    IEnumerator CleanupUnoccupiedCorpsePixels()
    {
        while (NetworkServer.active)
        {
            // All player catchers share one schedule. Survives the initiating player leaving.
            if (Time.realtimeSinceStartup >= nextCorpseCleanup)
            {
                nextCorpseCleanup = Time.realtimeSinceStartup + 1f;
                CleanupCorpsePixels();
            }
            yield return new WaitForSecondsRealtime(1f);
        }
    }

    [Server]
    void CleanupCorpsePixels()
    {
        var playerPixels = new List<Vector2Int>();
        var occupiedBuildingAreas = new HashSet<string>();
        foreach (var connection in NetworkServer.connections.Values)
        {
            if (connection == null || connection.identity == null) continue;
            var position = connection.identity.GetComponent<PositionMultiplayer>();
            // Never mistake an incomplete location update/transition for an empty area.
            if (position == null || !position.EnemyInterestLocationKnown || position.x <= 0 || position.z <= 0)
            {
                corpseUnloadedSince.Clear();
                return;
            }

            string playerArea = ServerCorpseArea(position);
            if (playerArea == null)
            {
                corpseUnloadedSince.Clear();
                return;
            }
            int x = position.x, z = position.z;
            if (position.EnemyInterestState == PositionMultiplayer.PartyLocationState.BuildingInterior)
            {
                if (!position.EnemyInterestBuildingAnchorValid)
                {
                    corpseUnloadedSince.Clear();
                    return;
                }
                x = position.EnemyInterestBuildingAnchorX;
                z = position.EnemyInterestBuildingAnchorZ;
                occupiedBuildingAreas.Add(playerArea);
            }
            // Other states (including dungeons) retain their known exterior world pixel.
            var pixel = MapsFile.WorldCoordToMapPixel(x, z);
            playerPixels.Add(new Vector2Int(pixel.X, pixel.Y));
        }

        var retired = new List<uint>();
        var emptyBuckets = new List<string>();
        float now = Time.realtimeSinceStartup;
        foreach (var entry in corpseLedgers)
        {
            var list = entry.Value.corpses;
            bool isDungeon = entry.Key.StartsWith("D:", StringComparison.Ordinal);
            // A network dungeon's actual Unity lifetime owns its corpses. They must
            // never be retired because an enemy or player crossed a map-pixel edge.
            if (isDungeon && entry.Value.dungeon != null)
                continue;

            for (int i = list.Count - 1; i >= 0; i--)
            {
                var corpse = list[i];
                if (!isDungeon)
                {
                    bool isBuilding = corpse.area != null && corpse.area.StartsWith("B:", StringComparison.Ordinal);
                    bool stillLoaded = isBuilding
                        ? occupiedBuildingAreas.Contains(corpse.area) ||
                          IsWithinAnyPlayerPixel(corpse.mapPixelX, corpse.mapPixelY, playerPixels)
                        : IsWithinAnyLoadedExteriorTerrain(corpse.mapPixelX, corpse.mapPixelY, playerPixels);

                    // An edit transaction must never lose its server record mid-commit.
                    if (stillLoaded || lootEdits.ContainsKey(corpse.id))
                    {
                        corpseUnloadedSince.Remove(corpse.id);
                        continue;
                    }
                    float since;
                    if (!corpseUnloadedSince.TryGetValue(corpse.id, out since))
                    {
                        corpseUnloadedSince[corpse.id] = now;
                        continue;
                    }
                    // Grace for loading/teleporting across area boundaries (real time).
                    if (now - since < 2f)
                        continue;
                }

                // For a dungeon: the dungeon object is gone. For other corpses:
                // their corresponding loaded area has genuinely been abandoned.
                corpseUnloadedSince.Remove(corpse.id);
                retired.Add(corpse.id);
                list.RemoveAt(i);
            }
            if (list.Count == 0) emptyBuckets.Add(entry.Key);
        }
        foreach (string bucket in emptyBuckets) corpseLedgers.Remove(bucket);
        for (int i = 0; i < retired.Count; i++)
        {
            uint id = retired[i];
            retiredCorpseIds.Add(id); capturedCorpseIds.Remove(id);
            serverLootItemsById.Remove(id); serverLootVersionById.Remove(id);
            serverPendingUnknownCorpseItemsById.Remove(id); lootEdits.Remove(id);
            clientInitializedCorpses.Remove(id);
            ApplyRetireCorpse(id);
        }
        for (int i = 0; i < retired.Count; i += 64)
            RpcRetireCorpses(retired.GetRange(i, Math.Min(64, retired.Count - i)).ToArray());
    }

    // Interiors use SP's scene-cache lifetime: leaving the building is fine as
    // long as at least one player remains in its *map pixel* (not the building).
    static bool IsWithinAnyPlayerPixel(int corpsePixelX, int corpsePixelY, List<Vector2Int> playerPixels)
    {
        for (int i = 0; i < playerPixels.Count; i++)
            if (playerPixels[i].x == corpsePixelX && playerPixels[i].y == corpsePixelY)
                return true;
        return false;
    }

    [ClientRpc]
    void RpcRetireCorpses(uint[] ids)
    {
        foreach (uint id in ids) ApplyRetireCorpse(id);
    }

    static void ApplyRetireCorpse(uint id)
    {
        retiredCorpseIds.Add(id);
        DaggerfallLoot loot;
        localLootById.TryGetValue(id, out loot);
        localLootById.Remove(id); localLootItemsById.Remove(id); localLootVersionById.Remove(id);
        pendingCorpseItemsById.Remove(id); pendingCorpseVersionById.Remove(id);
        if (loot != null)
        {
            var networkLoot = loot.GetComponent<LootMultiplayer>();
            if (networkLoot != null) networkLoot.SuppressRemovalNotification();
            GameObjectHelper.RemoveLootContainer(loot);
        }
    }

    void Start()
    {
        if (isLocalPlayer)
            init();
    }

    void init()
    {
        PlayerEnterExit pEnterExit = GameManager.Instance.PlayerEnterExit;
        locations = new Transform[3];
        locations[0] = pEnterExit.ExteriorParent.transform;
        locations[1] = pEnterExit.InteriorParent.transform;
        locations[2] = pEnterExit.DungeonParent.transform;

        StartCoroutine(Check());
        StartCoroutine(ReplayCorpses());
    }

    int getLocationEnabled()
    {
        if (locations == null)
            return 0;

        PlayerEnterExit pEnterExit = GameManager.Instance.PlayerEnterExit;
        if (pEnterExit == null)
            return 0;

        // Do not infer the current world context from which root object happens to be active.
        // Multiplayer dungeon conversion can temporarily leave more than one root/dungeon alive.
        if (pEnterExit.IsPlayerInsideDungeon && pEnterExit.Dungeon != null)
            return 2;

        if (pEnterExit.IsPlayerInsideBuilding && pEnterExit.Interior != null)
            return 1;

        return 0;
    }

    IEnumerator Check()
    {
        while (true)
        {
            DaggerfallLoot loot = getPlayerLoot(getLocationEnabled());
            if (loot != null)
                prepareLootSending(loot);

            yield return new WaitForSeconds(3.6f);
        }
    }

    Transform getLocationLoot(int loc)
    {
        if (locations == null || loc < 0 || loc >= locations.Length || locations[loc] == null)
            return null;

        PlayerEnterExit pEnterExit = GameManager.Instance.PlayerEnterExit;

        // Use the actual live DFU interior/dungeon object. Fixed child indices are not safe
        // after multiplayer dungeon conversion because old/local and network copies can coexist.
        if (loc == 2)
            return pEnterExit != null && pEnterExit.Dungeon != null
                ? pEnterExit.Dungeon.transform
                : null;

        if (loc == 1)
            return pEnterExit != null && pEnterExit.Interior != null
                ? pEnterExit.Interior.transform
                : null;

        // Exterior keeps DFU's normal loose-object parent used by the existing seam logic.
        const int exteriorChildIndex = 2;
        if (locations[0].childCount <= exteriorChildIndex)
            return null;

        return locations[0].GetChild(exteriorChildIndex);
    }

    DaggerfallLoot getPlayerLoot(int loc)
    {
        if (global::MultiplayerPropertyManager.IsScoped) return null;
        Transform lootParent = getLocationLoot(loc);
        if (lootParent == null)
            return null;

        foreach (Transform t in lootParent)
        {
            if (t == null)
                continue;

            if (t.name == "DroppedLoot")
            {
                DaggerfallLoot loot = t.gameObject.GetComponent<DaggerfallLoot>();
                if (loot != null && loot.playerOwned)
                {
                    // Mark this local dropped loot as already processed.
                    t.name += "#";
                    t.gameObject.layer = 0;

                    LootMultiplayer lootMultiplayer = t.gameObject.GetComponent<LootMultiplayer>();
                    if (lootMultiplayer == null)
                        lootMultiplayer = t.gameObject.AddComponent<LootMultiplayer>();

                    lootMultiplayer.lootCatcher = this;
                    // The player may have reopened it during the discovery interval.
                    if (DaggerfallUI.Instance != null &&
                        DaggerfallUI.Instance.InventoryWindow.LootTarget == loot)
                        LootMultiplayer.InventoryOpened(loot);
                    return loot;
                }
            }
        }

        return null;
    }

    void prepareLootSending(DaggerfallLoot loot)
    {
        if (loot == null || loot.Items == null)
            return;

        string items = SerializeLootItems(loot);
        Debug.Log("[LootCatcher] Sending dropped loot items: " + items);

        Vector3 pos = loot.transform.position;
        string parentName = loot.transform.parent != null ? loot.transform.parent.name : string.Empty;

        var game = GameManager.Instance;
        bool exterior = !game.PlayerEnterExit.IsPlayerInside;
        double worldX = 0, worldZ = 0;
        float exteriorY = pos.y;
        if (exterior)
        {
            // Keep fractional DF units. Unity origins differ between peers at seams.
            Vector3 player = game.PlayerObject.transform.position;
            worldX = (double)game.PlayerGPS.WorldX + (double)(pos.x - player.x) * 40.0;
            worldZ = (double)game.PlayerGPS.WorldZ + (double)(pos.z - player.z) * 40.0;
            exteriorY -= game.PlayerEnterExit.ExteriorParent.transform.position.y;
        }
        uint upload = ++nextNonEditUpload;
        UploadLootText(0, upload, UploadDrop, items);
        cmdSpawnLoot(upload, pos.x, pos.y, pos.z, parentName, exterior, worldX, worldZ, exteriorY);
    }

    static bool IsLocalOnlyPrivateQuestLootItem(DaggerfallUnityItem item)
    {
        if (item == null || !item.IsQuestItem || item.QuestUID == 0)
            return false;

        // In party virtual-server mode quest-linked corpse items are a party-local
        // overlay. Never put them into LootCatcher's global authoritative snapshot,
        // otherwise every party would see the same green quest item.
        if (PartyQuestVirtualAuthority.QuestVirtualizationActive)
            return true;

        try
        {
            return QuestNetSync.ShouldKeepQuestLootLocalOnly(item.QuestUID);
        }
        catch
        {
            // If quest-mode state is unavailable for any reason, fall back to the
            // established synchronized loot behavior rather than hiding an item.
            return false;
        }
    }

    static List<DaggerfallUnityItem> CaptureLocalOnlyPrivateQuestLoot(DaggerfallLoot loot)
    {
        List<DaggerfallUnityItem> privateItems = new List<DaggerfallUnityItem>();
        if (loot == null || loot.Items == null)
            return privateItems;

        for (int i = 0; i < loot.Items.Count; i++)
        {
            DaggerfallUnityItem item = loot.Items.GetItem(i);
            if (IsLocalOnlyPrivateQuestLootItem(item))
                privateItems.Add(item);
        }

        return privateItems;
    }

    static bool HasEquivalentQuestItem(DaggerfallLoot loot, DaggerfallUnityItem wanted)
    {
        if (loot == null || loot.Items == null || wanted == null)
            return false;

        string wantedSymbol = wanted.QuestItemSymbol != null ? wanted.QuestItemSymbol.Name : string.Empty;

        for (int i = 0; i < loot.Items.Count; i++)
        {
            DaggerfallUnityItem existing = loot.Items.GetItem(i);
            if (existing == null)
                continue;

            if (object.ReferenceEquals(existing, wanted))
                return true;

            if (!existing.IsQuestItem || existing.QuestUID != wanted.QuestUID)
                continue;

            string existingSymbol = existing.QuestItemSymbol != null ? existing.QuestItemSymbol.Name : string.Empty;
            if (!string.IsNullOrEmpty(wantedSymbol) &&
                string.Equals(existingSymbol, wantedSymbol, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    static int RestoreLocalOnlyPrivateQuestLoot(DaggerfallLoot loot, List<DaggerfallUnityItem> privateItems)
    {
        if (loot == null || loot.Items == null || privateItems == null || privateItems.Count == 0)
            return 0;

        int restored = 0;
        for (int i = 0; i < privateItems.Count; i++)
        {
            DaggerfallUnityItem item = privateItems[i];
            if (item == null || !IsLocalOnlyPrivateQuestLootItem(item))
                continue;

            if (!HasEquivalentQuestItem(loot, item))
            {
                loot.Items.AddItem(item);
                restored++;
            }
        }

        return restored;
    }

    public static string SerializeLootItems(DaggerfallLoot loot)
    {
        if (loot == null || loot.Items == null)
            return string.Empty;

        if (MultiplayerPropertyStorage.IsPropertyContainerObject(loot)) return MultiplayerPropertyStorage.Encode(loot.Items);
        string items = string.Empty;

        // Read live instances: CloneAll converts custom subclasses to base items,
        // losing their GetSaveData override before we can serialize it.
        for (int itemIndex = 0; itemIndex < loot.Items.Count; itemIndex++)
        {
            DaggerfallUnityItem item = loot.Items.GetItem(itemIndex);
            if (item == null)
                continue;

            // An unshared/off quest item attached to a requester-only quest foe is a
            // local overlay on an otherwise shared corpse. Never put that overlay into
            // the server's authoritative loot snapshot. Full mode and mapped/shared
            // quests always return false here and use the established serializer.
            if (IsLocalOnlyPrivateQuestLootItem(item))
                continue;

            // Keep the original stable serializer for all normal loot:
            // group @ template @ material @ stackCount
            // Only quest-linked loot receives extra metadata after those 4 fields.
            // This avoids touching the working normal loot/version behaviour while
            // preserving quest book identity for corpse loot (message + quest link).
            items += (int)item.ItemGroup + "@" +
                     item.TemplateIndex + "@" +
                     item.NativeMaterialValue + "@" +
                     item.stackCount;

            // Ordinary armor and weapons must survive a network round trip as the same item,
            // not a newly generated template. Keep quest linking on its existing path.
            if ((item.ItemGroup == ItemGroups.Armor || item.ItemGroup == ItemGroups.Weapons) && !item.IsQuestItem)
            {
                var saved = item.GetSaveData();
                // UIDs are local and must not make otherwise equal snapshots differ.
                saved.uid = 0;
                FullSerializer.fsData equipmentData;
                var equipmentResult = new FullSerializer.fsSerializer().TrySerialize(
                    typeof(DaggerfallWorkshop.Game.Serialization.ItemData_v1), saved, out equipmentData);
                if (equipmentResult.Failed)
                    throw new InvalidOperationException("Cannot serialize network equipment: " + equipmentResult);
                items += "@E1@" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
                    FullSerializer.fsJsonPrinter.CompressedJson(equipmentData))) + "#";
                continue;
            }

            if (item.IsQuestItem && item.QuestUID != 0 && item.QuestItemSymbol != null &&
                !string.IsNullOrEmpty(item.QuestItemSymbol.Name))
            {
                items += "@Q@" +
                         item.QuestUID + "@" +
                         EscapeLootField(item.QuestItemSymbol.Name) + "@" +
                         item.message + "@" +
                         item.value + "@" +
                         item.CurrentVariant;
            }

            // Preserve only the per-instance magic/artifact properties that the original
            // four-field loot format cannot represent. Do not serialize UID or other save
            // state, and do not change any loot/network/version behaviour.
            //
            // Active quest items deliberately stay on the existing Q path unchanged.
            if (!item.IsQuestItem && (item.IsEnchanted || item.IsArtifact))
                AppendMagicLootMetadata(ref items, item);

            items += "#";
        }

        return items;
    }

    static string EscapeLootField(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        return value.Replace("%", "%25").Replace("@", "%40").Replace("#", "%23");
    }

    static string UnescapeLootField(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        return value.Replace("%23", "#").Replace("%40", "@").Replace("%25", "%");
    }

    static bool TryReadQuestLootMetadata(string[] infos, out ulong questUid, out string questSymbol, out int message, out int value, out int variant)
    {
        questUid = 0;
        questSymbol = string.Empty;
        message = 0;
        value = 0;
        variant = 0;

        // Old entries only have 4 fields and still work exactly as before.
        if (infos == null || infos.Length < 10 || infos[4] != "Q")
            return false;

        if (!ulong.TryParse(infos[5], out questUid))
            questUid = 0;

        questSymbol = UnescapeLootField(infos[6]);

        int.TryParse(infos[7], out message);
        int.TryParse(infos[8], out value);
        int.TryParse(infos[9], out variant);

        return questUid != 0 && !string.IsNullOrEmpty(questSymbol);
    }

    // M2 format is intentionally compact and item-only:
    // artifactIndex, flags, shortName, current/max condition, value, enchantmentPoints,
    // dye, variant, last health-leech use, legacy enchantments, custom enchantments.
    // It contains no UID and no loot/network state.
    static void AppendMagicLootMetadata(ref string items, DaggerfallUnityItem item)
    {
        if (item == null)
            return;

        int artifactIndex = -1;
        if (item.IsArtifact && (item.ArtifactIndexBitfield & 1) != 0)
            artifactIndex = item.ArtifactIndexBitfield >> 1;

        DaggerfallEnchantment[] legacy = item.legacyMagic;
        CustomEnchantment[] custom = item.customMagic;
        int legacyCount = legacy != null ? legacy.Length : 0;
        int customCount = custom != null ? custom.Length : 0;

        items += "@M2@" +
                 artifactIndex + "@" +
                 item.flags + "@" +
                 EscapeLootField(item.shortName) + "@" +
                 item.currentCondition + "@" +
                 item.maxCondition + "@" +
                 item.value + "@" +
                 item.enchantmentPoints + "@" +
                 (int)item.dyeColor + "@" +
                 item.CurrentVariant + "@" +
                 item.timeHealthLeechLastUsed + "@" +
                 legacyCount;

        for (int i = 0; i < legacyCount; i++)
        {
            items += "@" +
                     (int)legacy[i].type + "@" +
                     legacy[i].param;
        }

        items += "@" + customCount;

        for (int i = 0; i < customCount; i++)
        {
            string effectKey = custom[i].EffectKey;
            string customParam = custom[i].CustomParam;

            items += "@" +
                     EscapeLootField(effectKey) + "@" +
                     EscapeLootField(customParam);
        }
    }

    static bool TryApplyMagicLootMetadata(string[] infos, DaggerfallUnityItem item)
    {
        if (infos == null || item == null)
            return false;

        int marker = -1;
        for (int i = 4; i < infos.Length; i++)
        {
            if (infos[i] == "M2")
            {
                marker = i;
                break;
            }
        }

        if (marker < 0)
            return false;

        try
        {
            int p = marker + 1;
            int artifactIndex;
            int flagsValue;
            int currentCondition;
            int maxCondition;
            int value;
            int enchantmentPoints;
            int dyeValue;
            int variant;
            uint timeHealthLeechLastUsed;
            int legacyCount;

            if (p >= infos.Length || !int.TryParse(infos[p++], out artifactIndex) ||
                p >= infos.Length || !int.TryParse(infos[p++], out flagsValue))
                return false;

            if (p >= infos.Length)
                return false;
            string shortName = UnescapeLootField(infos[p++]);

            if (p >= infos.Length || !int.TryParse(infos[p++], out currentCondition) ||
                p >= infos.Length || !int.TryParse(infos[p++], out maxCondition) ||
                p >= infos.Length || !int.TryParse(infos[p++], out value) ||
                p >= infos.Length || !int.TryParse(infos[p++], out enchantmentPoints) ||
                p >= infos.Length || !int.TryParse(infos[p++], out dyeValue) ||
                p >= infos.Length || !int.TryParse(infos[p++], out variant) ||
                p >= infos.Length || !uint.TryParse(infos[p++], out timeHealthLeechLastUsed) ||
                p >= infos.Length || !int.TryParse(infos[p++], out legacyCount))
                return false;

            if (legacyCount < 0 || legacyCount > 64)
                return false;

            DaggerfallEnchantment[] legacy = legacyCount > 0
                ? new DaggerfallEnchantment[legacyCount]
                : null;

            for (int i = 0; i < legacyCount; i++)
            {
                int typeValue;
                short paramValue;

                if (p >= infos.Length || !int.TryParse(infos[p++], out typeValue) ||
                    p >= infos.Length || !short.TryParse(infos[p++], out paramValue))
                    return false;

                legacy[i].type = (EnchantmentTypes)typeValue;
                legacy[i].param = paramValue;
            }

            int customCount;
            if (p >= infos.Length || !int.TryParse(infos[p++], out customCount))
                return false;

            if (customCount < 0 || customCount > 64)
                return false;

            CustomEnchantment[] custom = customCount > 0
                ? new CustomEnchantment[customCount]
                : null;

            for (int i = 0; i < customCount; i++)
            {
                if (p + 1 >= infos.Length)
                    return false;

                custom[i] = new CustomEnchantment()
                {
                    EffectKey = UnescapeLootField(infos[p++]),
                    CustomParam = UnescapeLootField(infos[p++]),
                };
            }

            // Artifacts are reconstructed by DFU's own artifact setup. This restores the
            // actual artifact identity, textures, material and built-in magical effects.
            if (artifactIndex >= 0)
                item.SetArtifact(ItemGroups.Artifacts, artifactIndex);

            // Restore the exact per-instance magic state from the dropped item.
            item.flags = (ushort)Mathf.Clamp(flagsValue, 0, ushort.MaxValue);
            item.shortName = shortName;
            item.currentCondition = currentCondition;
            item.maxCondition = maxCondition;
            item.value = value;
            item.enchantmentPoints = enchantmentPoints;
            item.dyeColor = (DyeColors)dyeValue;
            item.timeHealthLeechLastUsed = timeHealthLeechLastUsed;
            item.legacyMagic = legacy;
            item.customMagic = custom;

            if (variant >= 0 && variant < item.TotalVariants)
                item.CurrentVariant = variant;

            return true;
        }
        catch (Exception ex)
        {
            // If M2 metadata is malformed, leave the already-created normal base item alone.
            Debug.LogWarning("[LootCatcher] Failed to restore magic/artifact loot metadata. Using base item instead. " + ex.Message);
            return false;
        }
    }

    public static bool IsSerializedLootEmpty(string items)
    {
        return string.IsNullOrEmpty(items);
    }

    [Command]
    void cmdSpawnLoot(uint upload, float x, float y, float z, string parentName, bool exterior, double worldX, double worldZ, float exteriorY)
    {
        string items;
        if (!TakeUpload(0, upload, UploadDrop, out items)) return;
        uint lootId = nextServerLootId++;
        int version = 0;

        serverLootItemsById[lootId] = items;
        serverLootVersionById[lootId] = version;

        Debug.Log("[LootCatcher] Server registered lootId=" + lootId + " version=" + version + " items=" + items);

        rpcSpawnLoot(lootId, version, x, y, z, items, parentName, exterior, worldX, worldZ, exteriorY);
    }

    void rpcSpawnLoot(uint lootId, int version, float x, float y, float z, string items, string parentName, bool exterior, double worldX, double worldZ, float exteriorY)
    {
        uint payload = SendBroadcastLootText(items);
        RpcSpawnLootPayload(lootId, version, x, y, z, payload, parentName, exterior, worldX, worldZ, exteriorY);
    }
    [ClientRpc]
    void RpcSpawnLootPayload(uint lootId, int version, float x, float y, float z, uint payload, string parentName, bool exterior, double worldX, double worldZ, float exteriorY)
    {
        string items;
        if (!TakeDownstreamText(payload, out items)) return;
        if (global::MultiplayerPropertyManager.IsScoped) return;
        try
        {
            Vector3 pos = new Vector3(x, y, z);
            Transform exteriorLootParent = null;
            if (exterior)
            {
                var game = GameManager.Instance;
                if (game.PlayerEnterExit.IsPlayerInside)
                {
                    Debug.Log("[LootPosition] Skipped exterior pile while inside. lootId=" + lootId);
                    return;
                }
                Vector3 player = game.PlayerObject.transform.position;
                Transform exteriorRoot = game.PlayerEnterExit.ExteriorParent.transform;
                pos = new Vector3(
                    player.x + (float)((worldX - game.PlayerGPS.WorldX) / 40.0),
                    exteriorRoot.position.y + exteriorY,
                    player.z + (float)((worldZ - game.PlayerGPS.WorldZ) / 40.0));
                // Use this peer's standard loose-loot parent, not a name from the sender.
                if (exteriorRoot.childCount > 2) exteriorLootParent = exteriorRoot.GetChild(2);
                Debug.Log("[LootPosition] lootId=" + lootId + " DF=" + worldX + "/" + worldZ +
                    " senderUnity=" + new Vector3(x, y, z) + " localUnity=" + pos);
            }

            // The sender already has the real local dropped loot. Do not spawn a duplicate.
            // Instead, assign the network lootId to that existing local DroppedLoot# object.
            if (isLocalPlayer)
            {
                DaggerfallLoot existing = FindExistingLocalDroppedLootNear(pos);
                if (existing != null)
                {
                    RegisterLocalLoot(lootId, version, existing, items);
                    Debug.Log("[LootCatcher] Registered existing local dropped loot id=" + lootId + " version=" + version);
                }
                else
                {
                    Debug.LogWarning("[LootCatcher] Could not find sender's existing dropped loot near " + pos + " for lootId=" + lootId);
                }

                return;
            }

            if (lootPrefab == null)
            {
                Debug.LogError("[LootCatcher] Cannot spawn multiplayer loot because lootPrefab is null.");
                return;
            }

            GameObject parent = null;
            if (exterior)
            {
                parent = exteriorLootParent != null ? exteriorLootParent.gameObject : null;
            }
            else
            {
                // Bind replicated indoor loot to this peer's actual live interior/dungeon.
                // Do not trust sender hierarchy names: multiplayer dungeon conversion can leave
                // stale/local dungeon objects with the same scene name on a peer.
                PlayerEnterExit pEnterExit = GameManager.Instance.PlayerEnterExit;
                if (pEnterExit != null && pEnterExit.IsPlayerInsideDungeon && pEnterExit.Dungeon != null)
                    parent = pEnterExit.Dungeon.gameObject;
                else if (pEnterExit != null && pEnterExit.IsPlayerInsideBuilding && pEnterExit.Interior != null)
                    parent = pEnterExit.Interior.gameObject;
                else if (!string.IsNullOrEmpty(parentName))
                    parent = GameObject.Find(parentName);
            }

            if (parent == null)
            {
                Debug.LogWarning("[LootCatcher] Could not find current loot parent '" + parentName + "'. Multiplayer loot not spawned.");
                return;
            }

            GameObject lootHandler = Instantiate(lootPrefab, pos, Quaternion.identity);
            if (lootHandler == null)
            {
                Debug.LogError("[LootCatcher] Instantiate(lootPrefab) returned null.");
                return;
            }

            lootHandler.transform.parent = parent.transform;
            lootHandler.transform.position = pos;
            lootHandler.name = "MultiplayerLoot_" + lootId;

            // Use a DFU-valid dropped-loot icon. DaggerfallInventoryWindow.OnPop()
            // indexes DaggerfallLootDataTables.dropIconIdxs[dropIconArchive][dropIconTexture]
            // for playerOwned loot. If TextureArchive/TextureRecord do not match DFU's
            // drop icon table, closing the inventory can throw IndexOutOfRangeException.
            int iconArchive = DaggerfallLootDataTables.randomTreasureArchive;
            int iconRecord = GetSafeDropIconRecord();

            DaggerfallBillboard billboard = lootHandler.GetComponent<DaggerfallBillboard>();
            if (billboard != null)
            {
                billboard.SetMaterial(iconArchive, iconRecord);
                billboard.AlignToBase();
            }
            else
            {
                Debug.LogWarning("[LootCatcher] Spawned loot prefab has no DaggerfallBillboard.");
            }

            DaggerfallLoot loot = lootHandler.GetComponent<DaggerfallLoot>();
            if (loot == null)
                loot = lootHandler.AddComponent<DaggerfallLoot>();

            // Fully initialise the loot metadata expected by the inventory window and by
            // GameObjectHelper.RemoveLootContainer().
            loot.LoadID = DaggerfallUnity.NextUID;
            loot.ContainerType = LootContainerTypes.DroppedLoot;
            loot.ContainerImage = InventoryContainerImages.Chest;
            loot.TextureArchive = iconArchive;
            loot.TextureRecord = iconRecord;
            loot.customDrop = true;

            // This replicated barrel is not this client's own freshly dropped pile.
            // Keeping playerOwned=false avoids the DFU OnPop crash path.
            loot.playerOwned = false;
            loot.WorldContext = GameManager.Instance.PlayerEnterExit.WorldContext;

            loot.Items.Clear();
            int addedCount = AddSerializedItemsToLoot(loot, items);

            LootMultiplayer lootMultiplayer = lootHandler.GetComponent<LootMultiplayer>();
            if (lootMultiplayer == null)
                lootMultiplayer = lootHandler.AddComponent<LootMultiplayer>();

            RegisterLocalLoot(lootId, version, loot, items);

            Debug.Log("[LootCatcher] Spawned multiplayer lootId=" + lootId + " at " + lootHandler.transform.position + " with " + addedCount + " item(s). version=" + version);
        }
        catch (Exception ex)
        {
            // Mirror disconnects clients if an RPC handler throws.
            Debug.LogError("[LootCatcher] rpcSpawnLoot failed, but exception was caught to avoid Mirror disconnect. " + ex);
        }
    }

    DaggerfallLoot FindExistingLocalDroppedLootNear(Vector3 pos)
    {
        DaggerfallLoot[] allLoot = FindObjectsOfType<DaggerfallLoot>();
        DaggerfallLoot best = null;
        float bestDist = float.MaxValue;

        for (int i = 0; i < allLoot.Length; i++)
        {
            DaggerfallLoot loot = allLoot[i];
            if (loot == null)
                continue;

            // Sender's real local drop was renamed from DroppedLoot to DroppedLoot# by getPlayerLoot().
            if (loot.name != "DroppedLoot#" && !loot.name.StartsWith("DroppedLoot"))
                continue;

            LootMultiplayer existingMP = loot.GetComponent<LootMultiplayer>();
            if (existingMP != null && existingMP.lootId != 0)
                continue;

            float dist = Vector3.Distance(loot.transform.position, pos);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = loot;
            }
        }

        // Dropped pile positions should be very close, but allow some margin for parent/local offsets.
        if (best != null && bestDist <= 2.0f)
            return best;

        return null;
    }

    int GetSafeDropIconRecord()
    {
        int[] iconRecords = DaggerfallLootDataTables.randomTreasureIconIndices;
        if (iconRecords != null && iconRecords.Length > 0)
        {
            // Preserve the old barrel/treasure look if record 0 is valid for this archive.
            for (int i = 0; i < iconRecords.Length; i++)
            {
                if (iconRecords[i] == 0)
                    return 0;
            }

            return iconRecords[0];
        }

        return 0;
    }

    LootCatcher GetLocalLootCatcher()
    {
        if (PlayerMultiplayer.localPlayer != null)
        {
            LootCatcher catcher = PlayerMultiplayer.localPlayer.GetComponent<LootCatcher>();
            if (catcher != null)
                return catcher;
        }

        LootCatcher[] catchers = FindObjectsOfType<LootCatcher>();
        for (int i = 0; i < catchers.Length; i++)
        {
            if (catchers[i] != null && catchers[i].isLocalPlayer)
                return catchers[i];
        }

        // Fallback: prevents LootMultiplayer.lootCatcher from staying null.
        return this;
    }

    void RegisterLocalLoot(uint lootId, int version, DaggerfallLoot loot, string serializedItems, bool rename = true)
    {
        if (loot == null || retiredCorpseIds.Contains(lootId))
            return;

        localLootById[lootId] = loot;
        localLootItemsById[lootId] = serializedItems ?? string.Empty;
        localLootVersionById[lootId] = version;

        LootMultiplayer lootMultiplayer = loot.GetComponent<LootMultiplayer>();
        if (lootMultiplayer == null)
            lootMultiplayer = loot.gameObject.AddComponent<LootMultiplayer>();

        lootMultiplayer.lootCatcher = GetLocalLootCatcher();
        lootMultiplayer.ConfigureNetworkLoot(lootId, version, serializedItems ?? string.Empty);

        if (rename && !loot.name.Contains(lootId.ToString()))
            loot.name = loot.name + "_NetLoot_" + lootId;
    }

    static DaggerfallLoot FindLocalLootById(uint lootId)
    {
        DaggerfallLoot loot;
        if (localLootById.TryGetValue(lootId, out loot) && loot != null)
            return loot;

        LootMultiplayer[] all = FindObjectsOfType<LootMultiplayer>();
        for (int i = 0; i < all.Length; i++)
        {
            if (all[i] != null && all[i].lootId == lootId)
            {
                DaggerfallLoot found = all[i].GetComponent<DaggerfallLoot>();
                if (found != null)
                {
                    localLootById[lootId] = found;
                    return found;
                }
            }
        }

        return null;
    }

    int AddSerializedItemsToLoot(DaggerfallLoot loot, string items)
    {
        if (loot == null || loot.Items == null || string.IsNullOrEmpty(items))
            return 0;

        int addedCount = 0;
        string[] itemEntries = items.Split('#');

        foreach (string entry in itemEntries)
        {
            if (string.IsNullOrEmpty(entry))
                continue;

            string[] infos = entry.Split('@');
            if (infos.Length < 4)
            {
                Debug.LogWarning("[LootCatcher] Skipping malformed item entry: " + entry);
                continue;
            }

            int groupInt;
            int templateIndex;
            int material;
            int stackCount;

            if (!int.TryParse(infos[0], out groupInt) ||
                !int.TryParse(infos[1], out templateIndex) ||
                !int.TryParse(infos[2], out material) ||
                !int.TryParse(infos[3], out stackCount))
            {
                Debug.LogWarning("[LootCatcher] Skipping unparsable item entry: " + entry);
                continue;
            }

            ItemGroups itemGroup = getItemGroup(groupInt);
            if (itemGroup == ItemGroups.None)
                continue;

            if (infos.Length > 4 && infos[4] == "E1")
            {
                // Do not reapply armor/weapon generation after restoring exact saved state.
                if (infos.Length != 6 || (itemGroup != ItemGroups.Armor && itemGroup != ItemGroups.Weapons))
                    throw new InvalidOperationException("Invalid network equipment entry.");
                object boxedEquipment = null;
                var equipmentResult = new FullSerializer.fsSerializer().TryDeserialize(
                    FullSerializer.fsJsonParser.Parse(System.Text.Encoding.UTF8.GetString(
                        Convert.FromBase64String(infos[5]))),
                    typeof(DaggerfallWorkshop.Game.Serialization.ItemData_v1), ref boxedEquipment);
                if (equipmentResult.Failed)
                    throw new InvalidOperationException("Cannot restore network equipment: " + equipmentResult);
                var saved = (DaggerfallWorkshop.Game.Serialization.ItemData_v1)boxedEquipment;
                if (saved == null || saved.itemGroup != itemGroup || saved.isQuestItem ||
                    saved.nativeMaterialValue != material || saved.stackCount != stackCount)
                    throw new InvalidOperationException("Network equipment metadata does not match its header.");
                saved.uid = DaggerfallUnity.NextUID;
                // DFU's save loader also restores registered custom item classes.
                var restored = new ItemCollection();
                restored.DeserializeItems(new[] { saved });
                var equipment = restored.GetItem(0);
                if (equipment == null || equipment.TemplateIndex != templateIndex)
                    throw new InvalidOperationException("Network equipment template mismatch.");
                loot.Items.AddItem(equipment);
                addedCount++;
                continue;
            }

            ulong questUid;
            string questSymbol;
            int questBookMessage;
            int questItemValue;
            int questVariant;
            bool hasQuestMetadata = TryReadQuestLootMetadata(infos, out questUid, out questSymbol, out questBookMessage, out questItemValue, out questVariant);

            DaggerfallUnityItem item = null;

            // Quest books are the important special case. A book is not uniquely described
            // by ItemGroup + TemplateIndex. The actual book identity is item.message.
            // Without this, quest books from corpses rebuild as unrelated random books.
            if (hasQuestMetadata && itemGroup == ItemGroups.Books && questBookMessage > 0)
                item = ItemBuilder.CreateBook(questBookMessage);

            if (item == null)
                item = ItemBuilder.CreateItem(itemGroup, templateIndex);

            if (item == null)
            {
                Debug.LogWarning("[LootCatcher] ItemBuilder returned null for group=" + itemGroup + " templateIndex=" + templateIndex);
                continue;
            }

            item.stackCount = Mathf.Max(1, stackCount);

            switch (itemGroup)
            {
                case ItemGroups.Weapons:
                    ItemBuilder.ApplyWeaponMaterial(item, (WeaponMaterialTypes)material);
                    break;

                case ItemGroups.Armor:
                    PlayerEntity pEntity = GameManager.Instance.PlayerEntity;
                    ItemBuilder.ApplyArmorSettings(item, pEntity.Gender, pEntity.Race, (ArmorMaterialTypes)material);
                    break;
            }

            // Optional M2 metadata only augments the item created by the original path.
            // It does not alter the loot update/RPC/version mechanism.
            TryApplyMagicLootMetadata(infos, item);

            if (hasQuestMetadata)
            {
                try
                {
                    item.LinkQuestItem(questUid, new Symbol(questSymbol));
                    if (questBookMessage > 0)
                        item.message = questBookMessage;
                    if (questItemValue > 0)
                        item.value = questItemValue;
                    if (questVariant >= 0 && questVariant < item.TotalVariants)
                        item.CurrentVariant = questVariant;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[LootCatcher] Failed to restore quest loot metadata for symbol='" + questSymbol + "': " + ex.Message);
                }
            }

            loot.Items.AddItem(item);
            addedCount++;
        }

        return addedCount;
    }

    ItemGroups getItemGroup(int i)
    {
        switch ((ItemGroups)i)
        {
            case ItemGroups.QuestItems:
                return ItemGroups.None;
        }

        return (ItemGroups)i;
    }



    void RegisterLocalCorpseLoot(uint corpseLootId, int version, DaggerfallLoot corpseLoot, string serializedItems, string reason)
    {
        if (retiredCorpseIds.Contains(corpseLootId))
        {
            if (corpseLoot != null)
            {
                var stale = corpseLoot.GetComponent<LootMultiplayer>();
                if (stale != null) stale.SuppressRemovalNotification();
                GameObjectHelper.RemoveLootContainer(corpseLoot);
            }
            return;
        }
        if (corpseLoot == null)
            return;

        RegisterLocalLoot(corpseLootId, version, corpseLoot, serializedItems ?? string.Empty);

        // When the corpse marker is first created, DFU may still be finishing the corpse
        // item population. Do not let LootMultiplayer send an "unknown corpse lootId" update
        // before the server publishes the authoritative initial state.
        LootMultiplayer corpseLootMultiplayer = corpseLoot.GetComponent<LootMultiplayer>();
        if (corpseLootMultiplayer != null && reason == "local-corpse-created")
            corpseLootMultiplayer.SuppressContentUpdatesFor(1.0f);

        if (!corpseLoot.name.Contains("CorpseNetLoot"))
            corpseLoot.name = corpseLoot.name + "_CorpseNetLoot_" + corpseLootId;

        string pendingItems;
        int pendingVersion;
        if (pendingCorpseItemsById.TryGetValue(corpseLootId, out pendingItems))
        {
            pendingCorpseVersionById.TryGetValue(corpseLootId, out pendingVersion);
            pendingCorpseItemsById.Remove(corpseLootId);
            pendingCorpseVersionById.Remove(corpseLootId);

            Debug.Log("[LootCatcher] Applying pending corpse loot state. corpseLootId=" + corpseLootId + " version=" + pendingVersion + " reason=" + reason);
            ApplyReplaceLootContents(corpseLootId, pendingVersion, pendingItems);
            return;
        }

        Debug.Log("[LootCatcher] Registered local corpse loot. corpseLootId=" + corpseLootId + " version=" + version + " reason=" + reason + " items=" + (serializedItems ?? string.Empty));
    }

    [Server]
    public void ServerPublishCorpseLoot(uint corpseLootId, DaggerfallLoot corpseLoot, string authoritativeItems)
    {
        if (retiredCorpseIds.Contains(corpseLootId)) return;
        if (!NetworkServer.active)
            return;

        // A client may already have initialized and looted this dead enemy while
        // the host was paused. Bind the newly created host marker to that state.
        // Never reset its revision or resurrect items from the host's fresh roll.
        string sharedItems;
        int sharedVersion;
        if (serverLootItemsById.TryGetValue(corpseLootId, out sharedItems) &&
            serverLootVersionById.TryGetValue(corpseLootId, out sharedVersion))
        {
            serverPendingUnknownCorpseItemsById.Remove(corpseLootId);
            pendingCorpseItemsById.Remove(corpseLootId);
            pendingCorpseVersionById.Remove(corpseLootId);
            RegisterLocalLoot(corpseLootId, sharedVersion, corpseLoot, sharedItems);
            ApplyReplaceLootContents(corpseLootId, sharedVersion, sharedItems);
            TraceLootPause("server-corpse-reused", corpseLootId, "version=" + sharedVersion);
            rpcRegisterCorpseLoot(corpseLootId, sharedVersion, sharedItems);
            return;
        }

        const int version = 0;
        TraceLootPause("server-corpse-publish", corpseLootId, "items=" + (corpseLoot != null ? corpseLoot.Items.Count.ToString() : "missing"));

        string pendingClientItems;
        if (serverPendingUnknownCorpseItemsById.TryGetValue(corpseLootId, out pendingClientItems))
        {
            serverPendingUnknownCorpseItemsById.Remove(corpseLootId);
            authoritativeItems = pendingClientItems ?? string.Empty;
            Debug.LogWarning("[LootCatcher] Applied pending client corpse loot update during delayed server publish. corpseLootId=" + corpseLootId + " items=" + authoritativeItems);
        }

        serverLootItemsById[corpseLootId] = authoritativeItems ?? string.Empty;
        serverLootVersionById[corpseLootId] = version;

        RegisterLocalCorpseLoot(corpseLootId, version, corpseLoot, authoritativeItems ?? string.Empty, "server-publish");

        Debug.Log("[LootCatcher] Server published corpse loot. corpseLootId=" + corpseLootId + " version=" + version + " items=" + (authoritativeItems ?? string.Empty));
        rpcRegisterCorpseLoot(corpseLootId, version, authoritativeItems ?? string.Empty);
    }

    // Diagnostic only: follow quest inventory identities without changing them.
    sealed class CorpseQuestWatch
    {
        public ulong quest;
        public string symbol;
        public uint corpse;
        public string lastState;
        public readonly HashSet<ulong> seenItemIds = new HashSet<ulong>();
        public float until;
        public float nextLog;
        public int logsRemaining = 20;
    }
    readonly Dictionary<string, CorpseQuestWatch> corpseQuestWatches = new Dictionary<string, CorpseQuestWatch>();
    Coroutine corpseQuestWatchRoutine;

    void WatchCorpseQuestItems(uint id, string items)
    {
        if (!IsCorpseLootId(id) || string.IsNullOrEmpty(items)) return;
        var local = GetLocalLootCatcher();
        if (local != this) { if (local != null) local.WatchCorpseQuestItems(id, items); return; }
        foreach (string entry in items.Split('#'))
        {
            ulong quest; string symbol; int message, value, variant;
            if (!TryReadQuestLootMetadata(entry.Split('@'), out quest, out symbol, out message, out value, out variant)) continue;
            string key = quest + ":" + symbol;
            CorpseQuestWatch watch;
            if (!corpseQuestWatches.TryGetValue(key, out watch))
            {
                watch = new CorpseQuestWatch { quest = quest, symbol = symbol, corpse = id, until = Time.realtimeSinceStartup + 180f };
                corpseQuestWatches[key] = watch;
            }

        }
        if (corpseQuestWatches.Count > 0 && corpseQuestWatchRoutine == null)
            corpseQuestWatchRoutine = StartCoroutine(TraceCorpseQuestInventory());
    }

    IEnumerator TraceCorpseQuestInventory()
    {
        while (corpseQuestWatches.Count > 0)
        {
            TraceCorpseQuestInventoryNow("sample");
            yield return new WaitForSecondsRealtime(0.25f);
        }
        corpseQuestWatchRoutine = null;
    }

    void TraceCorpseQuestInventoryNow(string phase)
    {
        var local = GetLocalLootCatcher();
        if (local != this) { if (local != null) local.TraceCorpseQuestInventoryNow(phase); return; }
        var expired = new List<string>();
        foreach (var pair in corpseQuestWatches)
        {
            var w = pair.Value;
            if (Time.realtimeSinceStartup > w.until || w.logsRemaining <= 0) { expired.Add(pair.Key); continue; }
            try
            {
                var game = GameManager.Instance;
                var inventory = game.PlayerEntity.Items;
                var quest = QuestMachine.Instance.GetQuest(w.quest);
                var resource = quest != null ? quest.GetItem(new Symbol(w.symbol)) : null;
                var reference = resource != null ? resource.DaggerfallUnityItem : null;
                string carried = "";
                for (int itemIndex = 0; itemIndex < inventory.Count; itemIndex++)
                {
                    var item = inventory.GetItem(itemIndex);
                    if (item == null) continue;
                    bool linked = item.IsQuestItem && item.QuestUID == w.quest &&
                        item.QuestItemSymbol != null && item.QuestItemSymbol.Name == w.symbol;
                    if (linked || object.ReferenceEquals(item, reference)) w.seenItemIds.Add(item.UID);
                    if (linked || object.ReferenceEquals(item, reference) || w.seenItemIds.Contains(item.UID))
                        carried += item.UID + ":count=" + item.stackCount + ":linked=" + linked + ":resource=" + object.ReferenceEquals(item, reference) + ";";
                }
                var corpse = FindLocalLootById(w.corpse);
                string state = "carried=[" + carried + "] resourceUid=" + (reference != null ? reference.UID.ToString() : "none") +
                    " corpsePresent=" + (corpse != null) + " collectionAlias=" + (corpse != null && object.ReferenceEquals(corpse.Items, inventory));
                if (state != w.lastState && Time.realtimeSinceStartup >= w.nextLog)
                {
                    w.lastState = state;
                    w.nextLog = Time.realtimeSinceStartup + 1f;
                    --w.logsRemaining;
                    Debug.Log("[CorpseQuestInventory] phase=" + phase + " peer=" + (NetworkServer.active ? "host" : "client") +
                        " localNetId=" + netId + " quest=" + w.quest + " symbol=" + w.symbol + " corpse=" + w.corpse +
                        " realtime=" + Time.realtimeSinceStartup + " timeScale=" + Time.timeScale + " " + state);
                }
            }
            catch (Exception ex) { Debug.LogWarning("[CorpseQuestInventory] Probe stopped: " + ex.Message); expired.Add(pair.Key); }
        }
        foreach (string key in expired) corpseQuestWatches.Remove(key);
    }

    static void CachePendingCorpseSnapshot(uint id, int version, string items)
    {
        int previous;
        if (pendingCorpseVersionById.TryGetValue(id, out previous) && previous > version) return;
        pendingCorpseItemsById[id] = items ?? string.Empty;
        pendingCorpseVersionById[id] = version;
    }

    void rpcRegisterCorpseLoot(uint corpseLootId, int version, string authoritativeItems)
    {
        uint payload = SendBroadcastLootText(authoritativeItems);
        RpcRegisterCorpseLootPayload(corpseLootId, version, payload);
    }
    [ClientRpc]
    void RpcRegisterCorpseLootPayload(uint corpseLootId, int version, uint payload)
    {
        string authoritativeItems;
        if (!TakeDownstreamText(payload, out authoritativeItems)) return;
        if (retiredCorpseIds.Contains(corpseLootId)) return;
        try
        {
            WatchCorpseQuestItems(corpseLootId, authoritativeItems);
            DaggerfallLoot localCorpse = FindLocalLootById(corpseLootId);
            if (localCorpse != null)
            {
                ApplyReplaceLootContents(corpseLootId, version, authoritativeItems ?? string.Empty);
                return;
            }

            CachePendingCorpseSnapshot(corpseLootId, version, authoritativeItems);

            Debug.Log("[LootCatcher] Stored pending corpse loot state. corpseLootId=" + corpseLootId + " version=" + version);
        }
        catch (Exception ex)
        {
            Debug.LogError("[LootCatcher] rpcRegisterCorpseLoot failed for corpseLootId=" + corpseLootId + ". " + ex);
        }
    }

    bool IsInventoryCurrentlyViewingLoot(DaggerfallLoot loot)
    {
        try
        {
            if (loot == null || DaggerfallUI.Instance == null)
                return false;

            var inventoryWindow = DaggerfallUI.Instance.InventoryWindow;
            if (inventoryWindow == null)
                return false;

            if (inventoryWindow.LootTarget != loot)
                return false;

            if (DaggerfallUI.Instance.UserInterfaceManager != null &&
                DaggerfallUI.Instance.UserInterfaceManager.TopWindow != inventoryWindow)
                return false;

            return true;
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[LootCatcher] IsInventoryCurrentlyViewingLoot failed: " + ex.Message);
            return false;
        }
    }

    void TryRefreshOpenLootWindow(DaggerfallLoot loot, string reason)
    {
        try
        {
            if (!IsInventoryCurrentlyViewingLoot(loot))
                return;

            var inventoryWindow = DaggerfallUI.Instance.InventoryWindow;
            if (inventoryWindow == null)
                return;

            inventoryWindow.Refresh();

            Debug.Log("[LootCatcher] Refreshed open loot window after network loot update. reason=" + reason);
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[LootCatcher] TryRefreshOpenLootWindow failed: " + ex.Message);
        }
    }

    public void NotifyLootContentsChanged(uint lootId, int baseVersion, string newSerializedItems)
    {
        if (!isLocalPlayer)
        {
            LootCatcher local = GetLocalLootCatcher();
            if (local != null && local != this)
            {
                local.NotifyLootContentsChanged(lootId, baseVersion, newSerializedItems);
                return;
            }
        }

        if (!isLocalPlayer)
            return;

        Debug.Log("[LootCatcher] Sending content update lootId=" + lootId + " baseVersion=" + baseVersion + " items=" + newSerializedItems);
        uint upload = ++nextNonEditUpload;
        UploadLootText(lootId, upload, UploadLegacy, newSerializedItems ?? string.Empty);
        cmdUpdateLootContents(lootId, baseVersion, upload);
    }

    [Command]
    void cmdUpdateLootContents(uint lootId, int baseVersion, uint upload)
    {
        string newSerializedItems;
        if (!TakeUpload(lootId, upload, UploadLegacy, out newSerializedItems)) return;
        if (retiredCorpseIds.Contains(lootId)) return;
        if (!serverLootItemsById.ContainsKey(lootId))
        {
            if (IsCorpseLootId(lootId))
            {
                // Valid corpse loot timing gap. The client has a local corpse and removed an item,
                // but the host/server has not created/published its corpse yet because host time/UI
                // is paused. Queue the client's remaining contents and ACK without replacing or
                // disabling the client's loot window. When ServerPublishCorpseLoot() runs later,
                // this pending state becomes the initial authoritative corpse state.
                serverPendingUnknownCorpseItemsById[lootId] = newSerializedItems ?? string.Empty;
                Debug.LogWarning("[LootCatcher] Queued update for unknown corpse lootId=" + lootId + " until server corpse publish. items=" + (newSerializedItems ?? string.Empty));
                TargetAcknowledgePendingUnknownCorpseUpdate(connectionToClient, lootId, baseVersion,
                    SendTargetLootText(connectionToClient, newSerializedItems ?? string.Empty));
                return;
            }

            Debug.LogWarning("[LootCatcher] Server rejected content update for unknown lootId=" + lootId);
            TargetResyncLootContents(connectionToClient, lootId, 0,
                SendTargetLootText(connectionToClient, string.Empty), true);
            return;
        }

        // Registered inventory containers now edit via reservations. Never accept
        // an unsolicited whole-container poll from an observer or an older build.
        int version;
        serverLootVersionById.TryGetValue(lootId, out version);
        TargetResyncLootContents(connectionToClient, lootId, version,
            SendTargetLootText(connectionToClient, serverLootItemsById[lootId]), false);
    }

    [TargetRpc]
    void TargetResyncLootContents(NetworkConnection target, uint lootId, int version, uint payload, bool disable)
    {
        string items;
        if (!TakeDownstreamText(payload, out items)) return;
        if (disable)
            ApplyDisableLootById(lootId);
        else
            ApplyReplaceLootContents(lootId, version, items);
    }

    [TargetRpc]
    void TargetAcknowledgePendingUnknownCorpseUpdate(NetworkConnection target, uint lootId, int version, uint payload)
    {
        string items;
        if (!TakeDownstreamText(payload, out items)) return;
        try
        {
            DaggerfallLoot loot = FindLocalLootById(lootId);
            if (loot == null)
                return;

            localLootItemsById[lootId] = items ?? string.Empty;
            localLootVersionById[lootId] = version;

            LootMultiplayer lootMultiplayer = loot.GetComponent<LootMultiplayer>();
            if (lootMultiplayer != null)
                lootMultiplayer.ConfigureNetworkLoot(lootId, version, items ?? string.Empty);

            Debug.Log("[LootCatcher] ACK pending unknown corpse update. lootId=" + lootId + " version=" + version);
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[LootCatcher] TargetAcknowledgePendingUnknownCorpseUpdate failed for lootId=" + lootId + ": " + ex.Message);
        }
    }

    void rpcReplaceLootContents(uint lootId, int version, string items)
    {
        uint payload = SendBroadcastLootText(items);
        RpcReplaceLootContentsPayload(lootId, version, payload);
    }
    [ClientRpc]
    void RpcReplaceLootContentsPayload(uint lootId, int version, uint payload)
    {
        string items;
        if (TakeDownstreamText(payload, out items))
            ApplyReplaceLootContents(lootId, version, items);
    }

    void ApplyReplaceLootContents(uint lootId, int version, string items)
    {
        if (retiredCorpseIds.Contains(lootId)) return;
        try
        {
            DaggerfallLoot loot = FindLocalLootById(lootId);
            if (loot == null)
            {
                // An unobserved enemy has no local corpse yet. Keep revisions which
                // arrive while its replay marker is queued so old loot cannot reappear.
                if (IsCorpseLootId(lootId)) CachePendingCorpseSnapshot(lootId, version, items);
                else Debug.LogWarning("[LootCatcher] Could not find local lootId=" + lootId + " to replace contents.");
                return;
            }

            if (MultiplayerPropertyStorage.IsPropertyPayload(items))
            {
                ApplyPropertyContents(lootId, version, loot, items);
                return;
            }
            if (MultiplayerPropertyStorage.IsBinding(lootId, loot)) return;
            // Reject late shared snapshots after a furniture object becomes
            // private character storage. This also covers edit acknowledgements.
            if (WorldContainerSync.RejectSharedFurnitureSnapshot(loot)) return;
            LootMultiplayer lootMultiplayer = loot.GetComponent<LootMultiplayer>();
            if (lootMultiplayer != null && lootMultiplayer.DeferSnapshot(version, items))
                return;
            int appliedVersion;
            if (localLootVersionById.TryGetValue(lootId, out appliedVersion) && version < appliedVersion)
                return;
            if (lootMultiplayer != null)
                lootMultiplayer.BeginNetworkApply();

            WatchCorpseQuestItems(lootId, items);
            if (IsCorpseLootId(lootId)) TraceCorpseQuestInventoryNow("before-corpse-replace");

            // The server owns the shared/base corpse inventory, but intentionally knows
            // nothing about requester-only private quests. Preserve only those local
            // quest items across the base snapshot replacement.
            List<DaggerfallUnityItem> localOnlyPrivateQuestItems =
                IsCorpseLootId(lootId) ? CaptureLocalOnlyPrivateQuestLoot(loot) : null;

            // Physical Items tracks the live item instances. Clearing an identical
            // inventory replaces their UIDs and can trigger another physical drop.
            // Compare LIVE serialized contents, not only version/count or a cached
            // snapshot, so real local removals and server corrections still apply.
            bool preservePhysicalItems = ExternalLootPickupTracker.Enabled &&
                string.Equals(SerializeLootItems(loot), items ?? string.Empty, StringComparison.Ordinal);
            int added;
            int restoredPrivate = 0;
            if (preservePhysicalItems)
            {
                added = loot.Items.Count;
            }
            else
            {
                loot.Items.Clear();
                added = AddSerializedItemsToLoot(loot, items);
                restoredPrivate = RestoreLocalOnlyPrivateQuestLoot(loot, localOnlyPrivateQuestItems);
            }
            PartyQuestLootOverlay.ReconcileCorpse(loot);

            if (restoredPrivate > 0)
                Debug.Log("[PrivateQuestLoot] Preserved " + restoredPrivate +
                    " requester-only quest item(s) across corpse snapshot. lootId=" + lootId);

            if (IsCorpseLootId(lootId)) TraceCorpseQuestInventoryNow("after-corpse-replace");

            localLootItemsById[lootId] = items ?? string.Empty;
            localLootVersionById[lootId] = version;

            if (lootMultiplayer != null)
            {
                lootMultiplayer.ConfigureNetworkLoot(lootId, version, items ?? string.Empty);
                lootMultiplayer.EndNetworkApply();
            }

            TryRefreshOpenLootWindow(loot, "replace-contents");

            Debug.Log("[LootCatcher] " + (preservePhysicalItems ? "Preserved unchanged physical loot" : "Applied content replacement") +
                " for lootId=" + lootId + " version=" + version + " itemCount=" + added);
        }
        catch (Exception ex)
        {
            Debug.LogError("[LootCatcher] ApplyReplaceLootContents failed for lootId=" + lootId + ". " + ex);
        }
    }

    public void NotifyLootRemovedDelayed(uint lootId, Vector3 fallbackPos)
    {
        if (!isLocalPlayer)
        {
            LootCatcher local = GetLocalLootCatcher();
            if (local != null && local != this)
            {
                local.NotifyLootRemovedDelayed(lootId, fallbackPos);
                return;
            }
        }

        if (!isLocalPlayer)
            return;

        StartCoroutine(NotifyLootRemovedDelayedCoroutine(lootId, fallbackPos));
    }

    IEnumerator NotifyLootRemovedDelayedCoroutine(uint lootId, Vector3 fallbackPos)
    {
        // Do not send the network disable while DaggerfallInventoryWindow.OnPop() is still
        // cleaning up. Waiting one frame avoids re-entering inventory/loot cleanup logic.
        yield return null;

        if (lootId != 0)
            cmdDisableLootById(lootId);
        else
            DisableLootOn(fallbackPos);
    }

    [Command]
    void cmdDisableLootById(uint lootId)
    {
        // Scene/local cleanup cannot remove a dropped pile another player is using.
        if (lootEdits.ContainsKey(lootId) || (!IsCorpseLootId(lootId) && HasDroppedLootReaders(lootId)))
            return;
        // Corpse markers are local DFU corpse objects. Do not network-disable them just
        // because one client cleaned/unloaded one locally. Empty corpse contents are synced
        // through rpcReplaceLootContents(..., string.Empty) instead.
        if (IsCorpseLootId(lootId))
        {
            Debug.Log("[LootCatcher] Ignoring network disable for corpse lootId=" + lootId + ". Local corpse cleanup is left to DFU/culling.");
            return;
        }

        serverLootItemsById.Remove(lootId);
        serverLootVersionById.Remove(lootId);
        rpcDisableLootById(lootId);
    }

    [ClientRpc]
    void rpcDisableLootById(uint lootId)
    {
        ApplyDisableLootById(lootId);
    }

    void ApplyDisableLootById(uint lootId)
    {
        DaggerfallLoot loot = FindLocalLootById(lootId);
        if (loot == null)
        {
            localLootById.Remove(lootId);
            localLootItemsById.Remove(lootId);
            localLootVersionById.Remove(lootId);
            return;
        }

        LootMultiplayer lootMultiplayer = loot.GetComponent<LootMultiplayer>();
        if (lootMultiplayer != null)
            lootMultiplayer.SuppressRemovalNotification();

        localLootById.Remove(lootId);
        localLootItemsById.Remove(lootId);
        localLootVersionById.Remove(lootId);

        // If this player currently has the loot window open, do not disable the object
        // out from under DaggerfallInventoryWindow. Clear the contents and refresh the UI.
        // When the player closes the now-empty window, DFU's normal OnPop cleanup can remove it.
        if (IsInventoryCurrentlyViewingLoot(loot))
        {
            loot.Items.Clear();
            TryRefreshOpenLootWindow(loot, "disable-while-open");
            Debug.Log("[LootCatcher] LootId=" + lootId + " emptied while inventory window is open. Leaving object active until window closes.");
            return;
        }

        // A network-consumed custom drop must be removed, not merely hidden.
        // Otherwise SerializableLootContainer remains registered and DFU can cache/restore
        // the original owner's still-full DroppedLoot when the interior is entered again.
        loot.Items.Clear();
        GameObjectHelper.RemoveLootContainer(loot);
    }

    // Position fallback kept for old/unregistered loot.
    public void DisableLootOn(Vector3 pos)
    {
        clientDisableLootOn(pos.x, pos.y, pos.z);
    }

    [Client]
    void clientDisableLootOn(float x, float y, float z)
    {
        if (!isLocalPlayer)
            return;

        cmdDisableLootOn(x, y, z);
    }

    [Command]
    void cmdDisableLootOn(float x, float y, float z)
    {
        rpcDisableLootOn(x, y, z);
    }

    [ClientRpc]
    void rpcDisableLootOn(float x, float y, float z)
    {
        Debug.Log("[LootCatcher] Disable loot at " + new Vector3(x, y, z));

        Collider[] hitColliders = Physics.OverlapSphere(new Vector3(x, y, z), 0.25f);
        foreach (Collider hitCollider in hitColliders)
        {
            if (hitCollider == null)
                continue;

            DaggerfallLoot loot = hitCollider.gameObject.GetComponent<DaggerfallLoot>();
            if (loot != null)
            {
                LootMultiplayer lootMultiplayer = hitCollider.gameObject.GetComponent<LootMultiplayer>();
                if (lootMultiplayer != null)
                    lootMultiplayer.SuppressRemovalNotification();

                hitCollider.gameObject.SetActive(false);
            }
        }
    }
}


