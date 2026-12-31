// Runtime compatibility for Power Struggle location-entry encounter generation.
// No mod source, encounter tables, random rolls or mod assets are included.
// The installed mod still decides the encounter contents and personal effects.
// Requires the party world-simulation test patch.
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using Mirror;
using DaggerfallConnect;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.Serialization;
using DaggerfallWorkshop.Game.Utility;
using DaggerfallWorkshop.Utility;

public struct PowerStruggleVisitRequest : NetworkMessage
{
    public ulong party, epoch, token, knownVisualClaim;
    public int region, location;
    public byte kind; // 0 enter, 1 heartbeat, 2 leave, 3 observe existing claim
}

public struct PowerStruggleVisitReply : NetworkMessage
{
    public ulong party, epoch, token, claimId;
    public int region, location;
    public bool generate;
}

public struct PowerStruggleFlatState
{
    public int archive, record;
    public Vector3 position, scale;
}

// Same bounded message is used for authorized upload and cached delivery.
public struct PowerStruggleVisualSnapshot : NetworkMessage
{
    public ulong party, epoch, token, claimId;
    public int region, location;
    public PowerStruggleFlatState[] flats;
}

public sealed class PowerStruggleCompatibility : MonoBehaviour
{
    const string Prefix = "[PowerStruggleMP] ";
    const string ModTypeName = "PowerStruggle.PowerStruggle";
    const float LeaseSeconds = 30f, EmptyGraceSeconds = 15f;
    const int MaxVisuals = 64;
    static PowerStruggleCompatibility instance;
    static FieldInfo eventField;
    FieldInfo firstLocationField;
    PlayerGPS.OnEnterLocationRectEventHandler original, wrapper;
    bool serverRegistered, clientRegistered, loading;
    bool pending, visiting, observing;
    ulong nextToken;
    PowerStruggleVisitRequest visit;
    DFLocation pendingLocation;
    float nextHook, nextSend, requestDeadline, nextSweep;

    ulong nextClaimId, localClaimId;
    PowerStruggleFlatState[] localVisuals;
    readonly List<GameObject> localVisualObjects = new List<GameObject>();
    Transform localVisualParent;
    bool visualUploadPending, visualsAcknowledged;
    float nextVisualUpload, nextVisualRefresh, nextObserve, nextVisualErrorLog;

    // Server state belongs to a party/location, not to the listen host.
    // Membership/leadership changes are validated against the current route
    // without automatically clearing a still-occupied location.
    struct VisitKey : IEquatable<VisitKey>
    {
        public ulong party;
        public int region, location;
        public bool Equals(VisitKey b) { return party == b.party && region == b.region && location == b.location; }
        public override bool Equals(object obj) { return obj is VisitKey && Equals((VisitKey)obj); }
        public override int GetHashCode()
        {
            unchecked { return ((party.GetHashCode() * 397) ^ region) * 397 ^ location; }
        }
        public static VisitKey From(PowerStruggleVisitRequest r)
        {
            return new VisitKey { party = r.party, region = r.region, location = r.location };
        }
    }

    sealed class Occupant
    {
        public ulong token;
        public float expires;
        public bool generate;
    }

    sealed class Claim
    {
        public readonly Dictionary<uint, Occupant> occupants = new Dictionary<uint, Occupant>();
        public float emptyUntil = float.PositiveInfinity;
        public ulong id, generatorToken;
        public uint generator;
        public PowerStruggleFlatState[] flats; // null until generator publishes

    }

    readonly Dictionary<VisitKey, Claim> claims = new Dictionary<VisitKey, Claim>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Boot()
    {
        if (instance != null) return;
        var go = new GameObject("MP Power Struggle compatibility");
        DontDestroyOnLoad(go);
        go.AddComponent<PowerStruggleCompatibility>();
    }

    void Awake()
    {
        if (instance != null && instance != this) { Destroy(gameObject); return; }
        instance = this;
        wrapper = OnLocation;
        eventField = typeof(PlayerGPS).GetField("OnEnterLocationRect", BindingFlags.Static | BindingFlags.NonPublic);
        Mirror.NetworkManager.ServerExtensionsReady += RegisterServer;
        Mirror.NetworkManager.ClientExtensionsReady += RegisterClient;
        Mirror.NetworkManager.SessionStopped += SessionStopped;
        PlayerGPS.OnExitLocationRect += ExitLocation;
        SaveLoadManager.OnStartLoad += StartLoad;
        SaveLoadManager.OnLoad += FinishLoad;
        if (NetworkServer.active) RegisterServer();
        if (NetworkClient.active) RegisterClient();
    }

