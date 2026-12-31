// Companion session transitions for LSO and mod roots registered through MultiplayerAPI.
// Uses the original NetworkClient and NetworkServer files; no replacement of either is required.
// Co-op runtime companion-session compatibility.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.IO;
using System.IO.Compression;
using System.Text;
using UnityEngine;
using Mirror;
using DaggerfallCoop.API;
using FullSerializer;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Utility;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.Entity;
using DaggerfallWorkshop.Game.Serialization;
using DaggerfallWorkshop.Game.UserInterfaceWindows;
public sealed partial class CompanionSessionCompatibility : MonoBehaviour
{
    public string[] partyContainerNames = { "LSO Party" };
    static CompanionSessionCompatibility instance;
    readonly Dictionary<int, LocalActor> locals = new Dictionary<int, LocalActor>();
    readonly Dictionary<string, LocalActor> byToken = new Dictionary<string, LocalActor>();
    readonly Dictionary<int, ServerActor> serverActors = new Dictionary<int, ServerActor>();
    readonly Dictionary<string, ServerActor> serverImports = new Dictionary<string, ServerActor>();
    readonly Dictionary<uint, Announce> announcements = new Dictionary<uint, Announce>();
    readonly Dictionary<uint, NetworkIdentity> initializedReplicas = new Dictionary<uint, NetworkIdentity>();
    bool restorePending;
    float nextImportAttempt;

    [Serializable]
    public class Snapshot
    {
        public EnemyData_v1 state;
        public MobileEnemy mobile;
    }
    public struct ImportRequest : NetworkMessage
    {
        public string token;
        public string statePayload;
        public string behaviourLayout;
        public Guid assetId;
        public Vector3 position;
        public Quaternion rotation;
        public bool dungeon, interior;
        public bool penwick, controlled;
        public uint vessel;
        public int vesselVersion;
        public int baseX, baseZ, offsetX, offsetZ;
    }
    public struct Announce : NetworkMessage
    {
        public uint netId, owner;
        public string token, statePayload;
    }
    public struct ImportRejected : NetworkMessage { public string token, reason; }

    sealed class LocalActor
    {
        public GameObject go;
        public string token = Guid.NewGuid().ToString("N");
        public Transform party;
        public bool reported, rootAfterDismissal, imported, rejected, restoring;
        public uint reporter, lsoNetId;
        public PenwickState pen;
        public Component retainedMinion;
        public bool pendingLocalSenses;
        public int activeSince;
        public int instanceId;
        public float nextContext;
        public int lastMode = -1;
        public float checkUntil, nextProbe, sampleTime;
        public bool sampled, reportedBlocked;
        public Vector3 samplePosition;
        public Snapshot snapshot;
        public Vector3 playerOffset;
        public readonly Dictionary<Behaviour, bool> paused = new Dictionary<Behaviour, bool>();
    }
    sealed class ServerActor
    {
        public GameObject go;
        public NetworkConnectionToClient owner;
        public string token;
        public Snapshot snapshot;
        public ImportRequest request;
        public bool prepared;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Install()
    {
        if (instance != null) return;
        var go = new GameObject("Companion Session Compatibility");
        DontDestroyOnLoad(go);
        instance = go.AddComponent<CompanionSessionCompatibility>();
    }

    void Awake()
    {
        if (instance != null && instance != this) { Destroy(gameObject); return; }
        instance = this;
        GameObjectHelper.PreserveActorAtMultiplayerStart += PreserveAtStartup;
        DynamicEnemyAuthority.LocalActorUpdate += TickActor;
        GameManager.OnEnemySpawn += ObservePenwickSpawn;
        SaveLoadManager.OnStartLoad += BeginFollowerLoad;
        SaveLoadManager.OnLoad += EndFollowerLoad;
        global::Mirror.NetworkManager.ClientExtensionsReady += RegisterClientHandlers;
        global::Mirror.NetworkManager.ServerExtensionsReady += RegisterServerHandlers;
        global::Mirror.NetworkManager.ResolveClientSpawn += ResolveImportedSpawn;
        global::Mirror.NetworkManager.ClientSpawnApplied += ApplyInitialPayload;
        global::Mirror.NetworkManager.ServerBeforeReady += AnnounceForReadyConnection;
        global::Mirror.NetworkManager.SessionStopping += RetainSessionActors;
        global::Mirror.NetworkManager.SessionStopped += MarkRestorePending;
        if (NetworkClient.active) RegisterClientHandlers();
        if (NetworkServer.active) RegisterServerHandlers();
    }

    // LSO itself is optional and is compiled at runtime. Use its actual local
    // follower list when available, without referencing or altering its assembly.
    const string LsoTypeName = "Assets.Scripts.Game.MacadaynuMods.LanguageSkillsOverhaulMod";
    FieldInfo lsoFollowersField, lsoClickedField;
    float nextLsoLookup, nextLsoSweep, nextReservationSweep;
    bool lsoReflectionFailed;
    static readonly FieldInfo pickerEvent = typeof(DaggerfallListPickerWindow)
        .GetField("OnItemPicked", BindingFlags.Instance | BindingFlags.NonPublic);
    DaggerfallListPickerWindow guardedPicker;
    DaggerfallListPickerWindow.OnItemPickedEventHandler originalPicker, guardedCallback;
    uint recruitSerial;
    PendingRecruit pendingRecruit;
    readonly Dictionary<uint, RecruitReservation> recruitReservations = new Dictionary<uint, RecruitReservation>();

    public struct LsoRecruitRequest : NetworkMessage { public uint actor, serial; }
    public struct LsoRecruitDecision : NetworkMessage { public uint actor, serial; public bool allowed; }
    sealed class RecruitReservation
    {
        public NetworkConnectionToClient sender;
        public float expires;
    }
    sealed class PendingRecruit
    {
        public uint actor, owner, serial;
        public float expires;
        public DaggerfallListPickerWindow picker;
        public DaggerfallListPickerWindow.OnItemPickedEventHandler callback;
        public DaggerfallEntityBehaviour target;
        public int index;
        public string item;
    }

    bool FindLsoFields()
    {
        if (lsoReflectionFailed) return false;
        if (lsoFollowersField != null && lsoClickedField != null) return true;
        if (Time.unscaledTime < nextLsoLookup) return false;
        nextLsoLookup = Time.unscaledTime + 2f;
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type type = assembly.GetType(LsoTypeName, false);
            if (type == null) continue;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            FieldInfo followers = type.GetField("enemyFollowers", flags);
            FieldInfo clicked = type.GetField("lastEnemyClicked", flags);
            if (followers == null || clicked == null ||
                !typeof(List<GameObject>).IsAssignableFrom(followers.FieldType) ||
                !typeof(DaggerfallEntityBehaviour).IsAssignableFrom(clicked.FieldType)) continue;
            lsoFollowersField = followers;
            lsoClickedField = clicked;
            Debug.Log("[MPCompanionRecruit] LSO follower fields found.");
            return true;
        }
        return false;
    }

    object ReadLsoField(FieldInfo field)
    {
        try { return field.GetValue(null); }
        catch (Exception error)
        {
            lsoReflectionFailed = true;
            Debug.LogWarning("[MPCompanionRecruit] Cannot read LSO fields; using hierarchy fallback: " + error.Message);
            return null;
        }
    }

    List<GameObject> LsoFollowers()
    {
        return FindLsoFields() ? ReadLsoField(lsoFollowersField) as List<GameObject> : null;
    }

    DaggerfallEntityBehaviour LsoClicked()
    {
        return FindLsoFields() ? ReadLsoField(lsoClickedField) as DaggerfallEntityBehaviour : null;
    }

    static bool ForeignOwner(DynamicEnemyAuthority authority, PlayerMultiplayer player)
    {
        return authority != null && authority.netId != 0 && player != null && player.netId != 0 &&
            authority.PersistentOwnerPlayerNetId != 0 && authority.PersistentOwnerPlayerNetId != player.netId;
    }

    void ForgetForeignLsoFollower(DynamicEnemyAuthority authority, List<GameObject> followers, Transform party)
    {
        bool removed = followers != null && followers.RemoveAll(go => go == authority.gameObject) != 0;
        bool detached = party != null && party.name == "LSO Party";
        if (detached) authority.transform.SetParent(null, true);
        authority.HasLocalOwnershipClaim = false;
        LocalActor local;
        if (locals.TryGetValue(authority.gameObject.GetInstanceID(), out local) && local.go == authority.gameObject)
        {
            local.reported = false;
            local.lsoNetId = 0;
            local.rootAfterDismissal = false;
            local.lastMode = -1;
            local.checkUntil = 0f;
        }
        // Never dismiss the other player's real follower or change its synced AI/team.
        if (removed || detached)
            Debug.Log($"[MPCompanionRecruit] Removed foreign LSO registration net={authority.netId} owner={authority.PersistentOwnerPlayerNetId}");
    }

    void SweepLsoFollowers(PlayerMultiplayer player)
    {
        List<GameObject> followers = LsoFollowers();
        if (followers == null) return;
        var seen = new HashSet<GameObject>();
        for (int i = followers.Count - 1; i >= 0; i--)
        {
            GameObject go = followers[i];
            if (go == null || !seen.Add(go))
            {
                followers.RemoveAt(i);
                continue;
            }
        }
        // Take a copy, because the conflict handler removes every matching entry.
        foreach (GameObject go in new List<GameObject>(followers))
        {
            var authority = go.GetComponent<DynamicEnemyAuthority>();
            if (ForeignOwner(authority, player))
                ForgetForeignLsoFollower(authority, followers, FindParty(go.transform));
        }
    }

    void RestoreLsoPicker()
    {
        if (guardedPicker != null && pickerEvent != null &&
            Equals(pickerEvent.GetValue(guardedPicker), guardedCallback))
            pickerEvent.SetValue(guardedPicker, originalPicker);
        guardedPicker = null;
        originalPicker = guardedCallback = null;
    }

    void ClearRecruitment()
    {
        pendingRecruit = null;
        RestoreLsoPicker();
        recruitReservations.Clear();
    }

    void UpdateLsoRecruitment()
    {
        if (NetworkServer.active && Time.unscaledTime >= nextReservationSweep)
        {
            nextReservationSweep = Time.unscaledTime + 0.25f;
            foreach (var pair in new List<KeyValuePair<uint, RecruitReservation>>(recruitReservations))
            {
                NetworkIdentity identity;
                if (pair.Value.expires <= Time.unscaledTime || pair.Value.sender == null ||
                    pair.Value.sender.identity == null || !NetworkServer.spawned.TryGetValue(pair.Key, out identity) ||
                    identity == null)
                {
                    recruitReservations.Remove(pair.Key);
                    continue;
                }
                var reservedAuthority = identity.GetComponent<DynamicEnemyAuthority>();
                if (reservedAuthority == null || reservedAuthority.PersistentOwnerPlayerNetId != 0)
                    recruitReservations.Remove(pair.Key);
            }
        }
        PlayerMultiplayer player = PlayerMultiplayer.localPlayer;
        if (!NetworkClient.ready || player == null || !player.isLocalPlayer || loadingOwner != 0)
        {
            pendingRecruit = null;
            RestoreLsoPicker();
            return;
        }
        if (Time.unscaledTime >= nextLsoSweep)
        {
            nextLsoSweep = Time.unscaledTime + 0.25f;
            SweepLsoFollowers(player);
        }
        if (pickerEvent == null || !FindLsoFields() || DaggerfallUI.UIManager == null) return;
        var picker = DaggerfallUI.UIManager.TopWindow as DaggerfallListPickerWindow;
        if (pendingRecruit != null)
        {
            if (pendingRecruit.picker != picker || pendingRecruit.owner != player.netId)
                pendingRecruit = null;
            else if (Time.unscaledTime >= pendingRecruit.expires)
            {
                Debug.LogWarning($"[MPCompanionRecruit] Recruitment request timed out net={pendingRecruit.actor}");
                pendingRecruit = null;
                DaggerfallUI.AddHUDText("Recruitment request timed out. Try again.");
            }
        }
        if (picker == guardedPicker) return;
        RestoreLsoPicker();
        if (picker == null || picker.ListBox.FindIndex("Follow Me") < 0) return;
        var target = LsoClicked();
        if (target == null || !(target.Entity is EnemyEntity)) return;
        var authority = target.GetComponent<DynamicEnemyAuthority>();
        if (authority == null || authority.netId == 0) return;
        var callback = pickerEvent.GetValue(picker) as DaggerfallListPickerWindow.OnItemPickedEventHandler;
        if (callback == null) return;
        // Limit this to an actual LSO picker, not another mod's similarly named option.
        bool lsoHandler = false;
        foreach (Delegate handler in callback.GetInvocationList())
            if (handler.Method.DeclaringType != null &&
                handler.Method.DeclaringType.Assembly == lsoClickedField.DeclaringType.Assembly) lsoHandler = true;
        if (!lsoHandler) return;

        guardedPicker = picker;
        originalPicker = callback;
        guardedCallback = (index, item) => OnLsoPick(picker, target, callback, index, item);
        pickerEvent.SetValue(picker, guardedCallback);
    }

    void OnLsoPick(DaggerfallListPickerWindow picker, DaggerfallEntityBehaviour target,
        DaggerfallListPickerWindow.OnItemPickedEventHandler callback, int index, string item)
    {
        PlayerMultiplayer player = PlayerMultiplayer.localPlayer;
        if (!NetworkClient.ready || player == null || !player.isLocalPlayer || item != "Follow Me")
        {
            pendingRecruit = null;
            callback(index, item);
            return;
        }
        if (pendingRecruit != null) return;
        if (loadingOwner != 0 || target == null || target != LsoClicked() || target.Entity == null ||
            target.Entity.CurrentHealth <= 0) return;
        var authority = target.GetComponent<DynamicEnemyAuthority>();
        if (authority == null || authority.netId == 0)
        {
            callback(index, item);
            return;
        }
        if (ForeignOwner(authority, player))
        {
            RejectLsoPick(picker, authority.netId);
            return;
        }
        var followers = LsoFollowers();
        if (followers != null && followers.Contains(target.gameObject)) return;
        pendingRecruit = new PendingRecruit
        {
            actor = authority.netId, owner = player.netId, serial = ++recruitSerial,
            picker = picker, callback = callback, target = target, index = index, item = item,
            expires = Time.unscaledTime + 5f
        };
        var request = new LsoRecruitRequest { actor = pendingRecruit.actor, serial = pendingRecruit.serial };
        if (NetworkServer.active) ReserveLsoRecruitment(NetworkServer.localConnection, request);
        else NetworkClient.Send(request);
    }