    void OnDestroy()
    {
        if (instance != this) return;
        ResetVisuals();
        RestoreHook();
        PlayerGPS.OnExitLocationRect -= ExitLocation;
        SaveLoadManager.OnStartLoad -= StartLoad;
        SaveLoadManager.OnLoad -= FinishLoad;
        Mirror.NetworkManager.ServerExtensionsReady -= RegisterServer;
        Mirror.NetworkManager.ClientExtensionsReady -= RegisterClient;
        Mirror.NetworkManager.SessionStopped -= SessionStopped;
        if (clientRegistered && NetworkClient.active)
        {
            NetworkClient.UnregisterHandler<PowerStruggleVisitReply>();
            NetworkClient.UnregisterHandler<PowerStruggleVisualSnapshot>();
        }
        if (serverRegistered && NetworkServer.active)
        {
            NetworkServer.UnregisterHandler<PowerStruggleVisitRequest>();
            NetworkServer.UnregisterHandler<PowerStruggleVisualSnapshot>();
        }
        instance = null;
    }

    void RegisterServer()
    {
        if (serverRegistered) return;
        NetworkServer.RegisterHandler<PowerStruggleVisitRequest>(ServerRequest);
        NetworkServer.RegisterHandler<PowerStruggleVisualSnapshot>(ServerVisuals);
        serverRegistered = true;
    }

    void RegisterClient()
    {
        if (clientRegistered) return;
        NetworkClient.RegisterHandler<PowerStruggleVisitReply>(ClientReply);
        NetworkClient.RegisterHandler<PowerStruggleVisualSnapshot>(ClientVisuals);
        clientRegistered = true;
    }

    void SessionStopped()
    {
        serverRegistered = clientRegistered = false;
        claims.Clear();
        nextClaimId = 0;
        nextObserve = nextVisualErrorLog = 0f;
        ResetVisuals();
        visiting = pending = observing = loading = false;
        // Outside a multiplayer session, the original handler is untouched.
        RestoreHook();
    }

    void StartLoad(SaveData_v1 data) { loading = true; ExitLocation(); }
    void FinishLoad(SaveData_v1 data) { loading = false; }