    void ReserveLsoRecruitment(NetworkConnectionToClient sender, LsoRecruitRequest request)
    {
        if (sender == null || !sender.isReady || sender.identity == null ||
            sender.identity.GetComponent<PlayerMultiplayer>() == null) return;
        bool allowed = false;
        NetworkIdentity identity;
        if (NetworkServer.spawned.TryGetValue(request.actor, out identity) && identity != null &&
            identity.observers.ContainsKey(sender.connectionId))
        {
            var authority = identity.GetComponent<DynamicEnemyAuthority>();
            var entity = identity.GetComponent<DaggerfallEntityBehaviour>();
            RecruitReservation reservation;
            if (authority != null && entity != null && entity.Entity is EnemyEntity && entity.Entity.CurrentHealth > 0 &&
                (authority.PersistentOwnerPlayerNetId == 0 || authority.PersistentOwnerPlayerNetId == sender.identity.netId) &&
                (!recruitReservations.TryGetValue(request.actor, out reservation) ||
                    reservation.expires <= Time.unscaledTime || reservation.sender == sender ||
                    reservation.sender == null || reservation.sender.identity == null))
            {
                recruitReservations[request.actor] = new RecruitReservation { sender = sender, expires = Time.unscaledTime + 10f };
                allowed = true;
            }
        }
        Debug.Log($"[MPCompanionRecruit] Reservation net={request.actor} player={sender.identity.netId} allowed={allowed}");
        var decision = new LsoRecruitDecision { actor = request.actor, serial = request.serial, allowed = allowed };
        if (sender == NetworkServer.localConnection) ReceiveLsoRecruitDecision(decision);
        else sender.Send(decision);
    }

    void ReceiveLsoRecruitDecision(LsoRecruitDecision decision)
    {
        PendingRecruit pending = pendingRecruit;
        if (pending == null || pending.actor != decision.actor || pending.serial != decision.serial) return;
        pendingRecruit = null;
        PlayerMultiplayer player = PlayerMultiplayer.localPlayer;
        if (!NetworkClient.ready || player == null || player.netId != pending.owner || loadingOwner != 0 ||
            Time.unscaledTime >= pending.expires || DaggerfallUI.UIManager == null ||
            DaggerfallUI.UIManager.TopWindow != pending.picker || pending.target == null ||
            pending.target != LsoClicked() || pending.target.Entity == null ||
            pending.target.Entity.CurrentHealth <= 0) return;
        var authority = pending.target.GetComponent<DynamicEnemyAuthority>();
        if (authority == null || authority.netId != pending.actor) return;
        if (!decision.allowed || ForeignOwner(authority, player))
        {
            RejectLsoPick(pending.picker, pending.actor);
            return;
        }
        // LSO still performs its own skill checks and ordinary recruitment.
        pending.callback(pending.index, pending.item);
        if (authority != null && authority.netId == pending.actor)
            TickActor(authority);
    }

    static void RejectLsoPick(DaggerfallListPickerWindow picker, uint actor)
    {
        Debug.Log($"[MPCompanionRecruit] Blocked conflicting/unavailable recruitment net={actor}");
        if (DaggerfallUI.UIManager.TopWindow == picker) DaggerfallUI.UIManager.PopWindow();
        DaggerfallUI.AddHUDText("This enemy is not available for recruitment.");
    }

    void OnDestroy()
    {
        if (instance != this) return;
        ResetPenwick();
        ClearRecruitment();
        GameObjectHelper.PreserveActorAtMultiplayerStart -= PreserveAtStartup;
        DynamicEnemyAuthority.LocalActorUpdate -= TickActor;
        GameManager.OnEnemySpawn -= ObservePenwickSpawn;
        SaveLoadManager.OnStartLoad -= BeginFollowerLoad;
        SaveLoadManager.OnLoad -= EndFollowerLoad;
        global::Mirror.NetworkManager.ClientExtensionsReady -= RegisterClientHandlers;
        global::Mirror.NetworkManager.ServerExtensionsReady -= RegisterServerHandlers;
        global::Mirror.NetworkManager.ResolveClientSpawn -= ResolveImportedSpawn;
        global::Mirror.NetworkManager.ClientSpawnApplied -= ApplyInitialPayload;
        global::Mirror.NetworkManager.ServerBeforeReady -= AnnounceForReadyConnection;
        global::Mirror.NetworkManager.SessionStopping -= RetainSessionActors;
        global::Mirror.NetworkManager.SessionStopped -= MarkRestorePending;
        instance = null;
    }

    Transform FindParty(Transform actor, bool requireLocalOwner = false)
    {
        for (Transform parent = actor.parent; parent != null; parent = parent.parent)
            foreach (string name in partyContainerNames)
                if (!string.IsNullOrEmpty(name) && parent.name == name)
                {
                    if (requireLocalOwner && name == "LSO Party" && NetworkClient.active &&
                        ForeignOwner(actor.GetComponent<DynamicEnemyAuthority>(), PlayerMultiplayer.localPlayer)) return null;
                    return parent;
                }
        // Keep the exact local parent for registered hierarchies with nested slots.
        return MultiplayerAPI.FindRegisteredCompanionRoot(actor.gameObject, requireLocalOwner) != null
            ? actor.parent : null;
    }

    LocalActor Track(GameObject go)
    {
        LocalActor local;
        if (!locals.TryGetValue(go.GetInstanceID(), out local) || local.go != go)
        {
            local = new LocalActor { go = go, instanceId = go.GetInstanceID(), party = FindParty(go.transform) };
            locals[go.GetInstanceID()] = local;
            byToken.Add(local.token, local);
        }
        return local;
    }

    bool PreserveAtStartup(GameObject go)
    {
        if (FindParty(go.transform) == null && !TrackExistingPenwick(go)) return false;
        LocalActor local = Track(go);
        if (local.snapshot == null)
        {
            try { local.snapshot = Capture(go); }
            catch (Exception error)
            {
                local.rejected = true;
                Debug.LogError("[MPCompanionSession] Preserved follower but cannot import its save state: " + error);
            }
        }
        // Returning true prevents the startup cleanup from destroying this object.
        return true;
    }

    void RegisterClientHandlers()
    {
        NetworkClient.RegisterHandler<PenwickRecovered>(ApplyPenwickRecovery);
        NetworkClient.RegisterHandler<PenwickEffect>(PlayPenwickEffect);
        NetworkClient.RegisterHandler<PenwickConsumed>(message => { if (!NetworkServer.active) RemoveLocalVessel(message.id); });
        NetworkClient.RegisterHandler<LsoRecruitDecision>(ReceiveLsoRecruitDecision);
        NetworkClient.RegisterHandler<Announce>(message => announcements[message.netId] = message);
        NetworkClient.RegisterHandler<ImportRejected>(message =>
        {
            LocalActor local;
            if (byToken.TryGetValue(message.token, out local)) RejectImport(local);
            Debug.LogError("[MPCompanionSession] Import rejected: " + message.reason);
        });
    }
    // The local object can disappear during mod restore, taking LateUpdate
    // and its ordinary dismissal command with it. Keep the old network IDs.
    public struct RetireLoadedFollower : NetworkMessage
    {
        public uint actor;
        public uint owner;
    }

    readonly Dictionary<uint, LocalActor> beforeLoad = new Dictionary<uint, LocalActor>();
    uint loadingOwner;
    int reconcileFrame = -1;

    void CancelLoadCleanup()
    {
        beforeLoad.Clear();
        loadingOwner = 0;
        reconcileFrame = -1;
    }

    void BeginFollowerLoad(SaveData_v1 data)
    {
        ClearReturnedMinions();
        PlayerMultiplayer player = PlayerMultiplayer.localPlayer;
        if (!NetworkClient.active || player == null || !player.isLocalPlayer || player.netId == 0) return;
        RetirePenwickOnLoad(player);
        pendingRecruit = null;
        RestoreLsoPicker();
        if (loadingOwner != player.netId) CancelLoadCleanup();
        loadingOwner = player.netId;
        reconcileFrame = -1;
        foreach (LocalActor local in locals.Values)
        {
            if (local.reporter != loadingOwner || !local.reported || local.lsoNetId == 0) continue;
            beforeLoad[local.lsoNetId] = local;
            local.checkUntil = 0f;
            local.lastMode = -1;
        }
    }

    void EndFollowerLoad(SaveData_v1 data)
    {
        // Allow other OnLoad handlers and deferred Unity destruction to finish.
        if (loadingOwner != 0) reconcileFrame = Time.frameCount + 2;
    }

    void ReconcileFollowerLoad()
    {
        if (!NetworkClient.active) { CancelLoadCleanup(); return; }
        if (reconcileFrame < 0)
        {
            if (SaveLoadManager.Instance != null && SaveLoadManager.Instance.LoadInProgress) return;
            // No completed load event. Leave normal membership handling in charge.
            CancelLoadCleanup();
            return;
        }
        if (Time.frameCount < reconcileFrame || !NetworkClient.ready) return;
        PlayerMultiplayer player = PlayerMultiplayer.localPlayer;
        if (player == null || !player.isLocalPlayer) return;
        if (player.netId != loadingOwner) { CancelLoadCleanup(); return; }

        foreach (var old in beforeLoad)
        {
            LocalActor local = old.Value;
            NetworkIdentity live;
            NetworkClient.spawned.TryGetValue(old.Key, out live);
            if (live != null && FindParty(live.transform, true) != null) continue;
            if (local.go != null && FindParty(local.go.transform, true) != null) continue;
            local.reported = false;
            local.lsoNetId = 0;
            if (local.go != null)
            {
                var authority = local.go.GetComponent<DynamicEnemyAuthority>();
                if (authority != null) authority.HasLocalOwnershipClaim = false;
            }
            LocalActor tracked;
            if (locals.TryGetValue(local.instanceId, out tracked) && tracked == local)
                locals.Remove(local.instanceId);
            byToken.Remove(local.token);
            announcements.Remove(old.Key);
            initializedReplicas.Remove(old.Key);
            var request = new RetireLoadedFollower { actor = old.Key, owner = loadingOwner };
            Debug.Log($"[MPCompanionLoad] Retiring old follower net={old.Key} owner={loadingOwner}");
            if (NetworkServer.active) RetireOnServer(NetworkServer.localConnection, request);
            else NetworkClient.Send(request);
        }
        CancelLoadCleanup();
    }

    void RetireOnServer(NetworkConnectionToClient sender, RetireLoadedFollower request)
    {
        if (!NetworkServer.active || sender == null || sender.identity == null ||
            request.owner == 0 || sender.identity.netId != request.owner ||
            sender.identity.GetComponent<PlayerMultiplayer>() == null) return;
        NetworkIdentity identity;
        if (!NetworkServer.spawned.TryGetValue(request.actor, out identity) || identity == null ||
            identity.connectionToClient != sender) return;
        var authority = identity.GetComponent<DynamicEnemyAuthority>();
        if (authority == null || authority.PersistentOwnerPlayerNetId != request.owner) return;
        var entity = identity.GetComponent<DaggerfallEntityBehaviour>();
        if (entity == null || !(entity.Entity is EnemyEntity) || entity.Entity.CurrentHealth <= 0) return;
        int key = identity.gameObject.GetInstanceID();
        ServerActor imported;
        if (serverActors.TryGetValue(key, out imported) && imported.go == identity.gameObject)
        {
            serverActors.Remove(key);
            serverImports.Remove(imported.owner.connectionId + ":" + imported.token);
        }
        Debug.Log($"[MPCompanionLoad] Despawning old follower net={request.actor} owner={request.owner}");
        NetworkServer.Destroy(identity.gameObject);
    }

    void RegisterServerHandlers()
    {
        NetworkServer.RegisterHandler<PenwickEffect>((c, fx) => RelayPenwickEffect(c as NetworkConnectionToClient, fx));
        NetworkServer.RegisterHandler<PenwickRecovered>((c, msg) => RecoverPenwick(c as NetworkConnectionToClient, msg));
        NetworkServer.RegisterHandler<PenwickRelease>((c, msg) => ReleasePenwick(c as NetworkConnectionToClient, msg));
        NetworkServer.RegisterHandler<LsoRecruitRequest>((connection, request) =>
            ReserveLsoRecruitment(connection as NetworkConnectionToClient, request));
        NetworkServer.RegisterHandler<RetireLoadedFollower>((connection, request) =>
            RetireOnServer(connection as NetworkConnectionToClient, request));
        NetworkServer.RegisterHandler<ImportRequest>((connection, request) =>
        {
            try { ImportOnServer(connection as NetworkConnectionToClient, request); }
            catch (Exception error)
            {
                Debug.LogException(error);
                connection.Send(new ImportRejected { token = request.token, reason = error.Message });
            }
        });
    }

    void Update()
    {
        if (returnedMinions.Count != 0)
        {
            try { UpdateReturnedMinions(); }
            catch (Exception ex) { Debug.LogException(ex); }
        }
        if (loadingOwner != 0) ReconcileFollowerLoad();
        if (NetworkClient.ready && loadingOwner == 0)
        {
            try { UpdatePenwick(); }
            catch (Exception error) { Debug.LogException(error); }
        }
        if (NetworkServer.active) SweepPenwickImports();
        if (NetworkClient.active || NetworkServer.active) UpdateLsoRecruitment();
        if (restorePending && !NetworkClient.active && !NetworkServer.active)
        {
            FinishLocalRestore();
            return;
        }
        if (!NetworkClient.ready || PlayerMultiplayer.localPlayer == null ||
            !PlayerMultiplayer.localPlayer.isLocalPlayer || Time.unscaledTime < nextImportAttempt) return;
        nextImportAttempt = Time.unscaledTime + 0.5f;
        foreach (LocalActor local in new List<LocalActor>(locals.Values))
        {
            if (loadingOwner != 0 && local.lsoNetId != 0 && beforeLoad.ContainsKey(local.lsoNetId)) continue;
            if (local.go == null || local.imported || local.rejected ||
                (local.pen == null ? FindParty(local.go.transform) == null : !ReadyPenwick(local))) continue;
            NetworkIdentity identity = local.go.GetComponent<NetworkIdentity>();
            if (identity == null || identity.netId != 0) continue;
            EnemyWorldPosition world = local.go.GetComponent<EnemyWorldPosition>();
            bool dungeon, interior;
            int bx, bz, ox, oz;
            if (world == null || !world.TryCaptureLocalActorContext(out dungeon, out interior, out bx, out bz, out ox, out oz)) continue;
            try
            {
                Snapshot snapshot = local.snapshot ?? Capture(local.go);
                string statePayload = Encode(snapshot);
                if (System.Text.Encoding.UTF8.GetByteCount(statePayload) > 32000)
                    throw new InvalidOperationException("Compressed follower state exceeds the 32 KB import limit.");
                var request = new ImportRequest { token = local.token, statePayload = statePayload,
                    behaviourLayout = BehaviourLayout(identity), assetId = identity.assetId,
                    position = local.go.transform.position, rotation = local.go.transform.rotation,
                    dungeon = dungeon, interior = interior, baseX = bx, baseZ = bz, offsetX = ox, offsetZ = oz };
                if (local.pen != null)
                {
                    request.penwick = true;
                    request.controlled = HasMinion(local.go);
                    local.pen.originalName = local.go.name;
                    if (!local.pen.sent)
                        Debug.Log($"[MPPenwick] Import request {local.go.name} vessel={local.pen.vessel} v={local.pen.version} controlled={request.controlled} host={NetworkServer.active}");
                    local.pen.sent = true;
                    request.vessel = local.pen.vessel;
                    request.vesselVersion = local.pen.version;
                }
                if (NetworkServer.active)
                    ImportOnServer(NetworkServer.localConnection, request);
                else
                    NetworkClient.Send(request);
            }
            catch (Exception error)
            {
                RejectImport(local);
                Debug.LogError("[MPCompanionSession] Import failed: " + error);
            }
        }
    }