    // Replace only the installed mod's delegate in its existing invocation order.
    // No third-party code is loaded from a separate file or reproduced here.
    void TryHook()
    {
        if (eventField == null) return;
        try
        {
            var all = eventField.GetValue(null) as Delegate;
            if (all == null) return;
            foreach (Delegate d in all.GetInvocationList())
                if (d.Equals(wrapper)) return;
            foreach (Delegate d in all.GetInvocationList())
            {
                MethodInfo method = d.Method;
                if (method.DeclaringType == null || method.DeclaringType.FullName != ModTypeName ||
                    method.Name != "OnEnterLocationRect" || !method.IsStatic) continue;
                var handler = d as PlayerGPS.OnEnterLocationRectEventHandler;
                var first = method.DeclaringType.GetField("isFirstLocation", BindingFlags.Static | BindingFlags.NonPublic);
                if (handler == null || first == null || first.FieldType != typeof(bool)) continue;
                Delegate replacement = null;
                foreach (Delegate item in all.GetInvocationList())
                    replacement = Delegate.Combine(replacement, item.Equals(d) ? wrapper : item);
                eventField.SetValue(null, replacement);
                original = handler;
                firstLocationField = first;
                Debug.Log(Prefix + "Installed runtime location-entry hook; original encounter logic retained.");
                return;
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning(Prefix + "Could not install optional hook: " + ex.Message);
            nextHook = Time.realtimeSinceStartup + 30f;
        }
    }

    void RestoreHook()
    {
        if (eventField == null || original == null) return;
        try
        {
            var all = eventField.GetValue(null) as Delegate;
            if (all != null)
            {
                Delegate replacement = null;
                foreach (Delegate d in all.GetInvocationList())
                    replacement = Delegate.Combine(replacement, d.Equals(wrapper) ? original : d);
                eventField.SetValue(null, replacement);
            }
        }
        catch (Exception ex) { Debug.LogWarning(Prefix + "Could not restore callback: " + ex.Message); }
        // Keep original available if the reflection write failed, so its wrapper can still pass through.
    }

    bool LocalRoute(out ulong party, out ulong epoch)
    {
        party = epoch = 0;
        uint local, leader;
        return NetworkClient.active && NetworkClient.ready && !loading &&
            !(SaveLoadManager.HasInstance && SaveLoadManager.Instance.LoadInProgress) &&
            MultiplayerPartyManager.TryGetLocalWorldSimulationRoute(out local, out party, out leader, out epoch) &&
            WorldStateCatcher.IsSharedSimulationActive;
    }

    static bool AtLocation(int region, int location, bool outside)
    {
        if (!GameManager.HasInstance || !GameManager.Instance.StateManager.GameInProgress) return false;
        var gps = GameManager.Instance.PlayerGPS;
        if (gps == null || !gps.HasCurrentLocation || !gps.IsPlayerInLocationRect ||
            gps.CurrentRegionIndex != region || gps.CurrentLocationIndex != location) return false;
        var ee = GameManager.Instance.PlayerEnterExit;
        return !outside || (ee != null && !ee.IsPlayerInside);
    }

    void OnLocation(DFLocation location)
    {
        if (original == null) return;
        // Let the mod itself handle its first location after loading.
        // Do not call into its event logic ourselves or reproduce its checks.
        bool first;
        try { first = firstLocationField != null && (bool)firstLocationField.GetValue(null); }
        catch (Exception ex)
        {
            Debug.LogWarning(Prefix + "Could not read the mod's first-location flag; using original behavior: " + ex.Message);
            original(location);
            return;
        }
        ulong party, epoch;
        if (first || !LocalRoute(out party, out epoch) ||
            !AtLocation(location.RegionIndex, location.LocationIndex, true))
        {
            original(location);
            return;
        }
        if (visiting && !observing && visit.party == party && visit.region == location.RegionIndex &&
            visit.location == location.LocationIndex && visit.epoch == epoch)
            return; // same entry notification; avoid a second callback
        ExitLocation();
        if (++nextToken == 0UL) ++nextToken;
        visit = new PowerStruggleVisitRequest
        {
            party = party, epoch = epoch, token = nextToken,
            region = location.RegionIndex, location = location.LocationIndex, kind = 0
        };
        pendingLocation = location;
        visiting = pending = true;
        observing = false;
        requestDeadline = Time.realtimeSinceStartup + 8f;
        SendVisit(0);
    }

    void SendVisit(byte kind)
    {
        if (!NetworkClient.active || !NetworkClient.ready || !visiting) return;
        var msg = visit;
        msg.kind = kind;
        msg.knownVisualClaim = visualsAcknowledged ? localClaimId : 0UL;
        // Set deadline before Send (a local listen-server reply may be immediate).
        nextSend = Time.realtimeSinceStartup + (kind == 0 ? 1f : 5f);
        NetworkClient.Send(msg);
    }

    void ExitLocation()
    {
        if (visiting) SendVisit(2);
        visiting = pending = observing = false;
        ResetVisuals();
    }

    void Update()
    {
        float now = Time.realtimeSinceStartup;
        if (NetworkServer.active)
        {
            if (!serverRegistered) RegisterServer();
            if (now >= nextSweep) { nextSweep = now + 2f; Sweep(now); }
        }
        if (!NetworkClient.active) return;
        if (!clientRegistered) RegisterClient();
        if (now >= nextHook) { nextHook = now + 1f; TryHook(); }
        if (!visiting)
        {
            if (now >= nextObserve)
            {
                nextObserve = now + 1f;
                TryObserveCurrentLocation();
            }
            if (!visiting) return;
        }
        ulong party, epoch;
        if (!AtLocation(visit.region, visit.location, false))
        {
            ExitLocation();
            return;
        }
        if (!LocalRoute(out party, out epoch) || party != visit.party)
        {
            bool run = pending && !loading &&
                !(SaveLoadManager.HasInstance && SaveLoadManager.Instance.LoadInProgress) &&
                AtLocation(visit.region, visit.location, true);
            ExitLocation();
            if (run) InvokeOriginal(pendingLocation, false);
            return;
        }
        if (epoch != visit.epoch)
        {
            // Previous reply is stale, but the visit itself is still the same.
            // Retain token so the server returns the original decision.
            visit.epoch = epoch;
            nextSend = 0f;
        }
        if (pending && now >= requestDeadline)
        {
            pending = false;
            Debug.LogWarning(Prefix + "Visit authorization timed out; running local effects without encounter spawns.");
            if (AtLocation(visit.region, visit.location, true))
                InvokeOriginal(pendingLocation, true, true);
        }
        if (now >= nextSend) SendVisit(observing ? (byte)3 : pending ? (byte)0 : (byte)1);
        if (visualUploadPending && now >= nextVisualUpload) SendVisualUpload();
        if (localVisuals != null && now >= nextVisualRefresh) RefreshVisuals();
    }

    // A player joining/loading while already in town can observe an existing
    // decoration snapshot without generating a new event or reserving an
    // unclaimed location. The mod's own first-location skip remains unchanged.
    void TryObserveCurrentLocation()
    {
        if (original == null) return;
        ulong party, epoch;
        if (!LocalRoute(out party, out epoch) || !GameManager.HasInstance) return;
        var gps = GameManager.Instance.PlayerGPS;
        if (gps == null || !gps.HasCurrentLocation ||
            !AtLocation(gps.CurrentRegionIndex, gps.CurrentLocationIndex, true))
            return;
        if (++nextToken == 0UL) ++nextToken;
        visit = new PowerStruggleVisitRequest
        {
            party = party, epoch = epoch, token = nextToken,
            region = gps.CurrentRegionIndex, location = gps.CurrentLocationIndex, kind = 3
        };
        visiting = observing = true;
        pending = false;
        SendVisit(3);
    }

    void ClientReply(PowerStruggleVisitReply r)
    {
        if (!visiting || !pending || r.claimId == 0 || r.party != visit.party || r.epoch != visit.epoch ||
            r.token != visit.token || r.region != visit.region || r.location != visit.location) return;
        ulong party, epoch;
        if (!LocalRoute(out party, out epoch) || party != r.party || epoch != r.epoch) return;
        pending = false;
        nextSend = Time.realtimeSinceStartup + 5f;
        localClaimId = r.claimId;
        if (!AtLocation(r.region, r.location, true))
        {
            if (r.generate)
            {
                localVisuals = new PowerStruggleFlatState[0];
                visualUploadPending = true;
                SendVisualUpload();
            }
            return;
        }
        Debug.Log(Prefix + "Location " + r.region + "/" + r.location + " generate=" + r.generate);
        InvokeOriginal(pendingLocation, !r.generate, true);
    }

    void InvokeOriginal(DFLocation location, bool suppressEncounter, bool syncVisuals = false)
    {
        if (original == null) return;
        Transform parent = null;
        HashSet<int> beforeFlats = null;
        if (syncVisuals)
        {
            try
            {
                parent = CurrentVisualParent(visit.region, visit.location);
                if (parent != null) beforeFlats = SnapshotChildren(parent);
            }
            catch (Exception ex)
            {
                parent = null;
                beforeFlats = null;
                Debug.LogWarning(Prefix + "Could not snapshot existing town flats: " + ex.Message);
            }
        }

        // Only a denied visit needs inspection. DFU registers a FoeSpawner in
        // Awake, but normal counted spawners do not create or request enemies
        // until their Update. Capture existing spawners, run the installed mod
        // synchronously, then cancel its newly registered, matching spawners
        // before Unity can run their Update. No engine hook or base-file edit.
        HashSet<int> existing = null;
        if (suppressEncounter)
        {
            try
            {
                existing = new HashSet<int>();
                foreach (FoeSpawner spawner in ActiveGameObjectDatabase.GetActiveFoeSpawners())
                    if (spawner != null) existing.Add(spawner.GetInstanceID());
            }
            catch (Exception ex)
            {
                // Fail open rather than accidentally removing existing spawners.
                existing = null;
                Debug.LogWarning(Prefix + "Could not capture existing spawners; duplicate prevention unavailable: " + ex.Message);
            }
        }

        try { original(location); }
        catch (Exception ex) { Debug.LogWarning(Prefix + "Original mod callback failed: " + ex); }
        finally
        {
            if (existing != null)
            {
                try { CancelNewEncounterSpawners(existing); }
                catch (Exception ex)
                {
                    Debug.LogWarning(Prefix + "Could not finish cancelling duplicate spawners: " + ex.Message);
                }
            }
            if (syncVisuals && visiting)
            {
                try { FinishVisualCapture(parent, beforeFlats, suppressEncounter); }
                catch (Exception ex)
                {
                    Debug.LogWarning(Prefix + "Visual capture failed: " + ex.Message);
                    // An empty snapshot prevents repeated unrelated uploads.
                    if (!suppressEncounter && localClaimId != 0 && localVisuals == null)
                    {
                        localVisuals = new PowerStruggleFlatState[0];
                        visualUploadPending = true;
                        SendVisualUpload();
                    }
                }
            }
        }
    }

    // The registration window is just the synchronous original callback, not
    // a frame-wide scan. Conservatively match the observed runtime factory
    // signature for this mod version, ignoring unrelated spawners, zero-count
    // external-object spawners, already processed or network-spawned objects.
    // The registry has no caller provenance, so coincidentally identical
    // spawners created by a nested callback cannot be distinguished perfectly.
    static void CancelNewEncounterSpawners(HashSet<int> existing)
    {
        int cancelled = 0, foes = 0, unmatched = 0;
        var candidates = new List<FoeSpawner>();
        foreach (FoeSpawner spawner in ActiveGameObjectDatabase.GetActiveFoeSpawners())
        {
            if (spawner == null || existing.Contains(spawner.GetInstanceID())) continue;
            candidates.Add(spawner);
        }
        foreach (FoeSpawner spawner in candidates)
        {
            if (spawner == null) continue;
            if (spawner.SpawnCount <= 0 ||
                spawner.lastFoeType != MobileTypes.None || spawner.FoeType == MobileTypes.None ||
                !spawner.LineOfSightCheck || spawner.Parent != null ||
                spawner.transform.parent != null ||
                !Mathf.Approximately(spawner.MinDistance, 20f) ||
                !Mathf.Approximately(spawner.MaxDistance, 40f))
            {
                ++unmatched;
                continue;
            }
            var identity = spawner.GetComponent<NetworkIdentity>();
            if (identity != null && identity.netId != 0)
            {
                ++unmatched;
                continue;
            }
            // Disable immediately: Destroy alone is deferred until the end of
            // the frame and must not allow a subsequent Update to spawn foes.
            foes += spawner.SpawnCount;
            spawner.enabled = false;
            spawner.gameObject.SetActive(false);
            Destroy(spawner.gameObject);
            ++cancelled;
        }
        Debug.Log(Prefix + "Cancelled " + cancelled + " duplicate spawners (" + foes +
            " foes requested) before Update; left " + unmatched + " unmatched new spawners untouched.");
    }

    // Location-relative transforms make cosmetic flats follow the local town
    // root automatically across floating-origin shifts. No global scene scan.
    static Transform CurrentVisualParent(int region, int location)
    {
        if (!AtLocation(region, location, true)) return null;
        var gm = GameManager.Instance;
        if (gm.StreamingWorld == null) return null;
        var root = gm.StreamingWorld.CurrentPlayerLocationObject;
        if (root == null || !root.gameObject.activeInHierarchy ||
            (long)root.Summary.MapID != (long)gm.PlayerGPS.CurrentLocation.MapTableData.MapId)
            return null;
        return root.transform;
    }

    static HashSet<int> SnapshotChildren(Transform parent)
    {
        var ids = new HashSet<int>();
        for (int i = 0; i < parent.childCount; i++)
            ids.Add(parent.GetChild(i).GetInstanceID());
        return ids;
    }

    // Only the observed cosmetic flat identities are accepted on the wire.
    // These are texture IDs referencing the installed vanilla game, not
    // copied assets or a reimplementation of the mod's event generation.
    static bool IsVisualTexture(int archive, int record)
    {
        return (archive == 206 && (record == 15 || record == 16 || record == 24)) ||
            (archive == 200 && record == 17) ||
            (archive == 100 && record == 15) ||
            (archive == 101 && record == 5);
    }

    static bool IsEncounterFlat(Transform child, out PowerStruggleFlatState flat)
    {
        flat = default(PowerStruggleFlatState);
        if (child == null) return false;
        var billboard = child.GetComponent<DaggerfallBillboard>();
        var controller = child.GetComponent<CharacterController>();
        // Require the normal factory name and the disabled placement controller
        // of a newly created decorative object. Never touch pre-existing flats.
        if (billboard == null || controller == null || controller.enabled)
            return false;
        int archive = billboard.Summary.Archive, record = billboard.Summary.Record;
        if (!IsVisualTexture(archive, record) ||
            child.name != GameObjectHelper.GetGoFlatName(archive, record) ||
            child.GetComponent<NetworkIdentity>() != null)
            return false;
        flat = new PowerStruggleFlatState
        {
            archive = archive, record = record,
            position = child.localPosition, scale = child.localScale
        };
        return true;
    }

    static bool FiniteBound(float value, float limit)
    {
        return !float.IsNaN(value) && !float.IsInfinity(value) && Mathf.Abs(value) <= limit;
    }

    static bool ValidFlat(PowerStruggleFlatState flat)
    {
        return IsVisualTexture(flat.archive, flat.record) &&
            FiniteBound(flat.position.x, 20000f) && FiniteBound(flat.position.y, 20000f) &&
            FiniteBound(flat.position.z, 20000f) &&
            FiniteBound(flat.scale.x, 20f) && FiniteBound(flat.scale.y, 20f) &&
            FiniteBound(flat.scale.z, 20f) &&
            flat.scale.x > 0f && flat.scale.y > 0f && flat.scale.z > 0f;
    }

    static bool ValidVisuals(PowerStruggleFlatState[] flats)
    {
        if (flats == null || flats.Length > MaxVisuals) return false;
        foreach (var flat in flats)
            if (!ValidFlat(flat)) return false;
        return true;
    }

    static bool SameVisuals(PowerStruggleFlatState[] a, PowerStruggleFlatState[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (a[i].archive != b[i].archive || a[i].record != b[i].record ||
                a[i].position != b[i].position || a[i].scale != b[i].scale)
                return false;
        return true;
    }

    static bool PlausiblyPlaced(Transform t)
    {
        if (!GameManager.HasInstance || GameManager.Instance.PlayerObject == null)
            return false;
        // Don't relay abandoned factory objects left at world origin after
        // a failed placement. The bound is deliberately wider than the
        // observed decoration area, not another event placement algorithm.
        if (t.position == Vector3.zero) return false;
        Vector3 delta = t.position - GameManager.Instance.PlayerObject.transform.position;
        return delta.x * delta.x + delta.z * delta.z <= 80f * 80f &&
            Mathf.Abs(delta.y) <= 50f;
    }

    static void RemoveVisual(GameObject go)
    {
        if (go == null) return;
        go.SetActive(false);
        Destroy(go);
    }

    void ClearVisualObjects()
    {
        foreach (var go in localVisualObjects) RemoveVisual(go);
        localVisualObjects.Clear();
        localVisualParent = null;
    }

    void ResetVisuals()
    {
        ClearVisualObjects();
        localClaimId = 0;
        localVisuals = null;
        visualsAcknowledged = visualUploadPending = false;
        nextVisualUpload = nextVisualRefresh = 0f;
    }

    void FinishVisualCapture(Transform parent, HashSet<int> before, bool suppressEncounter)
    {
        // Work only with the direct children created during this invocation.
        // No other mod's scene-wide objects or existing town art is captured.
        var records = new List<PowerStruggleFlatState>();
        var objects = new List<GameObject>();
        int cancelled = 0, invalid = 0;

        if (parent != null && before != null &&
            parent == CurrentVisualParent(visit.region, visit.location))
        {
            // Snapshot child references first: disabling/destroying objects
            // should not change the indices being traversed.
            var children = new List<Transform>();
            for (int i = 0; i < parent.childCount; i++)
            {
                Transform child = parent.GetChild(i);
                if (!before.Contains(child.GetInstanceID())) children.Add(child);
            }
            foreach (Transform child in children)
            {
                PowerStruggleFlatState flat;
                if (!IsEncounterFlat(child, out flat)) continue;
                if (suppressEncounter)
                {
                    RemoveVisual(child.gameObject);
                    ++cancelled;
                    continue;
                }
                if (!ValidFlat(flat) || !PlausiblyPlaced(child) || records.Count >= MaxVisuals)
                {
                    RemoveVisual(child.gameObject);
                    ++invalid;
                    continue;
                }
                records.Add(flat);
                objects.Add(child.gameObject);
            }
        }
        else
            Debug.LogWarning(Prefix + "No stable town parent for this visual capture.");

        if (suppressEncounter)
        {
            Debug.Log(Prefix + "Cancelled " + cancelled + " duplicate decorative flats.");
            return;
        }
        if (!visiting || localClaimId == 0) return;
        ClearVisualObjects();
        localVisualObjects.AddRange(objects);
        localVisualParent = parent;
        localVisuals = records.ToArray();
        visualUploadPending = true;
        visualsAcknowledged = false;
        nextVisualUpload = 0f;
        Debug.Log(Prefix + "Visual capture claim=" + localClaimId + " flats=" +
            localVisuals.Length + " unplaced/invalid=" + invalid);
        SendVisualUpload();
    }

    void SendVisualUpload()
    {
        if (!visiting || !visualUploadPending || localClaimId == 0 ||
            localVisuals == null || !NetworkClient.active || !NetworkClient.ready)
            return;
        nextVisualUpload = Time.realtimeSinceStartup + 2f;
        NetworkClient.Send(new PowerStruggleVisualSnapshot
        {
            party = visit.party, epoch = visit.epoch, token = visit.token,
            region = visit.region, location = visit.location,
            claimId = localClaimId, flats = localVisuals
        });
    }

    void ClientVisuals(PowerStruggleVisualSnapshot msg)
    {
        if (!visiting || pending || msg.party != visit.party || msg.epoch != visit.epoch ||
            msg.token != visit.token || msg.region != visit.region || msg.location != visit.location ||
            msg.claimId == 0 || (localClaimId != 0 && msg.claimId < localClaimId) ||
            !ValidVisuals(msg.flats))
            return;
        ulong party, epoch;
        if (!LocalRoute(out party, out epoch) || party != msg.party || epoch != msg.epoch)
            return;
        bool same = localClaimId == msg.claimId && SameVisuals(localVisuals, msg.flats);
        if (!same) ClearVisualObjects();
        localClaimId = msg.claimId;
        localVisuals = msg.flats;
        visualUploadPending = false;
        visualsAcknowledged = true;
        nextVisualRefresh = 0f;
        Debug.Log(Prefix + "Visual snapshot accepted claim=" + localClaimId + " flats=" +
            localVisuals.Length + " retainedExisting=" + same);
        RefreshVisuals();
    }

    void RefreshVisuals()
    {
        nextVisualRefresh = Time.realtimeSinceStartup + 1f;
        if (!visiting || localVisuals == null) return;

        Transform parent = CurrentVisualParent(visit.region, visit.location);
        // Keep the descriptor list when an interior transition/terrain unload
        // temporarily removes the town root. Recreate on the next exterior.
        if (parent == null)
        {
            ClearVisualObjects();
            return;
        }
        if (localVisualParent != parent)
        {
            ClearVisualObjects();
            localVisualParent = parent;
        }
        while (localVisualObjects.Count < localVisuals.Length) localVisualObjects.Add(null);
        int created = 0;
        for (int i = 0; i < localVisuals.Length; i++)
        {
            if (localVisualObjects[i] != null) continue;
            var flat = localVisuals[i];
            GameObject go = null;
            try
            {
                go = GameObjectHelper.CreateDaggerfallBillboardGameObject(
                    flat.archive, flat.record, parent);
                go.transform.localPosition = flat.position;
                go.transform.localScale = flat.scale;
                // Replica is cosmetic: no activation/physics/loot/AI.
                foreach (Collider col in go.GetComponentsInChildren<Collider>(true))
                    col.enabled = false;
                localVisualObjects[i] = go;
                ++created;
            }
            catch (Exception ex)
            {
                RemoveVisual(go);
                nextVisualRefresh = Time.realtimeSinceStartup + 5f;
                if (Time.realtimeSinceStartup >= nextVisualErrorLog)
                {
                    nextVisualErrorLog = Time.realtimeSinceStartup + 5f;
                    Debug.LogWarning(Prefix + "Could not recreate decorative flat: " + ex.Message);
                }
            }
        }
        if (created > 0) Debug.Log(Prefix + "Recreated " + created +
            " shared decorative flats in location " + visit.region + "/" + visit.location);
    }

    void ServerVisuals(NetworkConnection sender, PowerStruggleVisualSnapshot msg)
    {
        if (sender == null || sender.identity == null || !sender.isAuthenticated ||
            !sender.isReady || msg.claimId == 0 || !ValidVisuals(msg.flats))
            return;
        uint netId = sender.identity.netId;
        var request = new PowerStruggleVisitRequest
        {
            party = msg.party, epoch = msg.epoch, token = msg.token,
            region = msg.region, location = msg.location
        };
        if (!ValidRoute(netId, request)) return;
        var key = VisitKey.From(request);
        Claim claim;
        Occupant member;
        if (!claims.TryGetValue(key, out claim) || claim.id != msg.claimId ||
            claim.generator != netId || claim.generatorToken != msg.token ||
            !claim.occupants.TryGetValue(netId, out member) ||
            member.token != msg.token || !member.generate)
            return;

        // A claim's first complete visual snapshot stays authoritative even
        // if its generator leaves while other members remain in the town.
        if (claim.flats != null)
        {
            SendVisualCache(sender, key, claim, msg.epoch, member.token);
            return;
        }
        claim.flats = msg.flats;
        Debug.Log(Prefix + "Server cached visual snapshot claim=" + claim.id +
            " flats=" + claim.flats.Length);
        foreach (NetworkConnection peer in NetworkServer.connections.Values)
        {
            if (peer == null || peer.identity == null || !peer.isAuthenticated || !peer.isReady)
                continue;
            Occupant recipient;
            if (!claim.occupants.TryGetValue(peer.identity.netId, out recipient)) continue;
            ulong party, epoch;
            uint leader;
            if (!MultiplayerPartyManager.ServerTryGetWorldSimulationRoute(peer.identity.netId,
                out party, out leader, out epoch) || party != key.party) continue;
            SendVisualCache(peer, key, claim, epoch, recipient.token);
        }
    }

    static void SendVisualCache(NetworkConnection peer, VisitKey key, Claim claim, ulong epoch, ulong token)
    {
        if (claim.flats == null) return;
        peer.Send(new PowerStruggleVisualSnapshot
        {
            party = key.party, epoch = epoch, token = token,
            region = key.region, location = key.location,
            claimId = claim.id, flats = claim.flats
        });
    }

    static bool ValidRoute(uint netId, PowerStruggleVisitRequest r)
    {
        ulong party, epoch;
        uint leader;
        return MultiplayerPartyManager.ServerTryGetWorldSimulationRoute(netId, out party, out leader, out epoch) &&
            party == r.party && epoch == r.epoch;
    }

    void ServerRequest(NetworkConnection connection, PowerStruggleVisitRequest r)
    {
        if (connection == null || connection.identity == null || !connection.isAuthenticated || !connection.isReady ||
            r.party == 0 || r.token == 0 || r.region < 0 || r.region >= 62 ||
            r.location < 0 || r.location > 10000 || r.kind > 3) return;
        uint netId = connection.identity.netId;
        if (netId == 0) return;
        var key = VisitKey.From(r);
        Claim claim;
        Occupant member;
        float now = Time.realtimeSinceStartup;
        claims.TryGetValue(key, out claim);
        if (r.kind == 2)
        {
            if (claim != null && claim.occupants.TryGetValue(netId, out member) && member.token == r.token)
            {
                claim.occupants.Remove(netId);
                if (claim.flats == null && claim.generator == netId && claim.generatorToken == member.token)
                    claim.flats = new PowerStruggleFlatState[0];
                if (claim.occupants.Count == 0) claim.emptyUntil = now + EmptyGraceSeconds;
            }
            return;
        }
        if (!ValidRoute(netId, r)) return;
        if (claim != null && claim.occupants.Count == 0 && now >= claim.emptyUntil)
        {
            claims.Remove(key);
            claim = null;
        }
        bool newClaim = claim == null;
        if (newClaim && r.kind == 3) return; // observation never creates a claim
        if (newClaim)
        {
            if (++nextClaimId == 0UL) ++nextClaimId;
            claim = new Claim { id = nextClaimId };
            if (r.kind == 0)
            {
                claim.generator = netId;
                claim.generatorToken = r.token;
            }
            else claim.flats = new PowerStruggleFlatState[0];
            claims[key] = claim;
        }
        if (!claim.occupants.TryGetValue(netId, out member) || member.token != r.token)
        {
            if (!newClaim && claim.flats == null &&
                claim.generator == netId && claim.generatorToken != r.token)
                claim.flats = new PowerStruggleFlatState[0];
            // A heartbeat can restore occupancy but must never grant a new encounter.
            member = new Occupant { token = r.token, generate = newClaim && r.kind == 0 };
            claim.occupants[netId] = member;
        }
        member.expires = now + LeaseSeconds;
        claim.emptyUntil = float.PositiveInfinity;
        if (r.kind == 0)
        {
            connection.Send(new PowerStruggleVisitReply
            {
                party = r.party, epoch = r.epoch, token = r.token,
                region = r.region, location = r.location,
                claimId = claim.id, generate = member.generate
            });
        }
        if (claim.flats != null && r.knownVisualClaim != claim.id)
            SendVisualCache(connection, key, claim, r.epoch, member.token);
    }

    void Sweep(float now)
    {
        foreach (VisitKey key in new List<VisitKey>(claims.Keys))
        {
            Claim claim = claims[key];
            foreach (uint netId in new List<uint>(claim.occupants.Keys))
            {
                ulong party, epoch;
                uint leader;
                if (claim.occupants[netId].expires <= now ||
                    !MultiplayerPartyManager.ServerTryGetWorldSimulationRoute(netId, out party, out leader, out epoch) ||
                    party != key.party)
                {
                    if (claim.flats == null && claim.generator == netId)
                        claim.flats = new PowerStruggleFlatState[0];
                    claim.occupants.Remove(netId);
                }
            }
            if (claim.occupants.Count != 0) continue;
            if (float.IsPositiveInfinity(claim.emptyUntil)) claim.emptyUntil = now + EmptyGraceSeconds;
            if (now >= claim.emptyUntil) claims.Remove(key);
        }
    }
}