    void ImportOnServer(NetworkConnectionToClient owner, ImportRequest request)
    {
        if (owner == null || !owner.isReady || owner.identity == null ||
            owner.identity.GetComponent<PlayerMultiplayer>() == null) return;
        if (string.IsNullOrEmpty(request.token) || request.token.Length != 32 ||
            string.IsNullOrEmpty(request.statePayload) || System.Text.Encoding.UTF8.GetByteCount(request.statePayload) > 32000)
            throw new InvalidOperationException("Invalid follower import payload.");
        string key = owner.connectionId + ":" + request.token;
        ServerActor existing;
        if (serverImports.TryGetValue(key, out existing) && existing.go != null) return;
        Snapshot snapshot = Decode(request.statePayload);
        if (snapshot == null || snapshot.state == null || snapshot.state.currentHealth <= 0 || snapshot.state.startingHealth <= 0 ||
            snapshot.mobile.ID < 0 || snapshot.mobile.ID >= EnemyBasics.Enemies.Length)
            throw new InvalidOperationException("Follower must have a valid living enemy state.");
        Action commitVessel = ValidatePenwick(owner, request, snapshot);
        LocalActor local = null;
        GameObject go;
        bool reusedLocal = owner == NetworkServer.localConnection && byToken.TryGetValue(request.token, out local);
        if (reusedLocal)
        {
            local = byToken[request.token];
            go = local.go;
        }
        else
        {
            go = GameObjectHelper.CreateEnemy(snapshot.state.gameObjectName, (MobileTypes)snapshot.mobile.ID,
                request.position, snapshot.mobile.Gender, null, snapshot.mobile.Reactions);
            go.GetComponent<DaggerfallEnemy>().LoadID = DaggerfallUnity.NextUID;
            ApplySnapshot(go, snapshot, true);
        }
        if (go == null) throw new InvalidOperationException("Original follower is no longer available.");
        NetworkIdentity importedIdentity = go.GetComponent<NetworkIdentity>();
        if (importedIdentity == null || importedIdentity.assetId != request.assetId ||
            BehaviourLayout(importedIdentity) != request.behaviourLayout)
        {
            if (!reusedLocal) Destroy(go);
            throw new InvalidOperationException("Follower prefab or NetworkBehaviour layout differs from the server enemy prefab. Original retained.");
        }
        if (reusedLocal) ResumePausedComponents(local);
        if (request.penwick)
            go.GetComponent<SetupDemoEnemy>().AlliedToPlayer = request.controlled;
        var server = new ServerActor { go = go, owner = owner, token = request.token, snapshot = snapshot, request = request };
        serverActors[go.GetInstanceID()] = server;
        serverImports[key] = server;
        // Parentage is local mod policy; the wire pose uses a scene-root object.
        Transform party = go.transform.parent;
        go.transform.SetParent(null, true);
        go.transform.SetPositionAndRotation(request.position, request.rotation);
        // A retained follower is no longer waiting to settle at its original quest marker.
        EnemyWorldPosition importedWorld = go.GetComponent<EnemyWorldPosition>();
        importedWorld.isCreateFoeWaveSpawn = false;
        importedWorld.isFixedQuestFoeRestrained = false;
        importedWorld.intendedSpawnPos = Vector3.zero;
        try
        {
            global::Mirror.NetworkManager.SpawnPreparedObject(go, owner, PrepareServerActor, AnnounceBeforeSpawn);
            if (importedIdentity.netId == 0)
                throw new InvalidOperationException("Mirror could not spawn the retained follower.");
        }
        catch
        {
            serverActors.Remove(go.GetInstanceID());
            serverImports.Remove(key);
            if (reusedLocal)
            {
                if (importedIdentity.netId != 0) NetworkServer.UnSpawn(go);
                go.transform.SetParent(party, true);
                ApplySnapshot(go, snapshot, false);
            }
            else if (importedIdentity.netId != 0) NetworkServer.Destroy(go);
            else Destroy(go);
            throw;
        }
        if (reusedLocal)
        {
            if (!request.penwick) go.transform.SetParent(party, true);
            local = byToken[request.token];
            local.imported = true;
            local.snapshot = null;
            RebindSenses(go);
        }
        if (request.penwick)
        {
            if (!reusedLocal) NeutralPenwickReplica(go, snapshot);
            if (commitVessel != null) commitVessel();
            if (!request.controlled)
                go.GetComponent<DynamicEnemyAuthority>().SetPersistentOwner(false, owner);
        }
        Debug.Log("[MPCompanionSession] Imported follower '" + go.name + "' owner=" + owner.identity.netId + " net=" + go.GetComponent<NetworkIdentity>().netId);
    }

    void PrepareServerActor(NetworkIdentity identity)
    {
        ServerActor server;
        if (!serverActors.TryGetValue(identity.gameObject.GetInstanceID(), out server) || server.prepared) return;
        server.prepared = true;
        // Undo generic fresh-spawn health/team initialization on this retained actor.
        ApplySnapshot(identity.gameObject, server.snapshot, false);
        SetupDemoEnemy setup = identity.GetComponent<SetupDemoEnemy>();
        setup.SyncedSpawnHealth = 0;
        if (server.request.penwick)
        {
            setup.SyncedMotorIsHostile = server.snapshot.state.isHostile;
            setup.AlliedToPlayer = server.request.controlled;
        }
        setup.isDungeonEnemy = server.request.dungeon;
        setup.MarkInitialServerSettingsApplied();
        DynamicEnemyAuthority authority = identity.GetComponent<DynamicEnemyAuthority>();
        EnemyWorldPosition world = identity.GetComponent<EnemyWorldPosition>();
        authority.ResumeRetainedActorNetworking();
        authority.SetPersistentOwner(true, server.owner);
        var request = server.request;
        world.ApplyBoundActorContext(request.dungeon, request.interior, request.baseX, request.baseZ,
            request.offsetX, request.offsetZ, server.owner);
        world.ResumeRetainedActorNetworking();
    }

    void AnnounceBeforeSpawn(NetworkIdentity identity, NetworkConnection connection)
    {
        ServerActor server;
        if (connection == NetworkServer.localConnection ||
            !serverActors.TryGetValue(identity.gameObject.GetInstanceID(), out server)) return;
        Snapshot snapshot;
        string payload;
        try
        {
            snapshot = Capture(identity.gameObject);
            payload = Encode(snapshot);
            server.snapshot = snapshot;
        }
        catch (Exception error)
        {
            Debug.LogWarning("[MPCompanionSession] Sending last valid replica state: " + error.Message);
            payload = Encode(server.snapshot);
        }
        connection.Send(new Announce { netId = identity.netId, owner = server.owner.identity != null ? server.owner.identity.netId : 0,
            token = server.token, statePayload = payload });
    }

    void AnnounceForReadyConnection(NetworkConnection connection)
    {
        if (connection == NetworkServer.localConnection) return;
        foreach (ServerActor server in new List<ServerActor>(serverActors.Values))
        {
            if (server.go == null) continue;
            NetworkIdentity identity = server.go.GetComponent<NetworkIdentity>();
            if (identity != null && identity.netId != 0) AnnounceBeforeSpawn(identity, connection);
        }
    }

    NetworkIdentity ResolveImportedSpawn(SpawnMessage message)
    {
        Announce announce;
        if (!announcements.TryGetValue(message.netId, out announce)) return null;
        NetworkIdentity existing;
        if (NetworkClient.spawned.TryGetValue(message.netId, out existing) && existing != null) return null;

        GameObject go = ReuseSpawn(message);
        bool reused = go != null;
        if (!reused)
        {
            // Ordinary spawns never enter this path. Only announced imported actors do.
            GameObject prefab;
            if (!NetworkClient.GetPrefab(message.assetId, out prefab))
                throw new InvalidOperationException("Imported actor prefab is not registered on this client.");
            go = Instantiate(prefab, message.position, message.rotation);
        }
        LocalActor local;
        Snapshot snapshot = reused && byToken.TryGetValue(announce.token, out local) && local.snapshot != null
            ? local.snapshot : Decode(announce.statePayload);
        ApplySnapshot(go, snapshot, !reused);
        go.GetComponent<SetupDemoEnemy>().MarkInitialServerSettingsApplied();
        return go.GetComponent<NetworkIdentity>();
    }

    GameObject ReuseSpawn(SpawnMessage message)
    {
        Announce announce;
        if (!announcements.TryGetValue(message.netId, out announce)) return null;
        LocalActor local;
        if (!byToken.TryGetValue(announce.token, out local) || local.go == null) return null;
        // A hostile summon can switch simulation owner during spawn. Reuse
        // only the caster’s exact pending token, even in a handoff.
        if (!message.isOwner && (local.pen == null || !local.pen.sent ||
            PlayerMultiplayer.localPlayer == null || announce.owner != PlayerMultiplayer.localPlayer.netId)) return null;
        NetworkIdentity identity = local.go.GetComponent<NetworkIdentity>();
        if (identity == null || identity.netId != 0 || identity.assetId != message.assetId) return null;
        local.party = FindParty(local.go.transform) ?? local.party;
        local.go.transform.SetParent(null, true);
        ResumePausedComponents(local);
        return local.go;
    }

    void ApplyInitialPayload(NetworkIdentity identity)
    {
        Announce announce;
        if (!announcements.TryGetValue(identity.netId, out announce)) return;
        // Spawn payloads also accompany authority changes; only initialize once.
        announcements.Remove(identity.netId);
        NetworkIdentity initialized;
        if (initializedReplicas.TryGetValue(identity.netId, out initialized) && initialized == identity) return;
        LocalActor local;
        bool reuse = byToken.TryGetValue(announce.token, out local) && local.go == identity.gameObject;
        Snapshot snapshot = reuse && local.snapshot != null ? local.snapshot : Decode(announce.statePayload);
        ApplySnapshot(identity.gameObject, snapshot, false);
        identity.GetComponent<SetupDemoEnemy>().MarkInitialServerSettingsApplied();
        initializedReplicas[identity.netId] = identity;
        if (!reuse && snapshot.state.gameObjectName != null &&
            snapshot.state.gameObjectName.StartsWith("Penwick ", StringComparison.Ordinal))
            NeutralPenwickReplica(identity.gameObject, snapshot);
        if (reuse)
        {
            if (local.pen == null) local.go.transform.SetParent(local.party, true);
            else if (HasMinion(local.go) && local.pen.originalName != null)
                local.go.name = local.pen.originalName;
            local.imported = true;
            local.snapshot = null;
            identity.GetComponent<DynamicEnemyAuthority>().ResumeRetainedActorNetworking();
            RebindSenses(local.go);
            Debug.Log("[MPCompanionSession] Reused original follower object '" + local.go.name + "' net=" + identity.netId);
        }
    }

    // Watch only an actual exterior <-> dungeon change on the owning peer.
    // Wait for LSO to do the long-distance move first. Never move a replica.
    static bool CheckEntrance(LocalActor local, int mode, uint id)
    {
        float now = Time.time;
        if (mode != local.lastMode)
        {
            local.checkUntil = 0f;
            if ((local.lastMode == 0 && mode == 2) || (local.lastMode == 2 && mode == 0))
            {
                local.checkUntil = now + 3f;
                local.nextProbe = now + 0.15f;
                local.sampled = false;
                local.reportedBlocked = false;
            }
        }
        if (now >= local.checkUntil || now < local.nextProbe) return false;
        local.nextProbe = now + 0.15f;
        Transform actor = local.go.transform;
        var gm = GameManager.Instance;
        CharacterController player = gm.PlayerController;
        CharacterController body = local.go.GetComponent<CharacterController>();
        var senses = local.go.GetComponent<EnemySenses>();
        var entity = local.go.GetComponent<DaggerfallEntityBehaviour>();
        var motor = local.go.GetComponent<EnemyMotor>();
        if (senses == null || senses.Target != null || senses.SecondaryTarget != null ||
            entity == null || entity.Entity == null || entity.Entity.CurrentHealth <= 0 ||
            motor == null || motor.IsHostile || motor.KnockbackSpeed > 0f)
        {
            local.checkUntil = 0f;
            return false;
        }
        if (player == null || !player.enabled || body == null || !body.enabled) return false;
        Vector3 here = actor.position;
        Vector3 origin = player.bounds.center;
        Vector3 center = body.bounds.center;
        float distance = Vector3.Distance(center, origin);
        if (distance > 12f || Mathf.Abs(center.y - origin.y) > 2.5f) return false;
        if (!local.sampled || (here - local.samplePosition).sqrMagnitude > 0.0225f)
        {
            local.sampled = true;
            local.samplePosition = here;
            local.sampleTime = now;
            return false;
        }
        if (now - local.sampleTime < 0.3f) return false;

        // A hollow entrance can contain the whole capsule without overlapping
        // a wall. Check the line from the player's side as well as side contact.
        RaycastHit wall;
        bool blocked = EntranceWall(origin, center, actor, player.transform, out wall);
        bool stuck = distance > 3.5f && (body.collisionFlags & CollisionFlags.Sides) != 0;
        if (!blocked && !stuck) return false;
        string reason = blocked ? wall.collider.name : "stationary-side-contact";
        float radius = Mathf.Max(body.bounds.extents.x, body.bounds.extents.z);
        float half = body.bounds.extents.y;
        if (radius <= 0f || half < radius - 0.001f) return false;
        float spacing = Mathf.Max(1.25f, player.bounds.extents.x + radius + 0.25f);
        Vector3 forward = Vector3.ProjectOnPlane(player.transform.forward, Vector3.up).normalized;
        if (forward.sqrMagnitude < 0.5f) forward = Vector3.forward;
        for (int i = 0; i < 16; i++)
        {
            Vector3 direction = Quaternion.AngleAxis(45f * (i % 8), Vector3.up) * forward;
            Vector3 probe = origin + direction * (spacing + (i / 8) * 0.55f);
            probe.y = player.bounds.min.y + 0.6f;
            RaycastHit floor;
            if (!Physics.Raycast(probe, Vector3.down, out floor, 1.3f,
                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) continue;
            if (floor.normal.y < 0.85f || floor.collider.GetComponentInParent<CharacterController>() != null ||
                floor.collider.attachedRigidbody != null && !floor.collider.attachedRigidbody.isKinematic) continue;
            Vector3 spot = floor.point + Vector3.up * (half + 0.06f);
            Vector3 axis = Vector3.up * Mathf.Max(0f, half - radius);
            if (EntranceWall(origin, spot, actor, player.transform, out wall)) continue;
            if (Physics.CheckCapsule(spot - axis, spot + axis, radius + 0.02f,
                Physics.AllLayers, QueryTriggerInteraction.Ignore)) continue;

            // Keep the controller enabled to preserve pairwise collision ignores.
            actor.position = here + (spot - center);
            Physics.SyncTransforms();
            local.checkUntil = 0f;
            Debug.Log($"[MPCompanionEntrance] net={id} dungeon={mode == 2} reason='{reason}' from={here:F2} to={actor.position:F2}");
            return true;
        }
        if (!local.reportedBlocked)
        {
            local.reportedBlocked = true;
            Debug.Log($"[MPCompanionEntrance] net={id} no clear spot yet, reason='{reason}' at={here:F2}");
        }
        return false;
    }

    static bool EntranceWall(Vector3 from, Vector3 to, Transform actor, Transform player, out RaycastHit wall)
    {
        Vector3 delta = to - from;
        foreach (RaycastHit hit in Physics.RaycastAll(from, delta.normalized, delta.magnitude,
            Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
        {
            Transform t = hit.collider.transform;
            if (t.IsChildOf(actor) || t.IsChildOf(player) ||
                hit.collider.GetComponentInParent<CharacterController>() != null ||
                hit.collider.GetComponentInParent<PlayerMultiplayer>() != null) continue;
            wall = hit;
            return true;
        }
        wall = default(RaycastHit);
        return false;
    }

    void TickActor(DynamicEnemyAuthority authority)
    {
        LocalActor penActor;
        if (locals.TryGetValue(authority.gameObject.GetInstanceID(), out penActor) &&
            penActor.pen != null && penActor.go == authority.gameObject)
        {
            if (NetworkClient.ready && loadingOwner == 0) TickPenwick(penActor, authority);
            return;
        }
        Transform party = FindParty(authority.transform);
        if (NetworkClient.ready && loadingOwner == 0 && party != null && party.name == "LSO Party" &&
            ForeignOwner(authority, PlayerMultiplayer.localPlayer))
        {
            ForgetForeignLsoFollower(authority, LsoFollowers(), party);
            return;
        }
        LocalActor local;
        if (party == null && !locals.TryGetValue(authority.gameObject.GetInstanceID(), out local)) return;
        local = Track(authority.gameObject);
        if (loadingOwner != 0 && beforeLoad.ContainsKey(authority.netId)) return;
        bool member = party != null;
        authority.HasLocalOwnershipClaim = member;
        if (!NetworkClient.active)
        {
            local.reported = false; local.reporter = 0;
            return;
        }
        PlayerMultiplayer player = PlayerMultiplayer.localPlayer;
        if (!NetworkClient.ready || !authority.isClient || authority.netId == 0 || player == null || !player.isLocalPlayer) return;
        if (local.reporter != player.netId) { local.reporter = player.netId; local.reported = false; }
        if (member) { local.party = party; local.rootAfterDismissal = false; }
        else if (local.rootAfterDismissal && authority.transform.parent != null) authority.transform.SetParent(null, true);
        EnemyWorldPosition world = authority.GetComponent<EnemyWorldPosition>();
        bool dungeon, interior;
        int bx, bz, ox, oz;
        if (!member && local.reported && authority.PersistentOwnerPlayerNetId == player.netId)
        {
            if (!authority.hasAuthority) return;
            authority.transform.SetParent(null, true);
            local.rootAfterDismissal = true;
            if (world == null || !world.TryCaptureLocalActorContext(out dungeon, out interior, out bx, out bz, out ox, out oz)) return;
            local.reported = false;
            authority.CmdReleasePersistentOwnerAtPose(authority.transform.position, authority.transform.rotation,
                dungeon, interior, bx, bz, ox, oz);
            return;
        }
        local.lsoNetId = member && party.name == "LSO Party" ? authority.netId : 0;
        if (member != local.reported)
        {
            local.reported = member;
            authority.CmdSetPersistentOwner(member);
        }
        if (!member || !authority.hasAuthority || authority.PersistentOwnerPlayerNetId != player.netId || world == null)
        {
            local.checkUntil = 0f;
            local.lastMode = -1;
            return;
        }
        if (!world.TryCaptureLocalActorContext(out dungeon, out interior, out bx, out bz, out ox, out oz)) return;
        int mode = dungeon ? 2 : (interior ? 1 : 0);
        bool moved = party.name == "LSO Party" && CheckEntrance(local, mode, authority.netId);
        if (!moved && mode == local.lastMode && Time.unscaledTime < local.nextContext) return;
        if (moved && !world.TryCaptureLocalActorContext(out dungeon, out interior, out bx, out bz, out ox, out oz)) return;
        local.lastMode = mode; local.nextContext = Time.unscaledTime + 0.1f;
        world.CmdPublishBoundActorContext(dungeon, interior, bx, bz, ox, oz);
    }

    void CaptureLocalFollowers()
    {
        foreach (DaggerfallEnemy enemy in FindObjectsOfType<DaggerfallEnemy>())
            if (FindParty(enemy.transform) != null) Track(enemy.gameObject);
    }

    bool RetainOnShutdown(NetworkIdentity identity)
    {
        if (identity == null) return false;
        LocalActor original;
        Transform party = FindParty(identity.transform, requireLocalOwner: true);
        if (party == null && locals.TryGetValue(identity.gameObject.GetInstanceID(), out original) &&
            original.pen != null && original.go == identity.gameObject && HasMinion(original.go))
        {
            // Restore physical components before taking the snapshot. Registration
            // must wait for the real parent to become active in single player.
            ParkPenwick(original, false, false);
            party = original.party;
        }
        if (party == null) return false;
        var entity = identity.GetComponent<DaggerfallEntityBehaviour>();
        if (entity == null || entity.Entity == null || entity.Entity.CurrentHealth <= 0) return false;
        LocalActor local = Track(identity.gameObject);
        if (!local.restoring)
        {
            local.snapshot = TryCaptureForShutdown(local.go);
            local.party = party;
            local.playerOffset = GameManager.Instance != null && GameManager.Instance.PlayerObject != null
                ? local.go.transform.position - GameManager.Instance.PlayerObject.transform.position : Vector3.zero;
            local.restoring = true;
        }
        // Retention applies only to THIS peer's actual party members.
        // Other peers' replicas follow normal Mirror destruction.
        restorePending = true;
        return true;
    }

    void RetainSessionActors()
    {
        ClearRecruitment();
        if (NetworkClient.ready && PlayerMultiplayer.localPlayer != null &&
            PlayerMultiplayer.localPlayer.isLocalPlayer && loadingOwner == 0)
            SweepLsoFollowers(PlayerMultiplayer.localPlayer);
        CancelLoadCleanup();
        CaptureLocalFollowers();
        // Include inactive networked party members, and host objects whose local spawn
        // message has not arrived yet. Snapshot lists because unspawn removes entries.
        var candidates = new HashSet<NetworkIdentity>(NetworkClient.spawned.Values);
        if (NetworkServer.active)
            foreach (NetworkIdentity identity in NetworkServer.spawned.Values) candidates.Add(identity);
        foreach (NetworkIdentity identity in candidates)
            if (identity != null && RetainOnShutdown(identity))
                global::Mirror.NetworkManager.DetachRetainedObject(identity);
    }

    void MarkRestorePending()
    {
        restorePending = true;
        if (!NetworkClient.active && !NetworkServer.active) FinishLocalRestore();
    }

    void FinishLocalRestore()
    {
        foreach (LocalActor local in new List<LocalActor>(locals.Values))
        {
            if (local.go == null) continue;
            if (local.restoring || FindParty(local.go.transform, requireLocalOwner: true) != null)
            {
                if (local.snapshot == null) local.snapshot = TryCaptureForShutdown(local.go);
                if (!local.restoring)
                {
                    local.party = FindParty(local.go.transform);
                    local.playerOffset = GameManager.Instance != null && GameManager.Instance.PlayerObject != null
                        ? local.go.transform.position - GameManager.Instance.PlayerObject.transform.position : Vector3.zero;
                }
                DynamicEnemyAuthority authority = local.go.GetComponent<DynamicEnemyAuthority>();
                if (authority != null) authority.ResetRetainedActorToLocal();
                EnemyWorldPosition world = local.go.GetComponent<EnemyWorldPosition>();
                if (world != null) world.ResetRetainedActorToLocal();
                SetupDemoEnemy setup = local.go.GetComponent<SetupDemoEnemy>();
                if (setup != null) setup.StopAllCoroutines();
                foreach (Behaviour behaviour in local.go.GetComponents<Behaviour>())
                {
                    if (behaviour is DynamicEnemyAuthority || behaviour is EnemyWorldPosition ||
                        behaviour.GetType().FullName.StartsWith("Mirror.") && !(behaviour is NetworkIdentity))
                    {
                        if (!local.paused.ContainsKey(behaviour)) local.paused.Add(behaviour, behaviour.enabled);
                        behaviour.enabled = false;
                    }
                }
                local.go.transform.SetParent(local.party, true);
                ApplySnapshot(local.go, local.snapshot, false);
                if (GameManager.Instance != null && GameManager.Instance.PlayerObject != null)
                    local.go.transform.position = GameManager.Instance.PlayerObject.transform.position + local.playerOffset;
                DaggerfallEnemy enemy = local.go.GetComponent<DaggerfallEnemy>();
                if (enemy != null && enemy.LoadID == 0)
                {
                    enemy.LoadID = DaggerfallUnity.NextUID;
                    SerializableEnemy serial = local.go.GetComponent<SerializableEnemy>();
                    if (serial != null) SaveLoadManager.RegisterSerializableGameObject(serial);
                }
                if (local.pen != null && !local.pen.released && !local.pen.retired && HasMinion(local.go))
                    TrackReturnedMinion(local);
                else
                    RebindSenses(local.go);
                Debug.Log("[MPCompanionSession] Restored original follower to SP: " + local.go.name);
            }
            local.restoring = local.imported = local.rejected = local.reported = false;
            local.reporter = 0; local.lsoNetId = 0; local.lastMode = -1; local.checkUntil = 0f; local.snapshot = null;
        }
        ResetPenwick();
        serverActors.Clear(); serverImports.Clear(); announcements.Clear(); initializedReplicas.Clear();
        restorePending = false;
    }

    static void ResumePausedComponents(LocalActor local)
    {
        foreach (var item in local.paused)
            if (item.Key != null) item.Key.enabled = item.Value;
        local.paused.Clear();
    }

    static string BehaviourLayout(NetworkIdentity identity)
    {
        // Use Mirror's cached ordering: this is the order used by its serializer.
        var types = new List<string>();
        foreach (NetworkBehaviour behaviour in identity.NetworkBehaviours)
            types.Add(behaviour != null ? behaviour.GetType().FullName : "<missing>");
        return string.Join("|", types.ToArray());
    }

    static Snapshot TryCaptureForShutdown(GameObject go)
    {
        try { return Capture(go); }
        catch (Exception error)
        {
            // Keeping the original object still preserves its live mod/entity state.
            // A failed snapshot must never abort Mirror shutdown or destroy that object.
            Debug.LogWarning("[MPCompanionSession] Retaining live follower without a save snapshot: " + error.Message);
            return null;
        }
    }

    static Snapshot Capture(GameObject go)
    {
        SerializableEnemy serial = go.GetComponent<SerializableEnemy>();
        EnemyData_v1 data = serial != null ? serial.GetSaveData() as EnemyData_v1 : null;
        var behaviour = go.GetComponent<DaggerfallEntityBehaviour>();
        EnemyEntity entity = behaviour != null ? behaviour.Entity as EnemyEntity : null;
        if (data == null || entity == null) throw new InvalidOperationException("Enemy save components are not initialized.");
        return new Snapshot { state = data, mobile = entity.MobileEnemy };
    }

    static void ApplySnapshot(GameObject go, Snapshot snapshot, bool fullRestore)
    {
        if (snapshot == null || snapshot.state == null) return;
        Vector3 position = go.transform.position;
        if (fullRestore)
        {
            go.GetComponent<SetupDemoEnemy>().ApplyEnemySettings((MobileTypes)snapshot.mobile.ID,
                snapshot.mobile.Reactions, snapshot.mobile.Gender, 0, snapshot.state.alliedToPlayer);
            snapshot.state.loadID = go.GetComponent<DaggerfallEnemy>().LoadID;
            go.GetComponent<SerializableEnemy>().RestoreSaveData(snapshot.state);
        }
        var behaviour = go.GetComponent<DaggerfallEntityBehaviour>();
        var entity = behaviour.Entity as EnemyEntity;
        if (entity == null) throw new InvalidOperationException("Unable to initialize imported follower entity.");
        entity.SetMobileEnemy(snapshot.mobile);
        entity.MaxHealth = snapshot.state.startingHealth;
        behaviour.ApplyAuthoritativeHealthCurrentAndMax(snapshot.state.currentHealth, snapshot.state.startingHealth);
        entity.SetFatigue(snapshot.state.currentFatigue, true);
        entity.SetMagicka(snapshot.state.currentMagicka, true);
        if (snapshot.state.team > 0) entity.Team = (MobileTeams)(snapshot.state.team - 1);
        go.name = snapshot.state.gameObjectName;
        go.GetComponent<EnemyMotor>().IsHostile = snapshot.state.isHostile;
        go.transform.position = position;
    }

    const int MaxDecodedStateBytes = 2 * 1024 * 1024;
    static string Encode(Snapshot snapshot)
    {
        fsData data;
        new fsSerializer().TrySerialize(snapshot, out data).AssertSuccessWithoutWarnings();
        byte[] bytes = Encoding.UTF8.GetBytes(fsJsonPrinter.CompressedJson(data));
        if (bytes.Length > MaxDecodedStateBytes)
            throw new InvalidOperationException("Follower save state exceeds the 2 MB limit.");
        using (var output = new MemoryStream())
        {
            using (var compressor = new GZipStream(output, CompressionMode.Compress, true))
                compressor.Write(bytes, 0, bytes.Length);
            string payload = Convert.ToBase64String(output.ToArray());
            if (payload.Length > 32000)
                throw new InvalidOperationException("Compressed follower state exceeds the 32 KB import limit.");
            return payload;
        }
    }
    static Snapshot Decode(string statePayload)
    {
        using (var input = new MemoryStream(Convert.FromBase64String(statePayload)))
        using (var decompressor = new GZipStream(input, CompressionMode.Decompress))
        using (var output = new MemoryStream())
        {
            byte[] buffer = new byte[4096];
            int read;
            while ((read = decompressor.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (output.Length + read > MaxDecodedStateBytes)
                    throw new InvalidOperationException("Follower save state exceeds the 2 MB limit.");
                output.Write(buffer, 0, read);
            }
            Snapshot snapshot = null;
            string jsonText = Encoding.UTF8.GetString(output.ToArray());
            new fsSerializer().TryDeserialize(fsJsonParser.Parse(jsonText), ref snapshot).AssertSuccessWithoutWarnings();
            return snapshot;
        }
    }
    static void RebindSenses(GameObject go)
    {
        // Re-run only the known DFU senses initialization, never mod lifecycle methods.
        EnemySenses senses = go.GetComponent<EnemySenses>();
        if (senses == null) return;
        senses.StopAllCoroutines();
        senses.Target = null;
        MethodInfo start = typeof(EnemySenses).GetMethod("Start", BindingFlags.Instance | BindingFlags.NonPublic);
        if (start == null) return;
        var blocked = senses.BlockedByIllusionEffectHandler;
        var see = senses.CanSeeTargetHandler;
        var hear = senses.CanHearTargetHandler;
        var detect = senses.CanDetectOtherwiseHandler;
        float fieldOfView = senses.FieldOfView;
        try { start.Invoke(senses, null); }
        finally
        {
            if (blocked != null) senses.BlockedByIllusionEffectHandler = blocked;
            if (see != null) senses.CanSeeTargetHandler = see;
            if (hear != null) senses.CanHearTargetHandler = hear;
            if (detect != null) senses.CanDetectOtherwiseHandler = detect;
            senses.FieldOfView = fieldOfView;
        }
    }
}
