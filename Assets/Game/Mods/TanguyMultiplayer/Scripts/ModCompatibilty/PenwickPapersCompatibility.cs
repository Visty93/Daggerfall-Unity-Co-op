// DFU Co-op: optional Penwick 1.0.0 multiplayer adapter.
// Only accepted dirt and spell Blind statuses are forwarded to enemy replicas.
// Dirt gameplay is applied by the actual enemy simulator. TEST2: actual target peer evaluates native hearing.
using System;
using DaggerfallWorkshop.Game.Items;
using DaggerfallConnect.FallExe;
using System.Collections;
using DaggerfallConnect.Arena2;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using Mirror;
using DaggerfallConnect;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.Entity;
using DaggerfallWorkshop.Game.MagicAndEffects;
using DaggerfallWorkshop.Game.Serialization;
using DaggerfallWorkshop.Game.Utility;
using DaggerfallWorkshop.Utility;

[DefaultExecutionOrder(-9500)]
public sealed class PenwickPapersCompatibility : MonoBehaviour
{
    static PenwickPapersCompatibility instance;
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Install()
    {
        if (instance != null) return;
        var go = new GameObject("Penwick Papers compatibility");
        DontDestroyOnLoad(go);
        instance = go.AddComponent<PenwickPapersCompatibility>();
    }

    void Awake()
    {
        global::Mirror.NetworkManager.ClientExtensionsReady += ClientReady;
        global::Mirror.NetworkManager.ServerExtensionsReady += ServerReady;
        global::Mirror.NetworkManager.ClientSpawnApplied += Observe;
        global::Mirror.NetworkManager.SessionStopping += StopTricksSession;
        global::Mirror.NetworkManager.SessionStopped += StopTricksSession;
        SaveLoadManager.OnStartLoad += ResetLocalFields;
        DynamicEnemyAuthority.LocalActorUpdate += ActorTick;
        if (NetworkClient.active) ClientReady();
        if (NetworkServer.active) ServerReady();
    }

    void OnDestroy()
    {
        global::Mirror.NetworkManager.ClientExtensionsReady -= ClientReady;
        global::Mirror.NetworkManager.ServerExtensionsReady -= ServerReady;
        global::Mirror.NetworkManager.ClientSpawnApplied -= Observe;
        global::Mirror.NetworkManager.SessionStopping -= StopTricksSession;
        global::Mirror.NetworkManager.SessionStopped -= StopTricksSession;
        SaveLoadManager.OnStartLoad -= ResetLocalFields;
        DynamicEnemyAuthority.LocalActorUpdate -= ActorTick;
        StopTricksSession();
        if (instance == this) instance = null;
    }

    void ClientReady()
    {
        NetworkClient.RegisterHandler<Scoured>(ApplyScour);
        NetworkClient.RegisterHandler<TrapFocus>(RememberFocus);
        NetworkClient.RegisterHandler<FieldState>(ReceiveField);
        NetworkClient.RegisterHandler<FieldAction>(ReceiveAction);
        NetworkClient.RegisterHandler<DirtHit>(ReceiveHit);
        NetworkClient.RegisterHandler<DirtHearingProbe>(ReceiveDirtHearingProbe);
        NetworkClient.RegisterHandler<DirtHearingReply>(ReceiveDirtHearingReply);
        NetworkClient.RegisterHandler<DirtSight>(ReceiveSight);
        NetworkClient.RegisterHandler<SpellBlind>(ReceiveSpellBlind);
        NetworkClient.RegisterHandler<BootReaction>(ReceiveBoot);
        NetworkClient.RegisterHandler<Pebble>(ReceivePebble);
    }

    void ServerReady()
    {
        NetworkServer.RegisterHandler<Scoured>((c,m) => ServerScour(c as NetworkConnectionToClient,m));
        NetworkServer.RegisterHandler<TrapFocus>((c,m) => { if (c is NetworkConnectionToClient peer) RelayFocus(peer,m); });
        NetworkServer.RegisterHandler<FieldState>((c,m) => ServerField(c as NetworkConnectionToClient,m));
        NetworkServer.RegisterHandler<FieldAction>((c,m) => ServerAction(c as NetworkConnectionToClient,m));
        NetworkServer.RegisterHandler<DirtHit>((c, hit) => RouteHit(c as NetworkConnectionToClient, hit, false));
        NetworkServer.RegisterHandler<DirtHearingProbe>((c, m) => RouteDirtHearingProbe(c as NetworkConnectionToClient, m, false));
        NetworkServer.RegisterHandler<DirtHearingReply>((c, m) => RouteDirtHearingReply(c as NetworkConnectionToClient, m));
        NetworkServer.RegisterHandler<DirtSight>((c, msg) => RouteSight(c as NetworkConnectionToClient, msg, false));
        NetworkServer.RegisterHandler<SpellBlind>((c, msg) => RelaySpellBlind(c as NetworkConnectionToClient, msg));
        NetworkServer.RegisterHandler<BootReaction>((c, msg) => RelayBoot(c as NetworkConnectionToClient, msg));
        NetworkServer.RegisterHandler<Pebble>((c, msg) => RelayPebble(c as NetworkConnectionToClient, msg));
    }

    internal static void MarkerAdded(Transform child)
    {
        if (instance != null && child.name == LootContainerTypes.RandomTreasure.ToString()) instance.FindNewTrap(child);
    }

    internal static void ReportDiversion(Transform child)
    {
        if (instance != null) instance.ObserveDiversion(child);
    }

    void ObserveDiversion(Transform child)
    {
        if (!running || GameManager.IsGamePaused || makeTarget == null || diversion == null ||
            !(diversionSetting?.GetValue(null) is bool on && on)) return;
        // Other Penwick effects also use Utility.CreateTarget. Fail closed if
        // the runtime stripped the calling method from the managed stack.
        var stack = new System.Diagnostics.StackTrace(false);
        for (int i = 0; i < stack.FrameCount; ++i)
        {
            var method = stack.GetFrame(i)?.GetMethod();
            if (method?.Name == "AttemptDiversion" && method.DeclaringType?.FullName == "ThePenwickPapers.DirtyTricks")
            {
                pebble = child;
                break;
            }
        }
    }

    // One id is an enemy. Source 0 denotes the sending player's local character.
    #region Penwick field objects
    // Owner-scoped identities. Replicas never enter the companion import path.
    public struct FieldState : NetworkMessage
    {
        public uint owner, serial;
        public string area;
        public bool trap, visible, remove, burst;
        public int kind, skill, level, archive, record;
        public byte pose;
        public float radius;
        public Vector3 offset;
        // Decoys use DF coordinates outdoors and the loaded layout indoors.
        public int decoyX, decoyZ;
        public Vector3 layoutPoint;
        public float yaw;
    }
    public struct FieldAction : NetworkMessage
    {
        public uint owner, serial, target, ticket;
        public byte action;
    }
    const byte Contact = 1, Permit = 2, Miss = 3, Fired = 4, Lure = 5, Broken = 6;
    static ulong FieldKey(uint owner, uint serial) { return ((ulong)owner << 32) | serial; }
    sealed class FieldCopy
    {
        public FieldState state;
        public GameObject go;
        public DaggerfallLoot original;
        public DaggerfallEntityBehaviour decoy;
        public DaggerfallMobileUnit mobile;
        public object spell;
        public float sendAt, expires;
        public bool anchored;
        public int anchorX, anchorZ;
        public Vector3 anchorPosition, fromPosition, toPosition;
        public float blendStart, blendEnd, fromYaw;
        public bool mine, armed, played, sampled;
        public int originalId;
        public float nextCheck;
        public uint lastTicket;
        public readonly HashSet<uint> inside = new HashSet<uint>();
        public readonly Dictionary<uint,float> redirected = new Dictionary<uint,float>();
    }
    sealed class Lease
    {
        public FieldState state;
        public float expires, deadline;
        public uint ticket, target;
        public NetworkConnectionToClient resolver;
    }
    readonly Dictionary<ulong,FieldCopy> fieldCopies = new Dictionary<ulong,FieldCopy>();
    readonly Dictionary<ulong,float> spent = new Dictionary<ulong,float>();
    readonly Dictionary<ulong,Lease> leases = new Dictionary<ulong,Lease>();
    readonly List<ulong> localKeys = new List<ulong>(), serverKeys = new List<ulong>();
    readonly Dictionary<int,FieldCopy> originals = new Dictionary<int,FieldCopy>();
    readonly HashSet<uint> overlap = new HashSet<uint>();
    uint fieldSerial, ticketSerial;
    float nextTrapDiscovery, nextAreaService;
    EntityEffectManager playerEffects;
    Type decoyType, trapType, detector;
    MethodInfo makeDecoy, triggerTrap, trapAnimation, hasIngredients, setTrigger;
    FieldInfo decoyBody, strength, modifierArray;
    readonly Dictionary<int,object> recipes = new Dictionary<int,object>();
    string trapPrefix;
    bool fieldsReady;

    // The selected player candidate can differ from the actual combat target.
    // Publish only combat focus, including a clear when the enemy switches away.
    public struct TrapFocus : NetworkMessage
    {
        public uint enemy, player;
    }

    sealed class FocusSample
    {
        public NetworkIdentity actor;
        public uint player;
        public float until;
    }

    readonly Dictionary<uint,FocusSample> trapFocus = new Dictionary<uint,FocusSample>();
    FieldInfo penInstance, consumedInput, trapBusy, trapsEnabled;
    MethodInfo attemptTrap, trapNeighbors;
    MonoBehaviour deferredTrap;
    float nextFocusSweep;

    void BindTrapInput(Assembly assembly)
    {
        var entry = assembly.GetType("ThePenwickPapers.ThePenwickPapersMod");
        penInstance = entry?.GetField("Instance", Static);
        consumedInput = entry?.GetField("swallowActions", Hidden);
        trapBusy = trapType?.GetField("layingTrap", Static);
        trapsEnabled = assembly.GetType("ThePenwickPapers.Settings")?.GetField("EnableTrapping", Static);
        attemptTrap = trapType?.GetMethod("AttemptLayTrap", Static, null, new[]{typeof(RaycastHit)}, null);
        trapNeighbors = assembly.GetType("ThePenwickPapers.Utility")?.GetMethod("GetNearbyEntities",
            Static, null, new[]{typeof(float)}, null);
        if (penInstance == null || consumedInput?.FieldType != typeof(bool) || trapBusy?.FieldType != typeof(bool) ||
            trapsEnabled?.FieldType != typeof(bool) || trapNeighbors == null || TargetSlot == null ||
            attemptTrap?.ReturnType != typeof(bool))
        {
            attemptTrap = null;
            Debug.LogWarning("[MPPenwick] Native trap activation unavailable");
        }
    }

    static uint CombatPlayer(EnemySenses senses)
    {
        var body = senses.Target;
        if (body == null) return 0;
        var peer = body.GetComponentInParent<PlayerMultiplayer>();
        return peer != null ? peer.netId : 0;
    }

    void PublishTrapFocus(Watch w)
    {
        if (!fieldsReady || attemptTrap == null || w.senses == null || Time.unscaledTime < w.pollFocus) return;
        w.pollFocus = Time.unscaledTime + .12f;
        if (!Simulates(w.id))
        {
            w.lastFocus = 0;
            return;
        }
        trapFocus.Remove(w.id.netId);
        uint player = CombatPlayer(w.senses);
        if (player == w.lastFocus && (player == 0 || Time.unscaledTime < w.repeatFocus)) return;
        w.lastFocus = player;
        w.repeatFocus = Time.unscaledTime + .75f;
        var msg = new TrapFocus { enemy = w.id.netId, player = player };
        if (NetworkServer.active) RelayFocus(null,msg);
        else if (NetworkClient.ready) NetworkClient.Send(msg);
    }

    void RelayFocus(NetworkConnectionToClient sender, TrapFocus msg)
    {
        if (!NetworkServer.spawned.TryGetValue(msg.enemy,out var actor) || actor == null ||
            actor.GetComponent<DynamicEnemyAuthority>() == null) return;
        if (sender == null ? !Simulates(actor) : !sender.isReady || sender.identity == null ||
            actor.connectionToClient != sender) return;
        if (msg.player != 0 && (!NetworkServer.spawned.TryGetValue(msg.player,out var player) ||
            player == null || player.GetComponent<PlayerMultiplayer>() == null)) return;
        if (NetworkClient.ready) RememberFocus(msg);
        foreach (var peer in actor.observers.Values)
            if (peer != null && peer.isReady && peer != NetworkServer.localConnection && peer != sender)
                peer.Send(msg);
    }

    void RememberFocus(TrapFocus msg)
    {
        if (!NetworkClient.spawned.TryGetValue(msg.enemy,out var id) || id == null) return;
        if (Simulates(id)) { trapFocus.Remove(msg.enemy); return; }
        if (!trapFocus.TryGetValue(msg.enemy,out var sample))
            trapFocus[msg.enemy] = sample = new FocusSample();
        sample.actor = id;
        sample.player = msg.player;
        sample.until = Time.unscaledTime + 2f;
    }

    void OnDisable() { ReleaseTrapInput(); }

    void ReleaseTrapInput()
    {
        if (ReferenceEquals(deferredTrap,null)) return;
        deferredTrap = null;
        trapBusy.SetValue(null,false);
    }

    // Let Penwick handle bindings, alternate mouse modes, picking and input
    // consumption. Defer only a new trap attempt until the end of Update.
    void PrepareTrapInput()
    {
        ReleaseTrapInput();
        if (!running || !fieldsReady || attemptTrap == null || !NetworkClient.ready || GameManager.IsGamePaused ||
            PlayerMultiplayer.localPlayer == null || SaveLoadManager.Instance == null ||
            SaveLoadManager.Instance.LoadInProgress) return;
        if (Time.unscaledTime >= nextFocusSweep)
        {
            nextFocusSweep = Time.unscaledTime + 5f;
            foreach (var key in new List<uint>(trapFocus.Keys))
                if (trapFocus[key].actor == null || trapFocus[key].until < Time.unscaledTime) trapFocus.Remove(key);
        }
        var gm = GameManager.Instance;
        if (gm == null || gm.PlayerMotor == null || !gm.PlayerMotor.IsCrouching ||
            !(bool)trapsEnabled.GetValue(null) || (bool)trapBusy.GetValue(null)) return;
        var mod = penInstance.GetValue(null) as MonoBehaviour;
        if (mod == null || !mod.isActiveAndEnabled || (bool)consumedInput.GetValue(mod)) return;
        trapBusy.SetValue(null,true);
        deferredTrap = mod;
    }

    void FinishTrapInput()
    {
        var mod = deferredTrap;
        ReleaseTrapInput();
        if (mod == null || !NetworkClient.ready || GameManager.IsGamePaused ||
            !(bool)consumedInput.GetValue(mod) || !(bool)trapsEnabled.GetValue(null)) return;
        var gm = GameManager.Instance;
        var local = PlayerMultiplayer.localPlayer;
        if (local == null || gm == null || gm.PlayerActivate.CurrentMode != PlayerActivateModes.Steal ||
            gm.MainCamera == null || !gm.PlayerMotor.IsCrouching) return;
        // Reacquire the clicked surface without disabling the player controller.
        var view = gm.MainCamera.transform;
        RaycastHit chosen = default(RaycastHit);
        foreach (var hit in Physics.RaycastAll(view.position,view.forward,gm.MainCamera.farClipPlane,Physics.AllLayers))
        {
            if (hit.collider == gm.PlayerController) continue;
            if (chosen.collider == null || hit.distance < chosen.distance) chosen = hit;
        }
        if (chosen.collider == null) return;
        Debug.Log($"[MPPenwickTrap] Activation local={local.netId} hit={chosen.collider.name}");
        var restore = new List<SavedTarget>();
        try
        {
            var actors = trapNeighbors.Invoke(null,new object[]{ Type.Missing }) as List<DaggerfallEntityBehaviour>;
            if (actors == null) return;
            foreach (var actor in actors)
            {
                if (actor == null) continue;
                var id = actor.GetComponent<NetworkIdentity>();
                var senses = actor.GetComponent<EnemySenses>();
                if (id == null || id.netId == 0 || senses == null ||
                    actor.GetComponent<DynamicEnemyAuthority>() == null) continue;
                bool own = Simulates(id);
                uint focus = own ? CombatPlayer(senses) : 0;
                bool fresh = own;
                if (!own && trapFocus.TryGetValue(id.netId,out var sample) &&
                    sample.actor == id && sample.until >= Time.unscaledTime)
                {
                    focus = sample.player;
                    fresh = true;
                }
                var prior = senses.Target;
                bool threat = focus == local.netId && EnemyWorldPosition.CanInteract(actor.gameObject,gm.PlayerObject);
                var mappedTarget = threat ? gm.PlayerEntityBehaviour :
                    (prior == gm.PlayerEntityBehaviour ? null : prior);
                Debug.Log($"[MPPenwickTrap] local={local.netId} enemy={id.netId} simulator={own} " +
                    $"focus={focus} fresh={fresh} localBody={prior == gm.PlayerEntityBehaviour} mapped={threat}");
                if (prior == mappedTarget) continue;
                restore.Add(new SavedTarget { senses = senses, body = prior });
                TargetSlot.SetValue(senses,mappedTarget);
            }
            attemptTrap.Invoke(null,new object[]{chosen});
        }
        finally
        {
            foreach (var old in restore)
                if (old.senses != null) TargetSlot.SetValue(old.senses,old.body);
        }
    }

    void BindFields(Assembly asm)
    {
        decoyType = asm.GetType("ThePenwickPapers.IllusoryDecoy");
        decoyBody = decoyType?.GetField("decoy", Hidden);
        strength = decoyType?.GetField("magnitude", Hidden);
        makeDecoy = decoyType?.GetMethod("CreateDecoy", Hidden);
        trapType = asm.GetType("ThePenwickPapers.Trapping");
        detector = trapType?.GetNestedType("TrapTriggerDetection", BindingFlags.NonPublic | BindingFlags.Public);
        triggerTrap = trapType?.GetMethod("TriggerTrap", Static);
        trapAnimation = trapType?.GetMethod("ShowTriggerAnimation", Static);
        hasIngredients = trapType?.GetMethod("HasIngredients", Static);
        setTrigger = trapType?.GetMethod("SetTrigger", Static);
        trapPrefix = trapType?.GetField("trapObjectNamePrefix", Static)?.GetValue(null) as string;
        modifierArray = typeof(DaggerfallSkills).GetField("mods", Hidden);
        recipes.Clear();
        var rows = trapType?.GetField("trapTypes", Static)?.GetValue(null) as IList;
        if (rows != null && detector != null && triggerTrap != null && hasIngredients != null &&
            setTrigger != null && trapAnimation != null && modifierArray != null && !string.IsNullOrEmpty(trapPrefix))
            foreach (var row in rows)
            {
                var idx = row.GetType().GetField("Index")?.GetValue(row);
                if (idx is int slot && slot > 0) recipes[slot] = row;
            }
        BindTrapInput(asm);
        fieldsReady = true;
        Debug.Log($"[MPPenwick] Decoy={makeDecoy != null} trap recipes={recipes.Count}");
    }

    // Keep the shared loot identity and contents. Penwick decides which
    // body is eligible and produces the replacement before yielding.
    public struct Scoured : NetworkMessage
    {
        public uint id;
        public int version;
        public string area;
        public Vector3 point;
    }

    static T CorpseStore<T>(string name) where T : class
    {
        return typeof(LootCatcher).GetField(name,Static)?.GetValue(null) as T;
    }

    static void SkeletonArt(out int archive, out int record)
    {
        EnemyBasics.ReverseCorpseTexture(EnemyBasics.Enemies[(int)MobileTypes.SkeletalWarrior].CorpseTexture,
            out archive,out record);
    }

    void TrackScour(object effect)
    {
        var selection = effect.GetType().GetField("chosenVessel",Hidden);
        var source = selection?.GetValue(effect) as DaggerfallLoot;
        if (source == null) return;
        var link = source.GetComponent<LootMultiplayer>();
        if (link == null || !LootCatcher.IsCorpseLootId(link.lootId)) return;
        string area = LootCatcher.CurrentCorpseArea(out Transform root);
        if (root == null || string.IsNullOrEmpty(area)) return;
        SkeletonArt(out int archive,out int record);
        // Match the native hidden maker by its explicit corpse reference.
        // Never pick a replacement by nearest corpse alone.
        var parent = GameObjectHelper.GetBestParent() ?? root;
        foreach (var maker in parent.GetComponentsInChildren<DaggerfallEntityBehaviour>(true))
        {
            if (maker == null || maker.gameObject.activeSelf || maker.name != "Penwick Target" ||
                !(maker.Entity is EnemyEntity foe) || foe.MobileEnemy.ID != (int)MobileTypes.SkeletalWarrior ||
                (maker.transform.position - source.transform.position).sqrMagnitude > 9f) continue;
            var shell = maker.CorpseLootContainer;
            if (shell == null || shell == source || shell.gameObject.activeSelf ||
                shell.TextureArchive != archive || shell.TextureRecord != record ||
                shell.GetComponent<LootMultiplayer>()?.lootId > 0) continue;
            // Redirect the mod's delayed destruction to a disposable marker.
            // Transfer the same item instances back before any network round trip.
            var discard = ScratchMarker(source.transform.position);
            selection.SetValue(effect,discard);
            source.Items.TransferAll(shell.Items);
            foreach (var c in shell.GetComponentsInChildren<Collider>(true)) c.enabled = false;
            foreach (var r in shell.GetComponentsInChildren<Renderer>(true)) r.enabled = false;
            StartCoroutine(DiscardScourShell(shell,maker));
            var msg = new Scoured { id=link.lootId, version=link.lootVersion, area=area, point=source.transform.position };
            Debug.Log($"[MPScour] Requested corpse={msg.id} version={msg.version}");
            if (NetworkServer.active) ServerScour(NetworkServer.localConnection,msg);
            else NetworkClient.Send(msg);
            return;
        }
        Debug.LogWarning($"[MPScour] Unmatched native marker for corpse={link.lootId}");
    }

    IEnumerator DiscardScourShell(DaggerfallLoot shell, DaggerfallEntityBehaviour maker)
    {
        float limit = Time.time + 4f;
        while (shell != null && !shell.gameObject.activeSelf && Time.time < limit) yield return null;
        if (shell != null) Destroy(shell.gameObject);
        if (maker != null) Destroy(maker.gameObject);
    }

    void ServerScour(NetworkConnectionToClient sender, Scoured msg)
    {
        try
        {
            if (sender == null || !sender.isReady || sender.identity == null ||
                !LootCatcher.IsCorpseLootId(msg.id) || string.IsNullOrEmpty(msg.area) || AreaOf(sender) != msg.area) return;
            var versions = CorpseStore<Dictionary<uint,int>>("serverLootVersionById");
            var ledgers = CorpseStore<IDictionary>("corpseLedgers");
            if (ledgers == null || versions == null || !versions.TryGetValue(msg.id,out int version) ||
                version != msg.version || CorpseStore<IDictionary>("lootEdits").Contains(msg.id) ||
                CorpseStore<HashSet<uint>>("retiredCorpseIds").Contains(msg.id))
            {
                Debug.LogWarning($"[MPScour] Busy, changed or missing corpse={msg.id}");
                return;
            }
            foreach (object bucket in ledgers.Values)
            {
                var entries = bucket.GetType().GetField("corpses")?.GetValue(bucket) as List<LootCatcher.CorpseAppearance>;
                if (entries == null) continue;
                int index = entries.FindIndex(row => row.id == msg.id);
                if (index < 0) continue;
                var rowData = entries[index];
                if (rowData.area != msg.area) return;
                if (msg.area == "E")
                {
                    var p = sender.identity.GetComponent<PositionMultiplayer>();
                    double x = (rowData.worldX-p.x)/40.0, z = (rowData.worldZ-p.z)/40.0;
                    if (!(x*x+z*z <= 64)) return;
                }
                else if (!((msg.point-sender.identity.transform.position).sqrMagnitude <= 64f)) return;
                // Ask the installed effect to validate the server's original corpse metadata.
                var scour = decoyType?.Assembly.GetType("ThePenwickPapers.Scour");
                var check = scour?.GetMethod("CanScour",Hidden);
                if (check != null)
                {
                    var test = ScratchMarker(Vector3.zero);
                    try
                    {
                        test.entityName = rowData.entityName;
                        test.isEnemyClass = rowData.isEnemyClass;
                        if (!(bool)check.Invoke(Activator.CreateInstance(scour),new object[]{test})) return;
                    }
                    finally { Destroy(test.gameObject); }
                }
                SkeletonArt(out rowData.archive,out rowData.record);
                rowData.entityName = TextManager.Instance.GetLocalizedEnemyName((int)MobileTypes.SkeletalWarrior);
                rowData.isEnemyClass = false;
                entries[index] = rowData;
                ApplyScour(msg);
                foreach (var peer in NetworkServer.connections.Values)
                    if (peer != null && peer.isReady && peer != NetworkServer.localConnection && peer.identity != null &&
                        AreaOf(peer) == msg.area) peer.Send(msg);
                return;
            }
            Debug.LogWarning($"[MPScour] Missing ledger entry corpse={msg.id}");
        }
        catch (Exception ex) { Debug.LogWarning("[MPScour] Server " + ex); }
    }

    void ApplyScour(Scoured msg)
    {
        try
        {
            var loot = typeof(LootCatcher).GetMethod("FindLocalLootById",Static)?.Invoke(null,new object[]{msg.id}) as DaggerfallLoot;
            if (loot == null || loot.ContainerType != LootContainerTypes.CorpseMarker) return;
            SkeletonArt(out int archive,out int record);
            loot.TextureArchive = archive;
            loot.TextureRecord = record;
            loot.entityName = TextManager.Instance.GetLocalizedEnemyName((int)MobileTypes.SkeletalWarrior);
            loot.isEnemyClass = false;
            var image = loot.GetComponent<Billboard>();
            if (image != null) image.SetMaterial(archive,record);
            Debug.Log($"[MPScour] Applied corpse={msg.id} billboard={image != null}");
        }
        catch (Exception ex) { Debug.LogWarning("[MPScour] Apply " + ex); }
    }

    // These are effect-owned actors. Never let the prefab's normal Mirror
    // observer culling suspend the local billboard of an unspawned actor.
    void PrepareIllusion(FieldCopy copy)
    {
        var go = copy.go;
        var id = go.GetComponent<NetworkIdentity>();
        if (id != null && id.netId != 0) return;
        var authority = go.GetComponent<DynamicEnemyAuthority>();
        if (authority != null) authority.enabled = false;
        var world = go.GetComponent<EnemyWorldPosition>();
        if (world != null) world.enabled = false;
        var guard = go.GetComponent<NetworkEnemyRootGuard>();
        if (guard != null) guard.enabled = false;
        copy.mobile = go.GetComponentInChildren<DaggerfallMobileUnit>(true);
        foreach (var sound in go.GetComponentsInChildren<EnemySounds>(true))
            sound.PresentationSuspended = false;
        foreach (var audio in go.GetComponentsInChildren<AudioSource>(true)) audio.enabled = true;
        RestoreIllusionView(copy);
    }

    static void RestoreIllusionView(FieldCopy copy)
    {
        var unit = copy.mobile;
        if (unit == null) return;
        if (!unit.gameObject.activeSelf && unit.gameObject != copy.go) unit.gameObject.SetActive(true);
        if (!unit.enabled) unit.enabled = true;
        unit.SetNetworkPresentationSuspended(false,true);
        var mesh = unit.GetComponent<MeshRenderer>();
        if (mesh != null && !mesh.enabled) mesh.enabled = true;
    }

    static MobileStates DecoyPose(MobileStates state)
    {
        switch (state)
        {
            case MobileStates.Move:
            case MobileStates.PrimaryAttack:
            case MobileStates.Hurt:
                return state;
            default: return MobileStates.Idle;
        }
    }

    void WatchFieldSpell(LiveEffectBundle live)
    {
        try { WatchFieldSpellCore(live); }
        catch (Exception ex) { Debug.LogWarning("[MPPenwick] WatchFieldSpell failed " + (ex.InnerException ?? ex)); }
    }

    void WatchFieldSpellCore(LiveEffectBundle live)
    {
        var local = PlayerMultiplayer.localPlayer;
        if (!NetworkClient.ready || local == null || live == null || live.liveEffects == null ||
            live.caster != GameManager.Instance.PlayerEntityBehaviour) return;
        foreach (var effect in live.liveEffects)
        {
            if (effect == null) continue;
            if (effect.GetType().FullName == "ThePenwickPapers.Scour")
            {
                TrackScour(effect);
                continue;
            }
            if (effect.GetType() != decoyType || makeDecoy == null || strength == null) continue;
            var body = decoyBody?.GetValue(effect) as DaggerfallEntityBehaviour;
            if (body == null || !(body.Entity is EnemyEntity enemy)) continue;
            var state = NewField(local.netId, false, enemy.MobileEnemy.ID);
            state.skill = (int)strength.GetValue(effect);
            var copy = new FieldCopy { mine = true, state = state, decoy = body, go = body.gameObject, spell = effect };
            PrepareIllusion(copy);
            fieldCopies[FieldKey(state.owner,state.serial)] = copy;
            Debug.Log($"[MPPenwick] Decoy cast id={state.serial} type={state.kind}");
        }
    }

    FieldState NewField(uint owner, bool trap, int kind)
    {
        return new FieldState { owner = owner, serial = ++fieldSerial, trap = trap, kind = kind,
            area = LootCatcher.CurrentCorpseArea(out Transform root) };
    }

    void DiscoverTrap(Component native)
    {
        try { DiscoverTrapCore(native); }
        catch (Exception ex) { Debug.LogWarning("[MPPenwick] DiscoverTrap failed " + (ex.InnerException ?? ex)); }
    }

    void DiscoverTrapCore(Component native)
    {
        if (native == null || native.GetType() != detector || !NetworkClient.ready) return;
        var marker = native.GetComponent<DaggerfallLoot>();
        var local = PlayerMultiplayer.localPlayer;
        if (local == null || marker == null || !marker.playerOwned || !marker.customDrop ||
            marker.entityName == null || !marker.entityName.StartsWith(trapPrefix, StringComparison.Ordinal) ||
            !recipes.TryGetValue(marker.stockedDate,out var recipe)) return;
        if (originals.TryGetValue(marker.GetInstanceID(), out var existing))
        {
            if (existing.original == marker) Destroy(native);
            return;
        }
        if (!(bool)hasIngredients.Invoke(null,new object[]{recipe,marker.Items})) return;
        var state = NewField(local.netId,true,marker.stockedDate);
        if (string.IsNullOrEmpty(state.area)) return;
        var copy = new FieldCopy { mine = true, originalId = marker.GetInstanceID(), original = marker, state = state, go = marker.gameObject };
        fieldCopies.Add(FieldKey(state.owner,state.serial),copy);
        originals[marker.GetInstanceID()] = copy;
        // A disabled Unity behaviour can still receive trigger callbacks.
        // Leave the actual loot, its contents and its save ID untouched.
        Destroy(native);
        Debug.Log($"[MPPenwick] Armed trap id={state.serial} recipe={state.kind}");
    }

    void FindNewTrap(Transform child)
    {
        if (recipes.Count == 0 || !NetworkClient.ready || child.GetComponent<DaggerfallLoot>() == null) return;
        StartCoroutine(CheckNewMarker(child, trickGeneration));
    }

    IEnumerator CheckNewMarker(Transform child, uint generation)
    {
        yield return new WaitForEndOfFrame();
        if (child != null && generation == trickGeneration && detector != null)
            DiscoverTrap(child.GetComponent(detector));
    }

    void SendField(FieldState m)
    {
        if (NetworkServer.active) ServerField(NetworkServer.localConnection,m);
        else if (NetworkClient.ready) NetworkClient.Send(m);
    }

    void SendAction(FieldAction m)
    {
        if (NetworkServer.active) ServerAction(NetworkServer.localConnection,m);
        else if (NetworkClient.ready) NetworkClient.Send(m);
    }

    void BroadcastField(FieldState m)
    {
        foreach (var peer in NetworkServer.connections.Values)
        {
            if (peer == null || !peer.isReady || peer.identity == null ||
                (peer.identity.netId == m.owner && !m.burst)) continue;
            if (!m.remove && (!NetworkServer.spawned.TryGetValue(m.owner,out var caster) ||
                !caster.observers.ContainsKey(peer.connectionId))) continue;
            if (!m.remove && AreaOf(peer) != m.area) continue;
            if (peer == NetworkServer.localConnection) ReceiveField(m);
            else peer.Send(m);
        }
    }

    void ServerField(NetworkConnectionToClient sender, FieldState m)
    {
        if (sender == null || sender.identity == null || sender.identity.netId != m.owner ||
            !sender.isReady || m.serial == 0 || m.burst) return;
        ulong key = FieldKey(m.owner,m.serial);
        if (spent.ContainsKey(key)) return;
        leases.TryGetValue(key,out var lease);
        if (m.remove)
        {
            if (lease == null) return;
            leases.Remove(key);
            var old = lease.state; old.remove = true;
            BroadcastField(old);
            return;
        }
        if (string.IsNullOrEmpty(m.area) || m.area != AreaOf(sender) || !(m.offset.sqrMagnitude < 225f*225f) ||
            !(m.yaw >= 0 && m.yaw <= 360) || m.skill < -100 || m.skill > 300 || m.level < 0 || m.level > 200 ||
            (m.trap ? m.kind < 1 || m.kind > 11 || m.skill < 0 || m.skill > 150 || m.level > 50 : !Enum.IsDefined(typeof(MobileTypes),(MobileTypes)m.kind) ||
            m.kind < 0 || m.kind >= EnemyBasics.Enemies.Length || m.skill < 1 || m.skill > 100)) return;
        if (!m.trap && !ValidDecoyPoint(m,sender.identity)) return;
        if (m.trap && (m.archive != 216 || m.record != 38 || !(m.radius >= .15f && m.radius <= .7f))) return;
        if (lease == null)
        {
            if (m.trap && m.offset.sqrMagnitude > 150f*150f) return;
            int count = 0;
            foreach (var entry in leases.Values) if (entry.state.owner == m.owner) ++count;
            if (count >= 64) return;
            leases.Add(key,lease = new Lease());
        }
        else if (lease.state.kind != m.kind || lease.state.trap != m.trap || lease.state.area != m.area) return;
        lease.state = m;
        lease.expires = Time.unscaledTime + 5f;
        BroadcastField(m);
    }

    static void DeliverAction(NetworkConnectionToClient peer, FieldAction m)
    {
        if (peer == null || !peer.isReady) return;
        if (peer == NetworkServer.localConnection) instance?.ReceiveAction(m);
        else peer.Send(m);
    }

    void ServerAction(NetworkConnectionToClient sender, FieldAction m)
    {
        ulong key = FieldKey(m.owner,m.serial);
        if (sender == null || sender.identity == null || !sender.isReady ||
            !leases.TryGetValue(key,out var record) || !NetworkServer.spawned.TryGetValue(m.owner,out var owner) ||
            owner == null || record.expires < Time.unscaledTime) return;
        var state = record.state;
        if (state.trap && (m.action == Fired || m.action == Miss))
        {
            if (record.resolver != sender || m.ticket == 0 || m.ticket != record.ticket || record.target != m.target) return;
            record.resolver = null;
            if (m.action == Fired)
            {
                leases.Remove(key);
                spent[key] = Time.unscaledTime + 15f;
                state.remove = state.burst = true;
                BroadcastField(state);
            }
            return;
        }
        if (AreaOf(sender) != state.area || owner.connectionToClient == null ||
            AreaOf(owner.connectionToClient) != state.area) return;
        Vector3 point;
        if (state.trap) point = owner.transform.position + state.offset;
        else if (NetworkClient.ready && LootCatcher.CurrentCorpseArea(out Transform layout) == state.area && layout != null)
            point = DecoyPoint(state,layout);
        else
        {
            // A headless server may have no corresponding loaded layout.
            // Map the absolute DF point into the server's player frame.
            Vector3 delta = state.offset;
            if (state.area == "E")
            {
                var gps = owner.GetComponent<PositionMultiplayer>();
                if (gps == null) return;
                delta.x = (float)((state.decoyX - (double)gps.x) / 40.0);
                delta.z = (float)((state.decoyZ - (double)gps.z) / 40.0);
            }
            point = owner.transform.position + delta;
        }
        if (!state.trap && m.action == Broken)
        {
            if ((sender.identity.transform.position - point).sqrMagnitude <= 80f*80f)
                DeliverAction(owner.connectionToClient,m);
            return;
        }
        if (!NetworkServer.spawned.TryGetValue(m.target,out var target) || target == null) return;
        bool player = target.GetComponent<PlayerMultiplayer>() != null;
        if (!player && (target.GetComponent<DynamicEnemyAuthority>() == null || !InArea(target,owner))) return;
        var simulator = target.connectionToClient ?? NetworkServer.localConnection;
        if (!state.trap && m.action == Lure && sender.identity == owner && !player &&
            (target.transform.position-point).sqrMagnitude <= 40f*40f)
        {
            DeliverAction(simulator,m);
            return;
        }
        if (!state.trap || m.action != Contact || simulator != sender ||
            (target.transform.position-point).sqrMagnitude > 6f*6f ||
            (record.resolver != null && Time.unscaledTime < record.deadline)) return;
        record.resolver = sender;
        record.deadline = Time.unscaledTime + 4f;
        record.target = m.target;
        record.ticket = m.ticket = ++ticketSerial;
        m.action = Permit;
        DeliverAction(sender,m);
    }

    void ReceiveField(FieldState m)
    {
        try { ReceiveFieldCore(m); }
        catch (Exception ex) { Debug.LogWarning("[MPPenwick] ReceiveField failed " + (ex.InnerException ?? ex)); }
    }

    void ReceiveFieldCore(FieldState m)
    {
        if (!fieldsReady || !NetworkClient.ready) return;
        ulong key = FieldKey(m.owner,m.serial);
        fieldCopies.TryGetValue(key,out var copy);
        if (m.remove)
        {
            if (copy == null) return;
            if (m.burst && copy.go != null && recipes.TryGetValue(m.kind,out var recipe))
            {
                bool needsVisual = !copy.played && copy.go.activeInHierarchy;
                copy.played = true;
                if (copy.original != null) Destroy(copy.original.gameObject);
                if (needsVisual)
                {
                    var dummy = ScratchMarker(copy.go.transform.position);
                    try { trapAnimation.Invoke(null,new object[]{dummy,recipe}); }
                    catch (Exception ex) { Debug.LogException(ex); }
                    finally { if (dummy != null) Destroy(dummy.gameObject); }
                }
            }
            ForgetField(key,copy,false);
            return;
        }
        if (copy != null && copy.mine) return;
        if (m.area != LootCatcher.CurrentCorpseArea(out Transform root) || root == null ||
            !NetworkClient.spawned.TryGetValue(m.owner,out var owner) || owner == null || owner.isLocalPlayer) return;
        var pos = m.trap ? owner.transform.position + m.offset : DecoyPoint(m,root);
        if ((pos - GameManager.Instance.PlayerObject.transform.position).sqrMagnitude > 150f*150f) return;
        if (copy == null)
        {
            copy = new FieldCopy { state = m };
            try
            {
                if (m.trap)
                {
                    if (!recipes.ContainsKey(m.kind)) return;
                    copy.go = GameObjectHelper.CreateDaggerfallBillboardGameObject(m.archive,m.record,GameObjectHelper.GetBestParent());
                    copy.go.name = "MP trap visual";
                    foreach (var col in copy.go.GetComponentsInChildren<Collider>(true)) col.enabled = false;
                }
                else
                {
                    if (makeDecoy == null || playerEffects == null) return;
                    copy.spell = Activator.CreateInstance(decoyType);
                    typeof(BaseEntityEffect).GetField("caster",Hidden).SetValue(copy.spell,GameManager.Instance.PlayerEntityBehaviour);
                    typeof(BaseEntityEffect).GetField("manager",Hidden).SetValue(copy.spell,playerEffects);
                    strength.SetValue(copy.spell,m.skill);
                    makeDecoy.Invoke(copy.spell,new object[]{(MobileTypes)m.kind,pos});
                    copy.decoy = decoyBody.GetValue(copy.spell) as DaggerfallEntityBehaviour;
                    copy.go = copy.decoy.gameObject;
                    foreach (var component in copy.go.GetComponents<Behaviour>())
                        if (component is EnemyAttack || component is EnemyMotor || component is EnemySenses ||
                            component is DynamicEnemyAuthority || component is EnemyWorldPosition ||
                            component is SerializableEnemy || component is EnemyDeath)
                            component.enabled = false;
                    PrepareIllusion(copy);
                    Debug.Log($"[MPPenwick] Decoy replica owner={m.owner} id={m.serial}");
                }
                fieldCopies.Add(key,copy);
            }
            catch (Exception ex)
            {
                if (copy.go != null) Destroy(copy.go);
                Debug.LogWarning("[MPPenwick] Replica creation failed " + (ex.InnerException ?? ex));
                return;
            }
        }
        bool continuous = copy.armed && copy.state.visible && m.visible;
        copy.expires = Time.unscaledTime + 4f;
        copy.state = m;
        if (copy.go == null) return;
        if (!m.trap || !copy.armed)
        {
            if (m.trap) copy.go.transform.SetPositionAndRotation(pos, Quaternion.Euler(0,m.yaw,0));
            else QueueDecoyPose(copy,root,pos,continuous);
            copy.go.SetActive(m.visible);
            if (!m.trap && m.visible && copy.mobile != null)
            {
                RestoreIllusionView(copy);
                var pose = DecoyPose((MobileStates)m.pose);
                if (copy.mobile.EnemyState != pose) copy.mobile.ChangeEnemyState(pose);
            }
        }
        copy.armed = true;
    }

    void ReceiveAction(FieldAction m)
    {
        try { ReceiveActionCore(m); }
        catch (Exception ex) { Debug.LogWarning("[MPPenwick] ReceiveAction failed " + (ex.InnerException ?? ex)); }
    }

    void ReceiveActionCore(FieldAction m)
    {
        if (!fieldsReady || !NetworkClient.ready || !fieldCopies.TryGetValue(FieldKey(m.owner,m.serial),out var copy) ||
            copy.go == null || copy.state.area != LootCatcher.CurrentCorpseArea(out Transform root)) return;
        if (m.action == Broken && copy.mine && !copy.state.trap)
        {
            if (copy.spell is IEntityEffect spell) spell.End();
            return;
        }
        if (!NetworkClient.spawned.TryGetValue(m.target,out var id) || id == null) return;
        if (m.action == Lure && !copy.mine && copy.decoy != null && Simulates(id))
        {
            var enemy = id.GetComponent<DaggerfallEntityBehaviour>()?.Entity as EnemyEntity;
            if (enemy != null && enemy.CurrentHealth > 0 && enemy.Team != MobileTeams.PlayerAlly &&
                copy.go.activeInHierarchy && id.GetComponent<EnemyMotor>().IsHostile &&
                EnemyWorldPosition.CanInteract(id.gameObject,GameManager.Instance.PlayerObject))
            {
                var senses = id.GetComponent<EnemySenses>();
                if (senses != null && senses.Target != null &&
                    senses.Target.GetComponentInParent<PlayerMultiplayer>()?.netId == copy.state.owner)
                    senses.Target = null;
                id.GetComponent<EnemyMotor>().MakeEnemyHostileToAttacker(copy.decoy);
            }
            return;
        }
        if (m.action != Permit || !copy.state.trap || copy.lastTicket == m.ticket) return;
        copy.lastTicket = m.ticket;
        m.action = Miss;
        var victim = id.isLocalPlayer ? GameManager.Instance.PlayerEntityBehaviour :
            (Simulates(id) ? id.GetComponent<DaggerfallEntityBehaviour>() : null);
        if (victim == null || victim.Entity == null || victim.Entity.CurrentHealth <= 0 ||
            (victim.transform.position - copy.go.transform.position).sqrMagnitude > 9f ||
            !recipes.TryGetValue(copy.state.kind,out var recipe))
        {
            SendAction(m);
            return;
        }
        StartCoroutine(ResolveTrap(copy,recipe,victim,m,trickGeneration));
    }

    // Inactive and never handed to a player, save system or loot manager.
    static DaggerfallLoot ScratchMarker(Vector3 point)
    {
        var temp = new GameObject("MP trap invocation");
        temp.SetActive(false);
        temp.transform.position = point;
        Destroy(temp,5f);
        return temp.AddComponent<DaggerfallLoot>();
    }

    static readonly ItemGroups[] ingredientGroups = {
        ItemGroups.CreatureIngredients1, ItemGroups.CreatureIngredients2, ItemGroups.CreatureIngredients3,
        ItemGroups.PlantIngredients1, ItemGroups.PlantIngredients2, ItemGroups.MetalIngredients,
        ItemGroups.MiscellaneousIngredients1, ItemGroups.MiscellaneousIngredients2,
        ItemGroups.UselessItems1, ItemGroups.UselessItems2
    };

    IEnumerator ResolveTrap(FieldCopy copy, object recipe, DaggerfallEntityBehaviour victim, FieldAction reply, uint generation)
    {
        var marker = ScratchMarker(copy.go.transform.position);
        try
        {
            // Validate against the installed recipe. The inventory on the
            // original trap remains the only recoverable set of ingredients.
            foreach (int index in (int[])recipe.GetType().GetField("Ingredients").GetValue(recipe))
                foreach (var group in ingredientGroups)
                    if (DaggerfallUnity.Instance.ItemHelper.GetGroupIndex(group,index) >= 0)
                    {
                        marker.Items.AddItem(ItemBuilder.CreateItem(group,index));
                        break;
                    }
            if (!(bool)hasIngredients.Invoke(null,new object[]{recipe,marker.Items}))
                throw new InvalidOperationException("Could not resolve installed recipe");
            // Penwick reads the local player's live skill and level during
            // the synchronous call. Never yield or alter permanent skills.
            var player = GameManager.Instance.PlayerEntity;
            var mods = (int[])modifierArray.GetValue(player.Skills);
            int slot = (int)DFCareer.Skills.Lockpicking;
            int original = mods[slot], level = player.Level;
            try
            {
                if (!copy.mine)
                {
                    mods[slot] += copy.state.skill - player.Skills.GetLiveSkillValue(DFCareer.Skills.Lockpicking);
                    player.Level = copy.state.level;
                }
                triggerTrap.Invoke(null,new object[]{marker,recipe,victim});
            }
            finally
            {
                if (!copy.mine)
                {
                    mods[slot] = original;
                    player.Level = level;
                }
            }
        }
        catch (Exception ex) { Debug.LogWarning("[MPPenwick] Trap resolution failed " + (ex.InnerException ?? ex)); }
        // Penwick destroys the supplied marker on success. A surviving
        // marker means the victim avoided the trap, or the roll failed.
        yield return null;
        if (marker == null) { reply.action = Fired; copy.played = true; }
        else Destroy(marker.gameObject);
        if (generation == trickGeneration && NetworkClient.ready)
        {
            Debug.Log($"[MPPenwick] Trap id={reply.serial} victim={reply.target} fired={reply.action == Fired}");
            SendAction(reply);
        }
    }

    void Contacts(FieldCopy copy)
    {
        overlap.Clear();
        var point = copy.go.transform.position;
        foreach (var collider in Physics.OverlapSphere(point,copy.state.radius,Physics.AllLayers,QueryTriggerInteraction.Ignore))
        {
            var body = collider.GetComponentInParent<DaggerfallEntityBehaviour>();
            if (body == null || body.Entity == null || body.Entity.CurrentHealth <= 0) continue;
            uint target;
            if (body == GameManager.Instance.PlayerEntityBehaviour) target = PlayerMultiplayer.localPlayer.netId;
            else
            {
                var id = body.GetComponent<NetworkIdentity>();
                if (id == null || id.netId == 0 || !Simulates(id) || !(body.Entity is EnemyEntity) ||
                    !EnemyWorldPosition.CanInteract(body.gameObject,copy.go)) continue;
                target = id.netId;
            }
            if (overlap.Add(target) && (copy.sampled || target != copy.state.owner) && !copy.inside.Contains(target))
                SendAction(new FieldAction { owner=copy.state.owner, serial=copy.state.serial, target=target, action=Contact });
        }
        copy.sampled = true;
        copy.inside.Clear();
        copy.inside.UnionWith(overlap);
    }

    static bool CaptureDecoy(FieldCopy copy, ref FieldState state)
    {
        var actor = copy.go;
        if (LootCatcher.CurrentCorpseArea(out Transform root) != state.area || root == null) return false;
        if (state.area != "E")
        {
            state.layoutPoint = root.InverseTransformPoint(actor.transform.position);
            return true;
        }
        var world = actor.GetComponent<EnemyWorldPosition>();
        var gm = GameManager.Instance;
        if (world == null || gm.StreamingWorld == null ||
            !world.TryCaptureLocalActorContext(out _,out bool inside,out int x,out int z,out int dx,out int dz) ||
            inside) return false;
        // Fix a DF origin once per cast. Subsequent displacement comes from the
        // actual actor, independent of the order of PlayerMotor and GPS updates.
        var position = actor.transform.position - gm.StreamingWorld.WorldCompensation;
        Vector3 travel = position - copy.anchorPosition;
        int px = copy.anchorX + Mathf.RoundToInt(travel.x * 40f);
        int pz = copy.anchorZ + Mathf.RoundToInt(travel.z * 40f);
        if (!copy.anchored || Mathf.Abs(px - (x + dx)) > 160 || Mathf.Abs(pz - (z + dz)) > 160)
        {
            copy.anchored = true;
            copy.anchorPosition = position;
            copy.anchorX = px = x + dx;
            copy.anchorZ = pz = z + dz;
        }
        state.decoyX = px;
        state.decoyZ = pz;
        state.layoutPoint = Vector3.up * position.y;
        // Keep only the normalized separation for server distance checks across terrain seams.
        state.offset.x = dx / 40f;
        state.offset.z = dz / 40f;
        return true;
    }

    static Vector3 DecoyPoint(FieldState state, Transform root)
    {
        if (state.area != "E") return root.TransformPoint(state.layoutPoint);
        var gm = GameManager.Instance;
        var origin = gm.PlayerObject.transform.position;
        return new Vector3(origin.x + (float)((state.decoyX - (double)gm.PlayerGPS.WorldX) / 40.0),
            gm.StreamingWorld.WorldCompensation.y + state.layoutPoint.y,
            origin.z + (float)((state.decoyZ - (double)gm.PlayerGPS.WorldZ) / 40.0));
    }

    // Store both interpolation endpoints in the same frame so a terrain
    // recenter cannot be mistaken for movement between network samples.
    static void QueueDecoyPose(FieldCopy copy, Transform root, Vector3 pos, bool continuous)
    {
        var t = copy.go.transform;
        var m = copy.state;
        if (m.area == "E")
        {
            var shift = GameManager.Instance.StreamingWorld.WorldCompensation;
            Vector3 raw = pos - shift;
            Vector3 anchored = copy.anchorPosition;
            anchored.x += (float)((m.decoyX - (double)copy.anchorX) / 40.0);
            anchored.z += (float)((m.decoyZ - (double)copy.anchorZ) / 40.0);
            anchored.y = raw.y;
            if (!copy.anchored || (raw - anchored).sqrMagnitude > 16f)
            {
                copy.anchored = true;
                copy.anchorX = m.decoyX;
                copy.anchorZ = m.decoyZ;
                copy.anchorPosition = anchored = raw;
            }
            copy.fromPosition = t.position - shift;
            copy.toPosition = anchored;
        }
        else
        {
            copy.fromPosition = root.InverseTransformPoint(t.position);
            copy.toPosition = m.layoutPoint;
        }
        copy.fromYaw = t.eulerAngles.y;
        copy.blendStart = Time.unscaledTime;
        bool snap = !continuous || (copy.fromPosition - copy.toPosition).sqrMagnitude > 16f;
        copy.blendEnd = copy.blendStart + (snap ? 0f : .1f);
        ApplyDecoyPose(copy,root);
    }

    static void ApplyDecoyPose(FieldCopy copy, Transform root)
    {
        float weight = copy.blendEnd <= copy.blendStart ? 1f :
            Mathf.InverseLerp(copy.blendStart,copy.blendEnd,Time.unscaledTime);
        Vector3 p = Vector3.Lerp(copy.fromPosition,copy.toPosition,weight);
        Vector3 position = copy.state.area == "E" ?
            p + GameManager.Instance.StreamingWorld.WorldCompensation : root.TransformPoint(p);
        float yaw = Mathf.LerpAngle(copy.fromYaw,copy.state.yaw,weight);
        copy.go.transform.SetPositionAndRotation(position,Quaternion.Euler(0,yaw,0));
    }

    static bool ValidDecoyPoint(FieldState state, NetworkIdentity caster)
    {
        if (!(state.layoutPoint.sqrMagnitude < 1e10f)) return false;
        if (state.area != "E") return true;
        var gps = caster.GetComponent<PositionMultiplayer>();
        if (gps == null) return false;
        double dx = (state.decoyX - (double)gps.x) / 40.0 - state.offset.x;
        double dz = (state.decoyZ - (double)gps.z) / 40.0 - state.offset.z;
        // Allow for player GPS and spell snapshots arriving on different ticks.
        return dx * dx + dz * dz <= 32 * 32;
    }

    void PublishField(FieldCopy copy)
    {
        var state = copy.state;
        state.offset = copy.go.transform.position - GameManager.Instance.PlayerObject.transform.position;
        if (!state.trap && !CaptureDecoy(copy,ref state)) return;
        state.visible = copy.go.activeSelf;
        state.yaw = copy.go.transform.eulerAngles.y;
        if (!state.trap && copy.mobile != null)
            state.pose = (byte)DecoyPose(copy.mobile.EnemyState);
        if (state.trap)
        {
            var player = GameManager.Instance.PlayerEntity;
            state.skill = player.Skills.GetLiveSkillValue(DFCareer.Skills.Lockpicking);
            state.level = player.Level;
            state.archive = copy.original.TextureArchive;
            state.record = copy.original.TextureRecord;
            var col = copy.go.GetComponent<Collider>();
            state.radius = col != null ? Mathf.Clamp(col.bounds.extents.x,.15f,.7f) : .35f;
        }
        copy.state = state;
        copy.sendAt = Time.unscaledTime + (state.trap ? 1f : .1f);
        SendField(state);
    }

    void ForgetField(ulong key, FieldCopy copy, bool notify)
    {
        fieldCopies.Remove(key);
        if (copy.mine)
        {
            if (copy.state.trap)
            {
                originals.Remove(copy.originalId);
                if (!copy.played && copy.original != null && copy.go != null && detector != null && copy.go.GetComponent(detector) == null)
                    setTrigger.Invoke(null,new object[]{copy.original});
            }
            if (notify && NetworkClient.ready)
            {
                var old = copy.state;
                old.remove = true;
                SendField(old);
            }
        }
        else if (copy.go != null)
        {
            try
            {
                if (copy.decoy != null && copy.go.activeInHierarchy && copy.spell is IEntityEffect effect)
                    effect.End();
            }
            finally { if (copy.go != null) Destroy(copy.go); }
        }
    }

    void ResetLocalFields(SaveData_v1 data)
    {
        ++trickGeneration;
        // Pending status belongs to the old scene/entity instances.
        dirtStates.Clear();
        dirtHearingSamples.Clear();
        traceDirt = null;
        ReleaseLocalFields(true);
    }

    void ReleaseLocalFields(bool notify)
    {
        ReleaseTrapInput();
        trapFocus.Clear();
        if (playerEffects != null) playerEffects.OnAssignBundle -= WatchFieldSpell;
        playerEffects = null;
        foreach (var pair in new List<KeyValuePair<ulong,FieldCopy>>(fieldCopies))
        {
            try { ForgetField(pair.Key,pair.Value,notify); }
            catch (Exception ex) { Debug.LogException(ex); }
        }
        activeDecoys.Clear();
        originals.Clear();
    }

    void ClearFields()
    {
        ReleaseLocalFields(false);
        leases.Clear();
        spent.Clear();
        recipes.Clear();
        fieldsReady = false;
        nextTrapDiscovery = nextAreaService = 0;
    }

    void ForwardLures(Watch w)
    {
        if (activeDecoys.Count == 0 || w.senses == null || w.senses.Target == null || w.id == null) return;
        foreach (var copy in activeDecoys)
        {
            if (copy.decoy == null || copy.decoy != w.senses.Target || Simulates(w.id) ||
                !Rate(copy.redirected,w.id.netId,.75f)) continue;
            SendAction(new FieldAction { owner=copy.state.owner, serial=copy.state.serial, action=Lure, target=w.id.netId });
        }
    }
    readonly List<FieldCopy> activeDecoys = new List<FieldCopy>();

    void ServiceFields()
    {
        float now = Time.unscaledTime;
        if (NetworkServer.active && now >= nextAreaService)
        {
            nextAreaService = now + .5f;
            serverKeys.Clear();
            foreach (var pair in spent) if (now >= pair.Value) serverKeys.Add(pair.Key);
            foreach (var key in serverKeys) spent.Remove(key);
            serverKeys.Clear();
            foreach (var pair in leases)
                if (now > pair.Value.expires || !NetworkServer.spawned.ContainsKey(pair.Value.state.owner)) serverKeys.Add(pair.Key);
            foreach (ulong key in serverKeys)
            {
                var old = leases[key].state;
                leases.Remove(key);
                old.remove = true;
                BroadcastField(old);
            }
        }
        var gm = GameManager.Instance;
        if (!NetworkClient.ready || PlayerMultiplayer.localPlayer == null || gm == null || gm.PlayerObject == null ||
            SaveLoadManager.Instance == null || SaveLoadManager.Instance.LoadInProgress) return;
        if (!fieldsReady)
        {
            if (now < nextTrapDiscovery) return;
            nextTrapDiscovery = now + 2f;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                if (assembly.GetType("ThePenwickPapers.Trapping",false) != null)
                {
                    BindFields(assembly);
                    nextTrapDiscovery = 0;
                    break;
                }
            if (!fieldsReady) return;
        }
        if (playerEffects != gm.PlayerEffectManager)
        {
            if (playerEffects != null) playerEffects.OnAssignBundle -= WatchFieldSpell;
            playerEffects = gm.PlayerEffectManager;
            if (playerEffects != null) playerEffects.OnAssignBundle += WatchFieldSpell;
        }
        string area = LootCatcher.CurrentCorpseArea(out Transform root);
        if (string.IsNullOrEmpty(area) || root == null) return;
        if (recipes.Count > 0 && now >= nextTrapDiscovery)
        {
            nextTrapDiscovery = now + 2f;
            foreach (var item in UnityEngine.Object.FindObjectsOfType(detector))
                if (item is Component component) DiscoverTrap(component);
        }
        localKeys.Clear();
        activeDecoys.Clear();
        foreach (var key in fieldCopies.Keys) localKeys.Add(key);
        foreach (ulong key in localKeys)
        {
            if (!fieldCopies.TryGetValue(key,out var copy)) continue;
            var m = copy.state;
            if (m.area != area || (!copy.mine && now > copy.expires))
            {
                ForgetField(key,copy,copy.mine);
                continue;
            }
            if (copy.go == null || (!m.trap && (copy.decoy == null || copy.decoy.Entity.CurrentHealth <= 0)))
            {
                if (!m.trap && !copy.mine && !copy.played)
                {
                    copy.played = true;
                    SendAction(new FieldAction { owner=m.owner,serial=m.serial,action=Broken });
                }
                if (copy.mine || m.trap) ForgetField(key,copy,copy.mine);
                continue;
            }
            if (!m.trap && copy.go.activeSelf)
            {
                if (!copy.mine && copy.armed) ApplyDecoyPose(copy,root);
                RestoreIllusionView(copy);
            }
            if (copy.mine)
            {
                if (m.trap && (copy.original == null || !copy.go.activeInHierarchy ||
                    !(bool)hasIngredients.Invoke(null,new object[]{recipes[m.kind],copy.original.Items})))
                {
                    ForgetField(key,copy,true);
                    continue;
                }
                if (!m.trap) activeDecoys.Add(copy);
                bool changedPose = !m.trap && copy.mobile != null && m.pose != (byte)DecoyPose(copy.mobile.EnemyState);
                if (changedPose || now >= copy.sendAt || m.visible != copy.go.activeSelf) PublishField(copy);
            }
            if (m.trap && !GameManager.IsGamePaused && !copy.played && now >= copy.nextCheck)
            {
                copy.nextCheck = now + .065f;
                Contacts(copy);
            }
        }
    }
    #endregion

    public struct DirtHit : NetworkMessage
    {
        public uint victim, source, origin, sequence;
        public int rounds;
        public bool handoff;
    }

    // Only the source and simulator already ran/receive a real Blind effect.
    // Other machines keep the small status record until their authority changes.
    sealed class DirtState
    {
        public DirtHit hit;
        public int atRound;
        public uint appliedSequence;
        public float nextAttempt;
        public int applyFailures;
        public NetworkConnectionToClient lastOwner;
        public bool ownerKnown;
        public bool wasSimulator;
        public uint query, serverQuery, serverTarget;
        public NetworkConnectionToClient serverHearingOwner;
        public float serverQueryUntil, serverProbeAt, serverReplyAt;
    }
    readonly Dictionary<uint, DirtState> dirtStates = new Dictionary<uint, DirtState>();
    readonly List<uint> expiredDirt = new List<uint>();
    uint nextDirtSequence;
    float nextDirtSweep;
    static int DirtRound
    {
        get
        {
            var gm = GameManager.Instance;
            return gm != null && gm.EntityEffectBroker != null ? gm.EntityEffectBroker.MagicRoundsSinceStartup : 0;
        }
    }

    static int RemainingDirt(DirtState state)
    {
        int now = DirtRound;
        if (now < state.atRound) return -1; // local game reload
        return state.hit.rounds - (now - state.atRound);
    }

    void ClearDirtStates()
    {
        dirtStates.Clear();
        expiredDirt.Clear();
        nextDirtSequence = 0;
        nextDirtSweep = 0;
        dirtHearingSamples.Clear();
        traceDirt = null;
    }
    public struct DirtSight : NetworkMessage { public uint source, player; }

    sealed class Watch
    {
        public NetworkIdentity id;
        public EntityEffectManager manager;
        public EnemySenses senses;
        public EntityEffectManager.OnAssignBundleEventHandler assign;
        public EntityEffectManager.OnRemoveBundleEventHandler remove;
        public LiveEffectBundle blind;
        public float sight, hearing, blindedSight;
        public uint remoteHearingTarget, remoteHearingSequence, remoteHearingQuery;
        public float remoteHearingRadius, nextHearingProbe, remoteHearingUntil;
        public bool remoteHearingLogged;
        public int confirmedDirtFrame = -1;
        public bool adjusted, skipHearing;
        public float nextNotice, authorizedUntil, pollFocus, repeatFocus;
        public uint lastFocus;
    }

    readonly Dictionary<int, Watch> watches = new Dictionary<int, Watch>();
    readonly List<Watch> blinded = new List<Watch>();
    readonly List<int> stale = new List<int>();
    readonly Dictionary<uint, float> nextThrow = new Dictionary<uint, float>();
    readonly Dictionary<uint, float> nextVictimAttempt = new Dictionary<uint, float>();
    const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    FieldInfo cooldown, enabledSetting, university, playerDirtCooldown, nativeOriginalHearing;
    static readonly FieldInfo NativeEffectManager = typeof(BaseEntityEffect).GetField("manager", BindingFlags.Instance | BindingFlags.NonPublic);
    MethodInfo scan, apply, nearby;
    HashSet<MobileTypes> eligible;
    const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    static readonly FieldInfo TargetSlot = typeof(EnemySenses).GetField("target", Hidden);
    static readonly FieldInfo SightSlot = typeof(EnemySenses).GetField("targetInSight", Hidden);
    float scanUntil;
    bool scanFailed;
    Type blindType;
    bool running, replaying, useHearing, failed;
    float savedCooldown, nextLookup, nextSweep, nextAI, nextSetting;

    bool aiEnabled;
    // Optional test switch. Never bypasses resistance or forces a successful hit.
    static readonly bool LaunchTest = Array.IndexOf(System.Environment.GetCommandLineArgs(), "-dfu-blind-test") >= 0;

    bool FastTest = LaunchTest;
    static bool commandInstalled;
    bool playerReceivedBlind;
    int attempts, appliedToPlayer;

    static string BlindTestCommand(params string[] args)
    {
        if (instance == null || !instance.running) return "Join a session with Penwick active first.";
        var mode = args.Length == 0 ? "status" : args[0].ToLowerInvariant();
        if (mode == "on" || mode == "off")
        {
            bool enabledTest = mode == "on";
            if (enabledTest != instance.FastTest)
            {
                instance.FastTest = enabledTest;
                instance.nextAI = 0;
            }
        }
        else if (mode != "status") return "Usage: mpblindtest on|off|status";
        string info = $"[MPBlind] fastTest={instance.FastTest} enabled={instance.aiEnabled} scanError={instance.scanFailed} " +
            $"localAttempts={instance.attempts} playerBlindBundles={instance.appliedToPlayer}";
        Debug.Log(info);
        return info;
    }

    void RecordLocalBlind(LiveEffectBundle bundle)
    {
        if (bundle != null && bundle.bundleType == BundleTypes.None && bundle.name == "Blind")
            playerReceivedBlind = true;
    }

    bool StartTricksSession()
    {
        if (failed || Time.unscaledTime < nextLookup) return false;
        nextLookup = Time.unscaledTime + 2f;
        var gm = GameManager.Instance;
        if (gm == null || gm.EntityEffectBroker == null) return false;
        var template = gm.EntityEffectBroker.GetEffectTemplate("Blind");
        if (template == null || template.GetType().FullName != "ThePenwickPapers.Blind") return false;
        blindType = template.GetType();
        var asm = blindType.Assembly;
        var tricks = asm.GetType("ThePenwickPapers.DirtyTricks");
        cooldown = tricks?.GetField("lastEnemyBlindAttempt", Static);
        playerDirtCooldown = tricks?.GetField("lastPlayerBlindAttempt", Static);
        nativeOriginalHearing = blindType.GetField("originalHearingRadius", Hidden);
        enabledSetting = asm.GetType("ThePenwickPapers.Settings")?.GetField("EnableBlinding", Static);
        university = asm.GetType("ThePenwickPapers.ThePenwickPapersMod")?.GetField("IsMonsterUniversityInstalled", Static);
        var pair = new Type[] { typeof(DaggerfallEntityBehaviour), typeof(DaggerfallEntityBehaviour) };
        scan = tricks?.GetMethod("CheckEnemyBlindAttempt", Static, null, Type.EmptyTypes, null);
        apply = tricks?.GetMethod("BlindVictim", Static, null, pair, null);
        eligible = tricks?.GetField("sneakyTypes", Static)?.GetValue(null) as HashSet<MobileTypes>;
        nearby = asm.GetType("ThePenwickPapers.Utility")?.GetMethod("GetNearbyEntities", Static, null, new Type[] { typeof(float) }, null);
        if (cooldown == null || cooldown.FieldType != typeof(float) || enabledSetting == null ||
            enabledSetting.FieldType != typeof(bool) || scan == null || apply == null || nearby == null ||
            TargetSlot == null || SightSlot == null || eligible == null)
        {
            Debug.LogWarning("[MPBlind] Unsupported Penwick version. Leaving native behaviour unchanged.");
            failed = true;
            return false;
        }
        // Native AI scans every replica and compares the victim with PlayerAdvanced.
        // Suppress that scan only during MP. The simulator chooses the target below.
        savedCooldown = (float)cooldown.GetValue(null);
        BeginTricks(asm, tricks);
        cooldown.SetValue(null, float.PositiveInfinity);
        nextAI = scanUntil = 0;
        scanFailed = false;
        nextSetting = 0;
        running = true;
        attempts = appliedToPlayer = 0;
        if (!commandInstalled)
        {
            try
            {
                Wenzil.Console.ConsoleCommandsDatabase.RegisterCommand("mpblindtest",
                    "Local Penwick AI blind test interval and statistics.", "mpblindtest on|off|status", BlindTestCommand);
                commandInstalled = true;
            }
            catch (Exception ex) { Debug.LogWarning("[MPBlind] Console registration failed. " + ex.Message); }
        }
        RefreshSettings();
        if (NetworkClient.active) foreach (var id in NetworkClient.spawned.Values) Observe(id);
        if (NetworkServer.active) foreach (var id in NetworkServer.spawned.Values) Observe(id);
        Debug.Log($"[MPBlind2] Penwick dirt throws TEST2 active. fastTest={FastTest} nativeHearingSampler={NativeEffectManager != null && nativeOriginalHearing != null} nativePlayerCooldown={playerDirtCooldown != null}");
        return true;
    }

    void RefreshSettings()
    {
        aiEnabled = (bool)enabledSetting.GetValue(null);
        useHearing = university == null || !(bool)university.GetValue(null);
        nextSetting = Time.unscaledTime + 1f;
    }

    void StopTricksSession()
    {
        ClearFields();
        if (running) cooldown.SetValue(null, savedCooldown);
        running = false;
        FastTest = LaunchTest;
        nextLookup = 0;
        foreach (var w in watches.Values) Unwatch(w);
        watches.Clear();
        blinded.Clear();
        nextThrow.Clear();
        nextVictimAttempt.Clear();
        ClearDirtStates();
        ClearTricks();
    }

    void Update()
    {
        if (!NetworkClient.active && !NetworkServer.active)
        {
            if (running || fieldsReady || leases.Count > 0 || dirtStates.Count > 0) StopTricksSession();
            return;
        }
        try { ServiceFields(); PrepareTrapInput(); }
        catch (Exception ex) { Debug.LogException(ex); }
        if (Time.unscaledTime >= nextDirtSweep)
        {
            nextDirtSweep = Time.unscaledTime + 5;
            expiredDirt.Clear();
            var spawned = NetworkServer.active ? NetworkServer.spawned : NetworkClient.spawned;
            foreach (var pair in dirtStates)
                if (RemainingDirt(pair.Value) < 0 ||
                    !spawned.TryGetValue(pair.Key, out var actor) || actor == null)
                    expiredDirt.Add(pair.Key);
            foreach (uint key in expiredDirt) dirtStates.Remove(key);
        }
        if (!running && !StartTricksSession()) return;
        if (Time.unscaledTime >= nextSetting) RefreshSettings();
        if (Time.unscaledTime >= nextSweep)
        {
            nextSweep = Time.unscaledTime + 5;
            stale.Clear();
            foreach (var pair in watches)
                if (pair.Value.id == null || pair.Value.id.netId == 0 || pair.Value.manager == null) stale.Add(pair.Key);
            foreach (int key in stale) { Unwatch(watches[key]); watches.Remove(key); }
        }
        if (GameManager.IsGamePaused || SaveLoadManager.Instance == null || SaveLoadManager.Instance.LoadInProgress) return;
        PrepareTricks();
        PrepareDirtTrace();
        ServiceDirtHearingSamples();
        if (aiEnabled && !scanFailed && Time.time < scanUntil && Time.time >= nextAI && NetworkClient.ready)
            RunNativeScan();
        for (int i = blinded.Count - 1; i >= 0; --i)
        {
            var w = blinded[i];
            if (w.senses == null || w.manager == null) { Restore(w); continue; }
            if (w.adjusted && !w.skipHearing && w.senses.isActiveAndEnabled && Simulates(w.id)) Hearing(w);
        }
    }

    void Observe(NetworkIdentity id)
    {
        if (!running || id == null || id.netId == 0) return;
        int key = id.gameObject.GetInstanceID();
        if (watches.TryGetValue(key, out Watch old))
        {
            if (old.id == id) return;
            Unwatch(old);
            watches.Remove(key);
        }
        var senses = id.GetComponent<EnemySenses>();
        if (senses == null || id.GetComponent<DynamicEnemyAuthority>() == null) return;
        var manager = id.GetComponent<EntityEffectManager>();
        if (manager == null) return;
        var w = new Watch { id = id, senses = senses, manager = manager };
        w.assign = bundle => Assigned(w, bundle);
        w.remove = bundle => { if (bundle == null || bundle == w.blind) Restore(w); };
        watches[key] = w;
        manager.OnAssignBundle += w.assign;
        manager.OnRemoveBundle += w.remove;
    }

    void Unwatch(Watch w)
    {
        if (w.manager != null)
        {
            w.manager.OnAssignBundle -= w.assign;
            w.manager.OnRemoveBundle -= w.remove;
        }
        Restore(w);
    }

    void Restore(Watch w)
    {
        if (w.blind == null) return;
        if (w.adjusted && w.senses != null)
        {
            w.senses.SightRadius = w.sight;
            w.senses.HearingRadius = w.hearing;
        }
        if (w.id != null) Debug.Log($"[MPBlind] Cleared enemy={w.id.netId}");
        w.blind = null;
        w.remoteHearingTarget = w.remoteHearingSequence = w.remoteHearingQuery = 0;
        w.remoteHearingUntil = w.nextHearingProbe = 0;
        w.remoteHearingLogged = false;

        blinded.Remove(w);
    }

    static bool Simulates(NetworkIdentity id)
    {
        var motor = id != null ? id.GetComponent<EnemyMotor>() : null;
        return motor != null && motor.ShouldSimulateCombat();
    }

    void ActorTick(DynamicEnemyAuthority authority)
    {
        if (authority == null || authority.netId == 0) return;
        // Dedicated servers can relay even without a loaded Penwick effect.
        if (dirtStates.TryGetValue(authority.netId, out var dirt))
        {
            if (RemainingDirt(dirt) < 0) dirtStates.Remove(authority.netId);
            else ServiceDirt(authority.GetComponent<NetworkIdentity>(), dirt);
        }
        if (!running) return;
        int key = authority.gameObject.GetInstanceID();
        if (!watches.TryGetValue(key, out Watch w) || w.id == null)
        {
            Observe(authority.GetComponent<NetworkIdentity>());
            if (!watches.TryGetValue(key, out w)) return;
        }
        PublishTrapFocus(w);
        ForwardLures(w);
        if (!aiEnabled || w.senses == null || !w.senses.isActiveAndEnabled || !w.senses.TargetInSight ||
            w.senses.Target == null || Time.time < w.nextNotice || !Simulates(w.id) || !Eligible(w.id)) return;
        w.nextNotice = Time.time + .4f;
        var target = w.senses.Target;
        if (!EnemyWorldPosition.CanInteract(w.id.gameObject, target.gameObject) ||
            (target.transform.position - w.id.transform.position).sqrMagnitude > 64f) return;
        var peer = target.GetComponentInParent<PlayerMultiplayer>();
        if (peer == null || peer.isLocalPlayer)
        {
            scanUntil = Time.time + .6f;
            return;
        }
        // This is a short-lived sight report, never a request to force a roll.
        var notice = new DirtSight { source = w.id.netId, player = peer.netId };
        if (NetworkServer.active) RouteSight(NetworkServer.localConnection, notice, true);
        else if (NetworkClient.ready) NetworkClient.Send(notice);
    }

    // Replicate only the installed Blind status after DFU has accepted
    // a player cast. Never replay a whole player-selected spell bundle.
    public struct SpellBlind : NetworkMessage { public uint victim; public int rounds; }
    readonly Dictionary<uint, float> spellTimes = new Dictionary<uint, float>();

    void RelaySpellBlind(NetworkConnectionToClient sender, SpellBlind msg)
    {
        if (sender == null || sender.identity == null || !sender.isReady || msg.rounds < 0 ||
            msg.rounds > 4096 || !NetworkServer.spawned.TryGetValue(msg.victim, out var id) ||
            id == null || id.GetComponent<DynamicEnemyAuthority>() == null ||
            !InArea(id, sender.identity) || (sender != NetworkServer.localConnection &&
            !id.observers.ContainsKey(sender.connectionId)) || !Rate(spellTimes, msg.victim, .05f)) return;
        var body = id.GetComponent<DaggerfallEntityBehaviour>();
        if (body == null || !(body.Entity is EnemyEntity foe) || foe.CurrentHealth <= 0 ||
            foe.Team == MobileTeams.PlayerAlly) return;
        if (sender != NetworkServer.localConnection) ReceiveSpellBlind(msg);
        foreach (var peer in id.observers.Values)
            if (peer != null && peer.isReady && peer != NetworkServer.localConnection && peer != sender)
                peer.Send(msg);
    }

    void ReceiveSpellBlind(SpellBlind msg)
    {
        if (!running) return;
        var spawned = NetworkServer.active ? NetworkServer.spawned : NetworkClient.spawned;
        if (!spawned.TryGetValue(msg.victim, out var id) || id == null) return;
        Observe(id);
        if (!watches.TryGetValue(id.gameObject.GetInstanceID(), out var w) || w.manager == null) return;
        var active = w.blind?.liveEffects?.Find(e => e != null && e.GetType() == blindType);
        if (active != null)
        {
            active.RoundsRemaining = Mathf.Max(active.RoundsRemaining, msg.rounds);
            return;
        }
        // DFU immediately advances one round when assigning an effect.
        var duration = BaseEntityEffect.SetEffectDuration(BaseEntityEffect.DefaultEffectSettings(), msg.rounds + 1, 0, 1);
        var settings = new EffectBundleSettings
        {
            Name = "MP Penwick Blind", BundleType = BundleTypes.Spell,
            ElementType = ElementTypes.Magic, Version = EntityEffectBroker.CurrentSpellVersion,
            Effects = new[] { new EffectEntry("Blind", duration) }
        };
        replaying = true;
        try
        {
            w.manager.AssignBundle(new EntityEffectBundle(settings), AssignBundleFlags.BypassChance | AssignBundleFlags.BypassSavingThrows);
        }
        finally { replaying = false; }
    }

    // Penwick's normal input, skill, immunity and resistance checks already
    // happened. OnAssignBundle is also raised for merged incumbent effects
    // (with an empty liveEffects list); the existing instance gains rounds.
    void Assigned(Watch w, LiveEffectBundle b)
    {
        if (!running || b == null || b.liveEffects == null || w.id == null || w.senses == null) return;
        bool spell = b.bundleType == BundleTypes.Spell;
        if (!spell && (b.bundleType != BundleTypes.None || b.name != "Blind" || b.elementType != ElementTypes.None)) return;
        var effect = b.liveEffects.Find(e => e != null && e.GetType() == blindType);
        if (spell && effect == null) return;
        if (effect != null)
        {
            // A handoff can occur after the last countdown tick (zero rounds
            // remains active in DFU until the following magic round).
            if (effect.RoundsRemaining <= 0 && !spell && !replaying) return;
            if (spell)
            {
                var body = w.manager.EntityBehaviour;
                var immune = blindType.GetField("Immune", Static)?.GetValue(null) as HashSet<MobileTypes>;
                if (body == null || !(body.Entity is EnemyEntity enemy) ||
                    (immune != null && immune.Contains((MobileTypes)enemy.MobileEnemy.ID))) return;
            }
            w.adjusted = useHearing;
            w.skipHearing = false;
            if (w.adjusted)
            {
                // In Penwick 1.0.0 Blind.ConstantEffect dereferences
                // target.GetComponent<PlayerMotor>() on a network player.
                // End restores the initial radii and stops that per-frame call.
                // DFU keeps the incumbent in the bundle and decrements its
                // remaining rounds independently until OnRemoveBundle.
                float appliedSight = w.senses.SightRadius;
                w.blindedSight = appliedSight;
                effect.End();
                w.sight = w.senses.SightRadius;
                w.hearing = w.senses.HearingRadius;
                w.senses.SightRadius = appliedSight;
            }
            w.blind = b;
            if (!blinded.Contains(w)) blinded.Add(w);
        }
        else if (b.liveEffects.Count != 0 || w.blind == null) return;
        Debug.Log($"[MPBlind] {(replaying ? "Received" : "Applied")} enemy={w.id.netId} sight={w.senses.SightRadius}");
        if (replaying || b.caster == null || w.id.netId == 0) return;
        if (spell)
        {
            if (b.caster != GameManager.Instance.PlayerEntityBehaviour) return;
            var status = new SpellBlind { victim = w.id.netId, rounds = effect.RoundsRemaining };
            Debug.Log($"[MPBlind] Spell sent enemy={status.victim} remaining={status.rounds}");
            if (NetworkServer.active) RelaySpellBlind(NetworkServer.localConnection, status);
            else if (NetworkClient.ready) NetworkClient.Send(status);
            return;
        }
        // Report the duration actually accepted by Penwick/DFU, including a
        // merged incumbent. Do not send failed native attempts.
        var accepted = effect ?? FindDirtEffect(w.manager);
        ReportAcceptedDirt(w, accepted, b.caster, false);
    }

    void ReportAcceptedDirt(Watch w, IEntityEffect accepted, DaggerfallEntityBehaviour caster, bool recovered)
    {
        if (accepted == null || accepted.RoundsRemaining <= 0 || caster == null ||
            w == null || w.id == null || w.id.netId == 0 || replaying) return;
        var hit = new DirtHit { victim = w.id.netId, rounds = accepted.RoundsRemaining };
        if (caster != GameManager.Instance.PlayerEntityBehaviour)
        {
            var src = caster.GetComponent<NetworkIdentity>();
            if (src == null || !Simulates(src) || !Eligible(src)) return;
            hit.source = src.netId;
        }
        w.confirmedDirtFrame = Time.frameCount;
        Debug.Log($"[MPBlind2] Dirt confirmed victim={hit.victim} sourceEnemy={hit.source} rounds={hit.rounds} localSimulator={Simulates(w.id)} recovered={recovered}");
        if (NetworkServer.active) RouteHit(NetworkServer.localConnection, hit, true);
        else if (NetworkClient.ready) NetworkClient.Send(hit);
    }

    // Read the native cooldown before and after the activation frame. This
    // distinguishes a native attempt/resistance failure from a successful
    // bundle whose assignment notification was missed. Never perform a
    // second random roll, call the input handler twice, or force a hit.
    sealed class DirtTrace
    {
        public Watch watch;
        public IEntityEffect before;
        public int beforeRounds;
        public float cooldown, distance;
        public string colliderName;
    }
    DirtTrace traceDirt;
    readonly RaycastHit[] dirtTraceHits = new RaycastHit[24];

    void PrepareDirtTrace()
    {
        traceDirt = null;
        if (playerDirtCooldown == null || !aiEnabled || !NetworkClient.ready ||
            PlayerMultiplayer.localPlayer == null || InputManager.Instance == null) return;
        var gm = GameManager.Instance;
        if (gm == null || gm.PlayerActivate == null || gm.PlayerActivate.CurrentMode != PlayerActivateModes.Steal ||
            gm.MainCamera == null || gm.PlayerEffectManager == null || gm.PlayerEffectManager.HasReadySpell ||
            gm.PlayerMouseLook == null || gm.PlayerMouseLook.cursorActive) return;
        // InputManager polls later than this early Update. Take a small
        // allocation-free before-snapshot while aiming in Steal mode, then
        // log/act only if input or the native cooldown changed by LateUpdate.
        // Match the native nearest non-self hit; never trace through walls.
        var view = gm.MainCamera.transform;
        RaycastHit chosen = default(RaycastHit);
        int count = Physics.RaycastNonAlloc(view.position, view.forward, dirtTraceHits, 5f, Physics.AllLayers);
        var hits = count == dirtTraceHits.Length
            ? Physics.RaycastAll(view.position, view.forward, 5f, Physics.AllLayers) : dirtTraceHits;
        if (hits != dirtTraceHits) count = hits.Length;
        for (int i = 0; i < count; ++i)
        {
            var hit = hits[i];
            if (hit.collider == gm.PlayerController) continue;
            if (chosen.collider == null || hit.distance < chosen.distance) chosen = hit;
        }
        if (chosen.collider == null) return;
        var id = chosen.collider.GetComponentInParent<NetworkIdentity>();
        if (id == null || id.netId == 0 || id.GetComponent<DynamicEnemyAuthority>() == null) return;
        Observe(id);
        if (!watches.TryGetValue(id.gameObject.GetInstanceID(), out var w)) return;
        var before = FindDirtEffect(w.manager);
        traceDirt = new DirtTrace { watch = w, before = before, beforeRounds = before != null ? before.RoundsRemaining : -1,
            cooldown = (float)playerDirtCooldown.GetValue(null), distance = chosen.distance, colliderName = chosen.collider.name };
    }

    void FinishDirtTrace()
    {
        var trace = traceDirt;
        traceDirt = null;
        if (trace == null || trace.watch == null || trace.watch.id == null ||
            playerDirtCooldown == null) return;
        var w = trace.watch;
        bool attempted = (float)playerDirtCooldown.GetValue(null) != trace.cooldown;
        if (!attempted && (InputManager.Instance == null ||
            !InputManager.Instance.ActionStarted(InputManager.Actions.ActivateCenterObject))) return;
        Debug.Log($"[MPBlind2] Dirt click victim={w.id.netId} sim={Simulates(w.id)} hit={trace.colliderName} distance={trace.distance:F2} previousRounds={trace.beforeRounds}");
        var after = FindDirtEffect(w.manager);
        bool increased = after != null && after.RoundsRemaining > 0 &&
            (!ReferenceEquals(after, trace.before) || after.RoundsRemaining > trace.beforeRounds);
        bool confirmed = w.confirmedDirtFrame == Time.frameCount;
        Debug.Log($"[MPBlind2] Dirt click result victim={w.id.netId} attempted={attempted} acceptedBundle={increased} callback={confirmed} rounds={(after != null ? after.RoundsRemaining : -1)} sight={w.senses.SightRadius:F2}");
        if (!attempted || !increased || confirmed) return;
        // Adopt the accepted native effect if the ordinary event was missed.
        // Matching the native cooldown + exact victim + newly added duration
        // is the success evidence; the real player's roll has already happened.
        if (w.blind != after.ParentBundle)
        {
            bool old = replaying;
            replaying = true;
            try { Assigned(w, after.ParentBundle); }
            finally { replaying = old; }
        }
        ReportAcceptedDirt(w, after, GameManager.Instance.PlayerEntityBehaviour, true);
    }

    // DFU skips the automatic per-frame callback on ended effects. Dispatch
    // the installed implementation directly only for targets it can read.
    void Hearing(Watch w)
    {
        var senses = w.senses;
        // Keep the installed native sight limit active for dirt until the
        // bundle actually expires; observer/authority reinitialization may
        // restore the public radius before the next sensing update.
        if (w.blind.bundleType == BundleTypes.None && w.blind.name == "Blind" &&
            w.blindedSight > 0 && senses.SightRadius > w.blindedSight)
            senses.SightRadius = w.blindedSight;
        var original = senses.Target;
        if (original == null || w.blind.liveEffects.Count == 0) return;
        var peer = original.GetComponentInParent<PlayerMultiplayer>();
        if (peer != null && !peer.isLocalPlayer)
        {
            if (w.blind.bundleType == BundleTypes.None && w.blind.name == "Blind" &&
                dirtStates.TryGetValue(w.id.netId, out var state) && RemainingDirt(state) >= 0)
                RemoteDirtHearing(w, peer, state);
            else
                senses.HearingRadius = w.hearing; // existing spell/MU path unchanged
            return;
        }
        var body = peer == null ? original : GameManager.Instance.PlayerEntityBehaviour;
        if (body == null || body.Entity == null || body.GetComponent<CharacterController>() == null ||
            (body.EntityType == EntityTypes.Player ? body.GetComponent<PlayerMotor>() == null :
                body.GetComponent<EnemyMotor>() == null)) return;
        try
        {
            TargetSlot.SetValue(senses, body);
            w.blind.liveEffects[0].ConstantEffect();
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[MPBlind] Native hearing callback unavailable. " + ex.Message);
            senses.HearingRadius = w.hearing;
            w.skipHearing = true;
        }
        finally
        {
            // Keep a deliberate target loss made by Penwick.
            if (senses != null && senses.Target == body) TargetSlot.SetValue(senses, original);
        }
    }

    bool Eligible(NetworkIdentity id)
    {
        if (id == null || id.GetComponent<DynamicEnemyAuthority>() == null) return false;
        var body = id.GetComponent<DaggerfallEntityBehaviour>();
        return body != null && body.Entity is EnemyEntity e && e.CurrentHealth > 0 &&
            (eligible == null || eligible.Contains((MobileTypes)e.MobileEnemy.ID));
    }

    static bool InArea(NetworkIdentity enemy, NetworkIdentity player)
    {
        if (enemy == null || player == null) return false;
        var world = enemy.GetComponent<EnemyWorldPosition>();
        var pos = player.GetComponent<PositionMultiplayer>();
        var pm = player.GetComponent<PlayerMultiplayer>();
        if (world == null || pm == null || pm.LifeState != PlayerMultiplayer.MultiplayerLifeState.Alive ||
            pos == null || !pos.EnemyInterestLocationKnown || !world.MatchesPlayerContext(pos)) return false;
        if (world.isDungeonSpawn)
            return pos.EnemyInterestState == PositionMultiplayer.PartyLocationState.DungeonInterior &&
                !string.IsNullOrEmpty(world.PresentationDungeonInstanceId) &&
                world.PresentationDungeonInstanceId == pos.EnemyInterestDungeonId;
        return true;
    }

    static bool Near(NetworkIdentity a, NetworkIdentity b)
    {
        Vector3 d = a.transform.position - b.transform.position;
        if (d.sqrMagnitude <= 8f * 8f) return true;
        var world = a.GetComponent<EnemyWorldPosition>();
        var pos = b.GetComponent<PositionMultiplayer>();
        if (world == null || world.isInteriorSpawn || world.isDungeonSpawn || pos == null || Mathf.Abs(d.y) > 8f) return false;
        double dx = (double)world.worldX - pos.x, dz = (double)world.worldZ - pos.z;
        return dx * dx + dz * dz <= 320.0 * 320.0;
    }

    bool MaySimulate(NetworkIdentity source, NetworkConnectionToClient sender, bool local)
    {
        return Eligible(source) && (local ? Simulates(source) :
            sender != null && sender.identity != null && source.connectionToClient == sender);
    }

    static bool Rate(Dictionary<uint, float> times, uint id, float delay)
    {
        if (times.TryGetValue(id, out float until) && Time.time < until) return false;
        times[id] = Time.time + delay;
        return true;
    }

    IEntityEffect FindDirtEffect(EntityEffectManager manager)
    {
        if (manager == null || blindType == null || manager.EffectCount == 0) return null;
        foreach (var bundle in manager.EffectBundles)
        {
            // Blind may also be cast as a spell; don't merge dirt into it.
            if (bundle == null || bundle.bundleType != BundleTypes.None ||
                bundle.name != "Blind" || bundle.liveEffects == null) continue;
            var effect = bundle.liveEffects.Find(e => e != null && e.GetType() == blindType);
            if (effect != null) return effect;
        }
        return null;
    }

    bool DirtImmune(EnemyEntity enemy)
    {
        var immune = blindType?.GetField("Immune", Static)?.GetValue(null) as HashSet<MobileTypes>;
        return immune != null && immune.Contains((MobileTypes)enemy.MobileEnemy.ID);
    }

    void RejectDirt(DirtHit hit, string reason)
    {
        Debug.LogWarning($"[MPBlind] Dirt rejected victim={hit.victim} sourceEnemy={hit.source}: {reason}");
    }

    void RouteHit(NetworkConnectionToClient sender, DirtHit hit, bool local)
    {
        if (!NetworkServer.active) return;
        if ((!local && (sender == null || sender.identity == null || !sender.isReady)) ||
            hit.rounds <= 0 || hit.rounds > 4096 ||
            !NetworkServer.spawned.TryGetValue(hit.victim, out var victim) ||
            victim == null || victim.GetComponent<DynamicEnemyAuthority>() == null)
        {
            RejectDirt(hit, "sender, duration or victim invalid");
            return;
        }
        var b = victim.GetComponent<DaggerfallEntityBehaviour>();
        if (b == null || !(b.Entity is EnemyEntity enemy) || enemy.CurrentHealth <= 0 ||
            DirtImmune(enemy) || (enemy.Team == MobileTeams.PlayerAlly && hit.source == 0))
        {
            RejectDirt(hit, "victim dead, immune, allied or unavailable");
            return;
        }
        if (hit.source == 0)
        {
            if (sender == null || sender.identity == null || !sender.isReady)
            {
                RejectDirt(hit, "missing player sender");
                return;
            }
            // Native input already checked the click/range/facing/equipment and
            // succeeded. Validate sender and victim world location/distance
            // independently of Mirror observers (retained replicas can have
            // a stale observer list at ownership/terrain handoffs).
            if (!InArea(victim, sender.identity))
            {
                var pos = sender.identity.GetComponent<PositionMultiplayer>();
                var world = victim.GetComponent<EnemyWorldPosition>();
                RejectDirt(hit, $"player/enemy contexts differ known={pos?.EnemyInterestLocationKnown} playerContext={pos?.EnemyInterestState} playerDungeon={pos?.EnemyInterestDungeonId} enemyDungeon={world?.PresentationDungeonInstanceId} enemyInterior={world?.isInteriorSpawn}");
                return;
            }
            if (!Near(victim, sender.identity))
            {
                var pos = sender.identity.GetComponent<PositionMultiplayer>();
                var world = victim.GetComponent<EnemyWorldPosition>();
                RejectDirt(hit, $"player/enemy too far apart unityDistance={Vector3.Distance(victim.transform.position, sender.identity.transform.position):F2} playerDF={pos?.x}/{pos?.z} enemyDF={world?.worldX}/{world?.worldZ}");
                return;
            }
            if (!Rate(nextThrow, sender.identity.netId, .35f))
            {
                RejectDirt(hit, "player throw rate");
                return;
            }
            hit.origin = sender.identity.netId;
        }
        else
        {
            if (!NetworkServer.spawned.TryGetValue(hit.source, out var src) ||
                !MaySimulate(src, sender, local) || !Near(src, victim) ||
                !EnemyWorldPosition.CanInteract(src.gameObject, victim.gameObject) ||
                !Rate(nextThrow, hit.source, 1f))
            {
                RejectDirt(hit, "source enemy owner, range, context or rate");
                return;
            }
            hit.origin = sender?.identity != null ? sender.identity.netId : 0;
        }
        // Never trust a client-supplied sequence or handoff bit.
        hit.sequence = ++nextDirtSequence;
        if (hit.sequence == 0) hit.sequence = ++nextDirtSequence;
        hit.handoff = false;

        var owner = victim.connectionToClient;
        var state = RememberDirt(hit);
        state.lastOwner = owner;
        state.ownerKnown = owner == null || owner == NetworkServer.localConnection || owner.isReady;
        // Local source callback already assigned the Blind effect natively.
        if (local)
        {
            state.appliedSequence = hit.sequence;
            state.wasSimulator = Simulates(victim);
        }
        // Server/host may be the simulator, even when it didn't throw.
        if (!local && running && Simulates(victim)) ApplyDirtStatus(victim, state, true);

        // Always deliver to the actual authority, not just whichever peers
        // are currently in the observer list. Other peers store duration only.
        if (owner != null && owner != NetworkServer.localConnection && owner.isReady)
            owner.Send(hit);
        foreach (var peer in victim.observers.Values)
            if (peer != null && peer.isReady && peer != NetworkServer.localConnection && peer != owner)
                peer.Send(hit);
        // An originating non-owner could be absent from observers during
        // a transition; acknowledge its locally accepted effect as metadata.
        if (!local && sender != NetworkServer.localConnection && sender != owner &&
            !victim.observers.ContainsKey(sender.connectionId))
            sender.Send(hit);
        Debug.Log($"[MPBlind] Dirt routed victim={hit.victim} sourceEnemy={hit.source} origin={hit.origin} ownerConn={owner?.connectionId} sequence={hit.sequence} rounds={hit.rounds}");
    }

    DirtState RememberDirt(DirtHit hit)
    {
        if (dirtStates.TryGetValue(hit.victim, out var previous) &&
            previous.hit.sequence >= hit.sequence)
            return previous; // no duration extension for duplicate/handoff packets
        var state = new DirtState { hit = hit, atRound = DirtRound };
        dirtStates[hit.victim] = state;
        return state;
    }

    void ReceiveHit(DirtHit hit)
    {
        if (hit.sequence == 0 || hit.rounds < 0 || hit.rounds > 4096) return;
        var state = RememberDirt(hit);
        if (state.hit.sequence != hit.sequence) return;
        var spawned = NetworkServer.active ? NetworkServer.spawned : NetworkClient.spawned;
        if (!spawned.TryGetValue(hit.victim, out var id) || id == null) return;
        Debug.Log($"[MPBlind2] Dirt packet victim={hit.victim} sequence={hit.sequence} remaining={hit.rounds} simulator={Simulates(id)} ownerFlag={id.hasAuthority} origin={hit.origin} handoff={hit.handoff}");
        // An acknowledgement to the player that already executed native
        // input must not run a second throw or extend its local effect.
        var local = PlayerMultiplayer.localPlayer;
        if (local != null && hit.origin != 0 && hit.origin == local.netId && !hit.handoff)
        {
            state.appliedSequence = hit.sequence;
            state.wasSimulator = Simulates(id);
        }
        if (running && Simulates(id) && state.appliedSequence != hit.sequence)
            ApplyDirtStatus(id, state, !hit.handoff);
        else
            ServiceDirt(id, state);
    }

    void ServiceDirt(NetworkIdentity id, DirtState state)
    {
        if (id == null || id.netId == 0 || RemainingDirt(state) < 0) return;
        if (NetworkServer.active)
        {
            var owner = id.connectionToClient;
            if (!state.ownerKnown || state.lastOwner != owner)
            {
                state.lastOwner = owner;
                if (owner != null && owner != NetworkServer.localConnection && !owner.isReady)
                {
                    state.ownerKnown = false;
                    return; // Retry when this owner becomes ready.
                }
                state.ownerKnown = true;
                var notice = state.hit;
                notice.handoff = true;
                notice.rounds = RemainingDirt(state);
                // The new authority might not have observed the original hit.
                if (owner != null && owner != NetworkServer.localConnection && owner.isReady)
                    owner.Send(notice);
                Debug.Log($"[MPBlind] Dirt handoff victim={id.netId} newOwnerConn={owner?.connectionId} rounds={notice.rounds}");
            }
        }
        if (!running) return;
        bool simulator = Simulates(id);
        if (!simulator)
        {
            state.wasSimulator = false;
            return;
        }
        // A previous simulator/source may reacquire the actor if ownership
        // changes. Only supplement a missing effect; never replay impact.
        if (!state.wasSimulator && state.appliedSequence == state.hit.sequence &&
            FindDirtEffect(id.GetComponent<EntityEffectManager>()) == null)
        {
            state.appliedSequence = 0;
            state.applyFailures = 0;
            state.nextAttempt = 0;
        }
        state.wasSimulator = true;
        if (state.appliedSequence != state.hit.sequence) ApplyDirtStatus(id, state);
    }

    void ApplyDirtStatus(NetworkIdentity id, DirtState state, bool fresh = false)
    {
        if (id == null || state.appliedSequence == state.hit.sequence || !Simulates(id) ||
            Time.unscaledTime < state.nextAttempt) return;
        int remaining = RemainingDirt(state);
        if (remaining < 0) return;
        var body = id.GetComponent<DaggerfallEntityBehaviour>();
        if (body == null || !(body.Entity is EnemyEntity enemy) || enemy.CurrentHealth <= 0 || DirtImmune(enemy)) return;
        var authority = id.GetComponent<DynamicEnemyAuthority>();
        if (authority != null) authority.WakeObserverRuntime();
        Observe(id);
        if (!watches.TryGetValue(id.gameObject.GetInstanceID(), out var w) || w.manager == null ||
            w.manager.EntityBehaviour == null || w.manager.EntityBehaviour.Entity == null) return;

        // Mark before AssignBundle: the callback is synchronous and must not
        // produce another DirtHit. The original source may already have it.
        state.appliedSequence = state.hit.sequence;
        state.wasSimulator = true;
        var existing = FindDirtEffect(w.manager);
        if (existing != null)
        {
            existing.RoundsRemaining = Mathf.Max(existing.RoundsRemaining, remaining);
            if (w.blind != existing.ParentBundle)
            {
                bool wasReplaying = replaying;
                replaying = true;
                try { Assigned(w, existing.ParentBundle); }
                finally { replaying = wasReplaying; }
            }
            Debug.Log($"[MPBlind] Dirt authority already active victim={id.netId} sequence={state.hit.sequence} rounds={existing.RoundsRemaining} sight={w.senses.SightRadius}");
            return;
        }

        bool oldReplaying = replaying;
        replaying = true;
        try
        {
            // On the initial remote hit only, try the native accepted-hit
            // routine on the actual simulator to retain impact/knockback.
            // It does not roll for success again. Do not replay on a handoff.
            // A missing caster proxy or inactive visual can never prevent the
            // status itself: if necessary, install only the accepted Blind.
            if (fresh && !state.hit.handoff && state.applyFailures == 0)
            {
                try
                {
                    uint actor = state.hit.source == 0 ? state.hit.origin : state.hit.source;
                    var spawned = NetworkServer.active ? NetworkServer.spawned : NetworkClient.spawned;
                    DaggerfallEntityBehaviour caster = null;
                    if (spawned.TryGetValue(actor, out var from) && from != null)
                        caster = from.GetComponent<DaggerfallEntityBehaviour>();
                    apply.Invoke(null, new object[] { caster, body });
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[MPBlind] Native dirt visual unavailable; applying status directly: " +
                        (ex.InnerException ?? ex).Message);
                }
                var native = FindDirtEffect(w.manager);
                if (native != null)
                {
                    native.RoundsRemaining = remaining;
                    if (w.blind != native.ParentBundle) Assigned(w, native.ParentBundle);
                    Debug.Log($"[MPBlind] Dirt authority applied victim={id.netId} sequence={state.hit.sequence} rounds={native.RoundsRemaining} sight={w.senses.SightRadius} nativeImpact=true");
                    return;
                }
            }

            // Recreate just the accepted mod status, with its remaining duration.
            // No remote player shell or another success roll is necessary.
            // A new bundle ticks once on assignment; compensate one round.
            var duration = BaseEntityEffect.SetEffectDuration(BaseEntityEffect.DefaultEffectSettings(), remaining + 1, 0, 1);
            var settings = new EffectBundleSettings
            {
                Name = "Blind", BundleType = BundleTypes.None,
                ElementType = ElementTypes.None, Version = EntityEffectBroker.CurrentSpellVersion,
                Effects = new[] { new EffectEntry("Blind", duration) }
            };
            w.manager.AssignBundle(new EntityEffectBundle(settings),
                AssignBundleFlags.BypassChance | AssignBundleFlags.BypassSavingThrows);
            var active = FindDirtEffect(w.manager);
            if (active == null)
            {
                Debug.LogWarning($"[MPBlind] Dirt authority effect missing victim={id.netId} sequence={state.hit.sequence}");
                RetryDirtStatus(state);
            }
            else
            {
                if (w.blind != active.ParentBundle) Assigned(w, active.ParentBundle);
                Debug.Log($"[MPBlind] Dirt authority applied victim={id.netId} sequence={state.hit.sequence} rounds={active.RoundsRemaining} sight={w.senses.SightRadius}");
            }
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
            if (FindDirtEffect(w.manager) == null) RetryDirtStatus(state);
        }
        finally { replaying = oldReplaying; }
    }

    static void RetryDirtStatus(DirtState state)
    {
        if (++state.applyFailures >= 3) return;
        state.appliedSequence = 0;
        state.nextAttempt = Time.unscaledTime + .25f;
    }

    // Penwick's installed Blind.ConstantEffect needs the target's real
    // PlayerMotor, gear, stats and CharacterController. These don't exist
    // on remote PlayerMultiplayer shells. TEST1 left full hearing enabled for
    // such targets, allowing an otherwise blinded enemy to track them.
    public struct DirtHearingProbe : NetworkMessage
    {
        public uint victim, target, sequence, query;
        public float baseline;
    }

    public struct DirtHearingReply : NetworkMessage
    {
        public uint victim, target, sequence, query;
        public float radius;
        public bool dropped;
    }

    sealed class DirtHearingSample
    {
        public DirtHearingProbe probe;
        public IEntityEffect evaluator;
        public float until, nextReport;
        public bool dropped;
    }
    readonly Dictionary<uint, DirtHearingSample> dirtHearingSamples = new Dictionary<uint, DirtHearingSample>();
    readonly List<uint> expiredHearing = new List<uint>();

    static bool ValidRadius(float radius)
    {
        return !float.IsNaN(radius) && !float.IsInfinity(radius) && radius >= 0f && radius <= 512f;
    }

    void RemoteDirtHearing(Watch w, PlayerMultiplayer target, DirtState state)
    {
        if (w.remoteHearingTarget != target.netId || w.remoteHearingSequence != state.hit.sequence)
        {
            w.remoteHearingTarget = target.netId;
            w.remoteHearingSequence = state.hit.sequence;
            w.remoteHearingQuery = 0;
            w.remoteHearingUntil = w.nextHearingProbe = 0;
            w.remoteHearingLogged = false;
        }
        // While a response is in transit don't give the blinded enemy its
        // full unblinded hearing. Use the actual reduced sight value already
        // installed by the mod as a conservative short-lived fallback.
        w.senses.HearingRadius = w.remoteHearingUntil > 0 && Time.unscaledTime <= w.remoteHearingUntil
            ? w.remoteHearingRadius : Mathf.Min(w.hearing, w.blindedSight);
        if (!w.remoteHearingLogged)
        {
            w.remoteHearingLogged = true;
            Debug.Log($"[MPBlind2] Remote target hearing victim={w.id.netId} target={target.netId} sight={w.senses.SightRadius:F2} baseline={w.hearing:F2} fallback={w.senses.HearingRadius:F2}");
        }
        if (Time.unscaledTime < w.nextHearingProbe || !ValidRadius(w.hearing)) return;
        w.nextHearingProbe = Time.unscaledTime + .25f;
        uint query = ++state.query;
        if (query == 0) query = ++state.query;
        var probe = new DirtHearingProbe { victim = w.id.netId, target = target.netId,
            sequence = state.hit.sequence, query = query, baseline = w.hearing };
        if (NetworkServer.active) RouteDirtHearingProbe(NetworkServer.localConnection, probe, true);
        else if (NetworkClient.ready) NetworkClient.Send(probe);
    }

    void RouteDirtHearingProbe(NetworkConnectionToClient sender, DirtHearingProbe probe, bool local)
    {
        if (!NetworkServer.active || probe.query == 0 || !ValidRadius(probe.baseline) ||
            !dirtStates.TryGetValue(probe.victim, out var state) || state.hit.sequence != probe.sequence ||
            RemainingDirt(state) < 0 ||
            !NetworkServer.spawned.TryGetValue(probe.victim, out var enemy) || enemy == null ||
            !NetworkServer.spawned.TryGetValue(probe.target, out var target) || target == null ||
            (local ? !Simulates(enemy) : sender == null || !sender.isReady || enemy.connectionToClient != sender) ||
            !InArea(enemy, target) || target.connectionToClient == null || !target.connectionToClient.isReady) return;
        if (Time.unscaledTime < state.serverProbeAt && state.serverHearingOwner == enemy.connectionToClient &&
            state.serverTarget == probe.target) return;
        state.serverProbeAt = Time.unscaledTime + .18f;
        state.serverQuery = probe.query;
        state.serverTarget = probe.target;
        state.serverHearingOwner = enemy.connectionToClient;
        state.serverQueryUntil = Time.unscaledTime + 1.5f;
        state.serverReplyAt = 0;
        if (target.connectionToClient == NetworkServer.localConnection) ReceiveDirtHearingProbe(probe);
        else target.connectionToClient.Send(probe);
    }

    void ReceiveDirtHearingProbe(DirtHearingProbe probe)
    {
        if (!running || !useHearing || NativeEffectManager == null || nativeOriginalHearing == null ||
            !ValidRadius(probe.baseline) || !NetworkClient.ready) return;
        var local = PlayerMultiplayer.localPlayer;
        if (local == null || local.netId != probe.target ||
            local.LifeState != PlayerMultiplayer.MultiplayerLifeState.Alive ||
            !NetworkClient.spawned.TryGetValue(probe.victim, out var id) || id == null ||
            Simulates(id) || id.GetComponent<DynamicEnemyAuthority>() == null) return;
        if (!dirtHearingSamples.TryGetValue(probe.victim, out var sample) ||
            sample.probe.sequence != probe.sequence)
        {
            // Detached native effect instance: it is *not* installed into
            // the replica's bundle manager, Start/End are never called, and
            // there is no second success roll, damage or impact.
            IEntityEffect effect;
            try { effect = GameManager.Instance.EntityEffectBroker.InstantiateEffect("Blind", BaseEntityEffect.DefaultEffectSettings()); }
            catch (Exception ex)
            {
                Debug.LogWarning("[MPBlind2] Could not instantiate detached native hearing sample: " + ex.Message);
                return;
            }
            if (effect == null || effect.GetType() != blindType) return;
            sample = new DirtHearingSample { evaluator = effect };
            dirtHearingSamples[probe.victim] = sample;
        }
        if (sample.probe.query != probe.query) sample.dropped = false;
        sample.probe = probe;
        sample.until = Time.unscaledTime + .65f;
    }

    void ServiceDirtHearingSamples()
    {
        if (dirtHearingSamples.Count == 0) return;
        if (!useHearing || NativeEffectManager == null || nativeOriginalHearing == null)
        {
            dirtHearingSamples.Clear();
            return;
        }
        expiredHearing.Clear();
        foreach (var pair in dirtHearingSamples)
        {
            var sample = pair.Value;
            if (sample.until < Time.unscaledTime || !NetworkClient.ready ||
                !NetworkClient.spawned.TryGetValue(pair.Key, out var id) || id == null || Simulates(id))
            {
                expiredHearing.Add(pair.Key);
                continue;
            }
            if (sample.dropped) continue;
            var gm = GameManager.Instance;
            var local = PlayerMultiplayer.localPlayer;
            var body = gm != null ? gm.PlayerEntityBehaviour : null;
            var manager = id.GetComponent<EntityEffectManager>();
            var senses = id.GetComponent<EnemySenses>();
            if (local == null || local.netId != sample.probe.target ||
                local.LifeState != PlayerMultiplayer.MultiplayerLifeState.Alive ||
                body == null || body.Entity == null || body.GetComponent<CharacterController>() == null ||
                body.GetComponent<PlayerMotor>() == null || manager == null || senses == null ||
                manager.EntityBehaviour == null || !(manager.EntityBehaviour.Entity is EnemyEntity) ||
                !EnemyWorldPosition.CanInteract(id.gameObject, body.gameObject))
            {
                expiredHearing.Add(pair.Key);
                continue;
            }

            // Evaluate the installed native callback against the real player
            // once per rendered frame (including its original loss-of-target
            // chance). Restore every touched field immediately on the disabled
            // observer AI. Only its current owner may commit these results.
            var savedTarget = senses.Target;
            bool savedDetected = senses.DetectedTarget;
            float savedHearing = senses.HearingRadius;
            float sampledRadius = savedHearing;
            bool dropped = false, succeeded = false;
            try
            {
                NativeEffectManager.SetValue(sample.evaluator, manager);
                nativeOriginalHearing.SetValue(sample.evaluator, sample.probe.baseline);
                TargetSlot.SetValue(senses, body);
                senses.HearingRadius = sample.probe.baseline;
                sample.evaluator.ConstantEffect();
                sampledRadius = senses.HearingRadius;
                dropped = senses.Target == null;
                succeeded = ValidRadius(sampledRadius);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MPBlind2] Native remote hearing sample failed: " + (ex.InnerException ?? ex).Message);
                expiredHearing.Add(pair.Key);
            }
            finally
            {
                TargetSlot.SetValue(senses, savedTarget);
                senses.DetectedTarget = savedDetected;
                senses.HearingRadius = savedHearing;
            }
            if (!succeeded || (!dropped && Time.unscaledTime < sample.nextReport)) continue;
            sample.dropped = dropped;
            sample.nextReport = Time.unscaledTime + .20f;
            var reply = new DirtHearingReply { victim = pair.Key, target = sample.probe.target,
                sequence = sample.probe.sequence, query = sample.probe.query, radius = sampledRadius, dropped = dropped };
            if (NetworkServer.active) RouteDirtHearingReply(NetworkServer.localConnection, reply);
            else NetworkClient.Send(reply);
        }
        foreach (var key in expiredHearing) dirtHearingSamples.Remove(key);
    }

    void RouteDirtHearingReply(NetworkConnectionToClient sender, DirtHearingReply reply)
    {
        if (sender == null || !sender.isReady || sender.identity == null || sender.identity.netId != reply.target ||
            !ValidRadius(reply.radius) || !dirtStates.TryGetValue(reply.victim, out var state) ||
            state.hit.sequence != reply.sequence || RemainingDirt(state) < 0 ||
            state.serverTarget != reply.target || reply.query == 0 || reply.query > state.serverQuery ||
            state.serverQuery - reply.query > 2 || Time.unscaledTime > state.serverQueryUntil ||
            !NetworkServer.spawned.TryGetValue(reply.victim, out var enemy) || enemy == null ||
            enemy.connectionToClient != state.serverHearingOwner || !InArea(enemy, sender.identity)) return;
        if (!reply.dropped && Time.unscaledTime < state.serverReplyAt) return;
        state.serverReplyAt = Time.unscaledTime + .12f;
        if (reply.dropped) state.serverQueryUntil = 0; // one loss decision per query
        var owner = enemy.connectionToClient;
        if (owner == null || owner == NetworkServer.localConnection) ReceiveDirtHearingReply(reply);
        else if (owner.isReady) owner.Send(reply);
    }

    void ReceiveDirtHearingReply(DirtHearingReply reply)
    {
        if (!running || !ValidRadius(reply.radius) ||
            !dirtStates.TryGetValue(reply.victim, out var state) || state.hit.sequence != reply.sequence ||
            RemainingDirt(state) < 0 || reply.query == 0 || reply.query > state.query ||
            state.query - reply.query > 2) return;
        var spawned = NetworkServer.active ? NetworkServer.spawned : NetworkClient.spawned;
        if (!spawned.TryGetValue(reply.victim, out var id) || id == null || !Simulates(id) ||
            !watches.TryGetValue(id.gameObject.GetInstanceID(), out var w) || w.senses == null || w.blind == null ||
            w.blind.bundleType != BundleTypes.None || w.blind.name != "Blind" ||
            w.remoteHearingTarget != reply.target || w.remoteHearingSequence != reply.sequence ||
            reply.query < w.remoteHearingQuery) return;
        var target = w.senses.Target != null ? w.senses.Target.GetComponentInParent<PlayerMultiplayer>() : null;
        if (target == null || target.netId != reply.target) return;
        if (reply.radius > Mathf.Max(8f, w.hearing * 2f)) return;
        bool first = w.remoteHearingQuery == 0;
        w.remoteHearingQuery = reply.query;
        w.remoteHearingRadius = reply.radius;
        w.remoteHearingUntil = Time.unscaledTime + .65f;
        w.senses.HearingRadius = reply.radius;
        if (reply.dropped)
        {
            // The real target peer observed a native loss of target. It is
            // committed only by the simulator while this is still the target.
            TargetSlot.SetValue(w.senses, null);
            w.senses.DetectedTarget = false;
            w.senses.HearingRadius = w.hearing;
            w.remoteHearingTarget = 0;
        }
        if (first || reply.dropped)
            Debug.Log($"[MPBlind2] Native remote hearing applied victim={reply.victim} target={reply.target} sight={w.senses.SightRadius:F2} radius={reply.radius:F2} dropped={reply.dropped}");
    }

    void RouteSight(NetworkConnectionToClient sender, DirtSight msg, bool local)
    {
        if (!NetworkServer.active || !NetworkServer.spawned.TryGetValue(msg.source, out var src) ||
            !NetworkServer.spawned.TryGetValue(msg.player, out var receiver) ||
            !MaySimulate(src, sender, local) || !InArea(src, receiver) || !Near(src, receiver)) return;
        var peer = receiver.connectionToClient;
        var senses = src.GetComponent<EnemySenses>();
        if (peer == null || !peer.isReady || senses == null ||
            (senses.targetNetId != 0 && senses.targetNetId != msg.player) ||
            !Rate(nextVictimAttempt, msg.source, .2f)) return;
        if (peer == NetworkServer.localConnection) ReceiveSight(msg);
        else peer.Send(msg);
    }

    void ReceiveSight(DirtSight msg)
    {
        var local = PlayerMultiplayer.localPlayer;
        if (!running || !aiEnabled || local == null || local.netId != msg.player ||
            local.LifeState != PlayerMultiplayer.MultiplayerLifeState.Alive ||
            !NetworkClient.spawned.TryGetValue(msg.source, out var src) || !Eligible(src)) return;
        if (!EnemyWorldPosition.CanInteract(src.gameObject, GameManager.Instance.PlayerObject)) return;
        Observe(src);
        if (!watches.TryGetValue(src.gameObject.GetInstanceID(), out var w)) return;
        w.authorizedUntil = scanUntil = Time.time + .6f;
    }

    struct SavedTarget
    {
        public EnemySenses senses;
        public DaggerfallEntityBehaviour body;
        public bool visible;
    }
    readonly List<SavedTarget> mapped = new List<SavedTarget>();

    // Run the mod's complete choice, cooldown, facing, skill and effect
    // logic synchronously against a view restricted to this machine.
    void RunNativeScan()
    {
        var local = PlayerMultiplayer.localPlayer;
        var real = GameManager.Instance.PlayerEntityBehaviour;
        if (real == null || local == null || local.LifeState != PlayerMultiplayer.MultiplayerLifeState.Alive) return;
        mapped.Clear();
        try
        {
            var list = nearby.Invoke(null, new object[] { Type.Missing }) as List<DaggerfallEntityBehaviour>;
            if (list == null) return;
            foreach (var actor in list)
            {
                if (actor == null) continue;
                var senses = actor.GetComponent<EnemySenses>();
                if (senses == null) continue;
                var current = senses.Target;
                bool visible = senses.TargetInSight;
                bool grant = watches.TryGetValue(actor.gameObject.GetInstanceID(), out var w) &&
                    w.id != null && !Simulates(w.id) && Time.time < w.authorizedUntil;
                if (!grant && (!visible || current == null)) continue;
                mapped.Add(new SavedTarget { senses = senses, body = current, visible = visible });
                DaggerfallEntityBehaviour mappedBody = null;
                if (w != null && w.id != null && EnemyWorldPosition.CanInteract(actor.gameObject, real.gameObject))
                {
                    if (grant) mappedBody = real;
                    else if (Simulates(w.id))
                    {
                        var proxy = current.GetComponentInParent<PlayerMultiplayer>();
                        if (proxy == local || current == real) mappedBody = real;
                        else if (proxy == null && current.Entity is EnemyEntity &&
                            EnemyWorldPosition.CanInteract(actor.gameObject, current.gameObject)) mappedBody = current;
                    }
                }
                TargetSlot.SetValue(senses, mappedBody);
                SightSlot.SetValue(senses, mappedBody != null);
            }
            float prior = FastTest ? float.NegativeInfinity : savedCooldown;
            cooldown.SetValue(null, prior);
            playerReceivedBlind = false;
            var manager = real.GetComponent<EntityEffectManager>();
            if (manager != null) manager.OnAssignBundle += RecordLocalBlind;
            try { scan.Invoke(null, null); }
            finally { if (manager != null) manager.OnAssignBundle -= RecordLocalBlind; }
            float after = (float)cooldown.GetValue(null);
            if (after != prior)
            {
                savedCooldown = after;
                if (FastTest) nextAI = Time.time + 10f;
                attempts++;
                if (playerReceivedBlind) appliedToPlayer++;
                Debug.Log($"[MPBlind] Native attempt on peer={local.netId} attempt={attempts} " +
                    $"playerBlindBundle={playerReceivedBlind} fastTest={FastTest} t={Time.time:F1}");
            }
        }
        catch (Exception ex)
        {
            scanFailed = true;
            Debug.LogException(ex.InnerException ?? ex);
        }
        finally
        {
            cooldown.SetValue(null, float.PositiveInfinity);
            for (int i = mapped.Count - 1; i >= 0; --i)
            {
                var old = mapped[i];
                if (old.senses == null) continue;
                TargetSlot.SetValue(old.senses, old.body);
                SightSlot.SetValue(old.senses, old.visible);
            }
            mapped.Clear();
        }
    }

    // Sample both ownership cases. Only forward movement for non-owners.
    FieldInfo bootField, diversionSetting;
    MethodInfo makeTarget, diversion;
    uint trickGeneration;
    Transform pebble;
    EnemyMotor kick;
    float beforeKick;
    Vector3 oldDirection;
    bool kickSent;
    public struct BootReaction : NetworkMessage { public uint victim; }
    readonly Dictionary<uint, float> bootTimes = new Dictionary<uint, float>();
    static readonly MethodInfo playHurt = typeof(EnemyMotor).GetMethod("PlayNetworkHurtAnimationLocal",
        BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);

    // Observer cosmetics only. The simulator handles its own Hurt state
    // during the motor's normal knockback movement.
    void RelayBoot(NetworkConnectionToClient sender, BootReaction msg)
    {
        if (sender == null || !sender.isReady || sender.identity == null ||
            !NetworkServer.spawned.TryGetValue(msg.victim, out var id) || id == null ||
            id.GetComponent<DynamicEnemyAuthority>() == null ||
            (sender != NetworkServer.localConnection && !id.observers.ContainsKey(sender.connectionId)) ||
            !InArea(id, sender.identity) || !Near(id, sender.identity) ||
            !Rate(bootTimes, sender.identity.netId, .25f)) return;
        if (NetworkClient.ready) ReceiveBoot(msg);
        foreach (var peer in id.observers.Values)
            if (peer != null && peer.isReady && peer != NetworkServer.localConnection)
                peer.Send(msg);
    }

    void ReceiveBoot(BootReaction msg)
    {
        if (!running || !NetworkClient.spawned.TryGetValue(msg.victim, out var id) || id == null ||
            Simulates(id) || !id.gameObject.activeInHierarchy) return;
        var motor = id.GetComponent<EnemyMotor>();
        if (motor == null || playHurt == null) return;
        playHurt.Invoke(motor, null);
        Debug.Log($"[MPBlind] Boot reaction observer enemy={msg.victim}");
    }
    readonly Dictionary<uint, float> nextPebble = new Dictionary<uint, float>();
    public struct Pebble : NetworkMessage { public uint owner; public Vector3 offset; public string area; }
    static readonly MethodInfo serverArea = typeof(LootCatcher).GetMethod("ServerCorpseArea", Static);

    void BeginTricks(Assembly asm, Type tricks)
    {
        bootField = asm.GetType("ThePenwickPapers.ThePenwickPapersMod")?.GetField("TheBootAnimator", Static);
        diversionSetting = asm.GetType("ThePenwickPapers.Settings")?.GetField("EnableDiversion", Static);
        makeTarget = asm.GetType("ThePenwickPapers.Utility")?.GetMethod("CreateTarget", Static, null,
            new Type[] { typeof(Vector3), typeof(MobileTypes) }, null);
        diversion = tricks.GetMethod("DoDiversion", Static, null,
            new Type[] { typeof(float), typeof(DaggerfallEntityBehaviour) }, null);
    }

    void ClearTricks()
    {
        pebble = null;
        kick = null;
        kickSent = false;
        spellTimes.Clear();
        bootTimes.Clear();
        nextPebble.Clear();
        ++trickGeneration;
    }

    void PrepareTricks()
    {
        kick = null;
        if (!NetworkClient.ready || PlayerMultiplayer.localPlayer == null) return;
        var gm = GameManager.Instance;
        if (gm.PlayerMotor == null || gm.PlayerEnterExit == null) return;
        var boot = bootField?.GetValue(null) as Behaviour;
        if (boot == null || !boot.enabled) kickSent = false;
        else if (!kickSent)
        {
            var t = gm.PlayerMotor.transform;
            if (Physics.Raycast(t.position, t.forward, out RaycastHit hit, 2.3f))
            {
                var id = hit.collider.GetComponent<NetworkIdentity>();
                if (id != null && id.netId != 0 && id.GetComponent<DynamicEnemyAuthority>() != null)
                {
                    kick = id.GetComponent<EnemyMotor>();
                    if (kick != null) { beforeKick = kick.KnockbackSpeed; oldDirection = kick.KnockbackDirection; }
                }
            }
        }
    }

    void LateUpdate()
    {
        try { FinishDirtTrace(); }
        catch (Exception ex) { Debug.LogWarning("[MPBlind2] Dirt trace failed: " + (ex.InnerException ?? ex).Message); }
        try { FinishTrapInput(); }
        catch (Exception ex) { Debug.LogWarning("[MPPenwickTrap] Activation failed " + (ex.InnerException ?? ex)); }
        if (!running || GameManager.IsGamePaused || !NetworkClient.ready || PlayerMultiplayer.localPlayer == null) return;
        var motor = kick;
        kick = null;
        var gm = GameManager.Instance;
        if (motor != null && gm.PlayerMotor != null)
        {
            float power = motor.KnockbackSpeed - beforeKick;
            Vector3 direction = motor.KnockbackDirection;
            Vector3 expected = (motor.transform.position - gm.PlayerMotor.transform.position).normalized;
            if (power > 0 && power <= 30.001f && (direction - expected).sqrMagnitude < .0001f)
            {
                kickSent = true;
                var actor = motor.GetComponent<NetworkIdentity>();
                if (!Simulates(actor))
                {
                    motor.KnockbackSpeed = beforeKick;
                    motor.KnockbackDirection = oldDirection;
                    motor.RequestNetworkKnockback(power, direction);
                }
                var unit = motor.GetComponent<DaggerfallEnemy>()?.MobileUnit;
                if (actor != null && actor.netId != 0 && unit != null &&
                    unit.EnemyState != MobileStates.PrimaryAttack &&
                    power + beforeKick > 50f / PlayerSpeedChanger.classicToUnitySpeedUnitRatio)
                {
                    var reaction = new BootReaction { victim = actor.netId };
                    if (NetworkServer.active) RelayBoot(NetworkServer.localConnection, reaction);
                    else NetworkClient.Send(reaction);
                }
            }
        }
        var target = pebble;
        pebble = null;
        if (target == null || target.gameObject.activeSelf || gm.PlayerObject == null) return;
        var msg = new Pebble { owner = PlayerMultiplayer.localPlayer.netId,
            area = LootCatcher.CurrentCorpseArea(out Transform root),
            offset = target.position - gm.PlayerObject.transform.position };
        if (string.IsNullOrEmpty(msg.area)) return;
        if (NetworkServer.active) RelayPebble(NetworkServer.localConnection, msg);
        else NetworkClient.Send(msg);
        Debug.Log($"[MPBlind] Diversion sent player={msg.owner}");
    }

    static string AreaOf(NetworkConnection peer)
    {
        var pos = peer.identity.GetComponent<PositionMultiplayer>();
        return pos == null ? null : serverArea?.Invoke(null, new object[] { pos }) as string;
    }

    void RelayPebble(NetworkConnectionToClient sender, Pebble msg)
    {
        if (sender == null || !sender.isReady || sender.identity == null || sender.identity.netId != msg.owner ||
            string.IsNullOrEmpty(msg.area) || msg.area != AreaOf(sender) ||
            !(msg.offset.sqrMagnitude > 9f && msg.offset.sqrMagnitude < 19f * 19f) ||
            !Rate(nextPebble, msg.owner, .5f)) return;
        foreach (var peer in NetworkServer.connections.Values)
        {
            if (peer == null || peer == sender || !peer.isReady || peer.identity == null ||
                AreaOf(peer) != msg.area || !sender.identity.observers.ContainsKey(peer.connectionId)) continue;
            if (peer == NetworkServer.localConnection) ReceivePebble(msg);
            else peer.Send(msg);
        }
    }

    void ReceivePebble(Pebble msg)
    {
        if (!running || !NetworkClient.ready || makeTarget == null || diversion == null ||
            !(diversionSetting?.GetValue(null) is bool on && on) ||
            msg.area != LootCatcher.CurrentCorpseArea(out Transform root) ||
            !NetworkClient.spawned.TryGetValue(msg.owner, out var player) || player == null || player.isLocalPlayer) return;
        var point = player.transform.position + msg.offset;
        if ((point - GameManager.Instance.PlayerObject.transform.position).sqrMagnitude > 2500f) return;
        StartCoroutine(PlayPebble(msg, point, root, trickGeneration));
    }

    System.Collections.IEnumerator PlayPebble(Pebble msg, Vector3 point, Transform root, uint generation)
    {
        yield return new WaitForSeconds(msg.offset.magnitude * .1f);
        if (generation != trickGeneration || !running || root == null || msg.area != LootCatcher.CurrentCorpseArea(out Transform now) || root != now) yield break;
        // Replay only the impact coroutine. No inventory wear, local hand
        // animation, recharge or second throw on observers. Penwick performs
        // the hearing, ally, decoy and current-target checks and destroys its lure.
        DaggerfallEntityBehaviour lure = null;
        try
        {
            lure = makeTarget.Invoke(null, new object[] { point, MobileTypes.GiantBat }) as DaggerfallEntityBehaviour;
            if (lure == null) yield break;
            Destroy(lure.gameObject, 6f);
            var impact = diversion.Invoke(null, new object[] { 0f, lure }) as System.Collections.IEnumerator;
            if (impact != null)
            {
                Debug.Log($"[MPBlind] Diversion received player={msg.owner}");
                yield return impact;
            }
        }
        finally { if (lure != null) Destroy(lure.gameObject); }
    }

}

// Summon-specific extension of the existing companion import and restore lifecycle.
public sealed partial class CompanionSessionCompatibility
{
    #region Penwick summons and corpse synchronization
    // Unity delivers child notifications only to a component on the area root.
    // The same listener handles summon discovery and diversion markers.
    sealed class AreaEvents : MonoBehaviour
    {
        internal CompanionSessionCompatibility owner;

        void OnTransformChildrenChanged()
        {
            if (owner == null || transform.childCount == 0) return;
            var child = transform.GetChild(transform.childCount - 1);
            if (child == null) return;
            PenwickPapersCompatibility.MarkerAdded(child);
            if (owner.tintFrame == Time.frameCount && owner.awaitingTint != null)
            {
                try { owner.CaptureShellTint(transform); }
                catch (Exception ex) { owner.awaitingTint = null; ReportPreviewFailure(ex); }
            }
            if (child.name.StartsWith("Penwick Summoned[", StringComparison.Ordinal))
                owner.PenwickChild(child.gameObject);
            else if (child.name == "Penwick Target")
                PenwickPapersCompatibility.ReportDiversion(child);
        }
    }

    sealed class PenwickState
    {
        public string area, originalName;
        public bool sent;
        public float nextRecovery;
        public bool hadBreak;
        public uint vessel;
        public int version;
        public bool pending, parked, released, retired;
        public Component brain;
        public bool wasParked;
        public uint shellTint;
        public List<Behaviour> disabled = new List<Behaviour>();
        public List<Collider> solids = new List<Collider>();
        public List<Renderer> hidden = new List<Renderer>();
    }

    public struct PenwickRelease : NetworkMessage { public uint actor; public int team; public bool hostile; }
    public struct PenwickConsumed : NetworkMessage { public uint id; }
    public struct PenwickEffect : NetworkMessage
    {
        public uint owner;
        public int type;
        public Vector3 offset;
        public float width, height;
        public uint shellTint;
        public string area;
    }

    public struct PenwickRecovered : NetworkMessage { public uint actor; }
    FPSSpellCasting watchedCaster;
    List<Vessel> castVessels;
    string castArea;
    float castTime;
    Type penType;
    FieldInfo minionList;
    AreaEvents watcher;
    float nextPenLookup, nextPenSweep;
    readonly List<LocalActor> summons = new List<LocalActor>();

    bool PenwickLoaded()
    {
        if (penType != null) return true;
        if (Time.unscaledTime < nextPenLookup) return false;
        nextPenLookup = Time.unscaledTime + 3;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var type = assembly.GetType("ThePenwickPapers.PenwickMinion", false);
            if (type == null || !typeof(Component).IsAssignableFrom(type)) continue;
            minionList = type.GetField("minions", BindingFlags.Static | BindingFlags.NonPublic);
            penType = type;
            return true;
        }
        return false;
    }

    bool HasMinion(GameObject go) { return penType != null && go != null && go.GetComponent(penType) != null; }

    bool TrackExistingPenwick(GameObject go)
    {
        if (!go.name.StartsWith("Penwick ", StringComparison.Ordinal) || !PenwickLoaded() || !HasMinion(go)) return false;
        RememberPenwick(go);
        return true;
    }

    LocalActor RememberPenwick(GameObject go)
    {
        LocalActor a = Track(go);
        if (a.pen != null) return a;
        a.pen = new PenwickState { area = LootCatcher.CurrentCorpseArea(out Transform root) };
        a.party = go.transform.parent;
        summons.Add(a);
        return a;
    }

    void UpdatePenwick()
    {
        if (!PenwickLoaded()) return;
        var gm = GameManager.Instance;
        if (gm == null || gm.PlayerEnterExit == null || gm.PlayerObject == null || gm.PlayerGPS == null) return;
        if (watchedCaster != gm.PlayerSpellCasting)
        {
            if (watchedCaster != null) watchedCaster.OnReleaseFrame -= ObserveCast;
            watchedCaster = gm.PlayerSpellCasting;
            if (watchedCaster != null) watchedCaster.OnReleaseFrame += ObserveCast;
        }
        string area = LootCatcher.CurrentCorpseArea(out Transform root);
        if (string.IsNullOrEmpty(area) || root == null) return;
        Transform parent;
        try { parent = GameObjectHelper.GetBestParent(); }
        catch (NullReferenceException) { return; } // Exterior layout still streaming.
        if (parent == null) return;
        if (watcher == null || watcher.transform != parent)
        {
            if (watcher != null) { watcher.owner = null; Destroy(watcher); }
            watcher = parent.gameObject.AddComponent<AreaEvents>();
            watcher.owner = this;
            // Also covers actors already in the scene after a save load.
            for (int i = 0; i < parent.childCount; i++)
            {
                var t = parent.GetChild(i);
                if (t.name.StartsWith("Penwick ", StringComparison.Ordinal)) PenwickChild(t.gameObject);
            }
        }
        for (int i = summons.Count - 1; i >= 0; --i)
        {
            var a = summons[i];
            if (a.go == null) { ForgetPenwick(a); continue; }
            var p = a.pen;
            if (a.imported && !HasMinion(a.go) && a.go.GetComponent<DynamicEnemyAuthority>().PersistentOwnerPlayerNetId == 0)
            {
                ForgetPenwick(a);
                continue;
            }
            if (p.retired || p.released || a.rejected) continue;
            if (p.area == null) p.area = area;
            if (p.area == area && a.party != null)
            {
                ParkPenwick(a, false);
                continue;
            }
            if (p.area == "E" && a.party != null && area != "E") ParkPenwick(a, true);
            else RetirePenwick(a, PlayerMultiplayer.localPlayer);
        }
    }

    // Name prefixes are interpreted by Penwick as ownership on save load.
    static void NeutralPenwickReplica(GameObject go, Snapshot snapshot)
    {
        go.name = "DaggerfallEnemy [" + (MobileTypes)snapshot.mobile.ID + "]";
    }

    void SweepPenwickImports()
    {
        if (Time.unscaledTime < nextPenSweep) return;
        nextPenSweep = Time.unscaledTime + 4f;
        foreach (var pair in new List<KeyValuePair<int, ServerActor>>(serverActors))
        {
            var server = pair.Value;
            if (!server.request.penwick || server.go != null) continue;
            serverActors.Remove(pair.Key);
            serverImports.Remove(server.owner.connectionId + ":" + server.token);
        }
    }

    // A client may see a replayed corpse or a live marker. Snapshot the
    // concrete scene objects before Unity processes deferred destruction.
    void ObserveCast()
    {
        castVessels = null;
        if (!NetworkClient.ready || loadingOwner != 0) return;
        try
        {
            castArea = LootCatcher.CurrentCorpseArea(out Transform root);
            castTime = Time.time;
            castVessels = NearbyVessels(null);
        }
        catch (Exception ex) { Debug.LogWarning("[MPPenwick] Cast lookup: " + ex.Message); }
    }

    // Penwick raises this before adding its controller. Keep the parent
    // observer for pre-hatch visuals, direct corpse capture and imp spawns.
    void ObservePenwickSpawn(GameObject go)
    {
        if (go == null || go.transform.parent == null || !NetworkClient.ready || loadingOwner != 0 ||
            !go.name.StartsWith("Penwick Summoned[", StringComparison.Ordinal) || !PenwickLoaded()) return;
        if (locals.TryGetValue(go.GetInstanceID(), out LocalActor a) && a.go == go && a.pen != null) return;
        Debug.Log("[MPPenwick] Hatch fallback " + go.name);
        PenwickChild(go);
    }

    void PenwickChild(GameObject go)
    {
        if (!NetworkClient.ready || loadingOwner != 0 || !go.name.StartsWith("Penwick ", StringComparison.Ordinal)) return;
        var identity = go.GetComponent<NetworkIdentity>();
        if (identity == null || identity.netId != 0 || go.GetComponent<SetupDemoEnemy>() == null) return;
        if (locals.TryGetValue(go.GetInstanceID(), out LocalActor old) && old.go == go && old.pen != null) return;
        if (HasMinion(go)) { RememberPenwick(go); return; }
        if (!go.name.StartsWith("Penwick Summoned[", StringComparison.Ordinal)) return;
        var a = RememberPenwick(go);
        a.pen.pending = true;
        awaitingTint = a.pen;
        tintFrame = Time.frameCount;
        try
        {
            var candidates = NearbyVessels(go.name);
            if (castVessels != null && a.pen.area == castArea && Time.time - castTime < 30f)
            {
                foreach (var oldVessel in castVessels)
                    if (oldVessel.display == go.name && !candidates.Exists(v => v.instance == oldVessel.instance))
                        candidates.Add(oldVessel);
            }
            Debug.Log($"[MPPenwick] Watching {go.name} area={a.pen.area} candidates={candidates.Count} clientOnly={!NetworkServer.active}");
            StartCoroutine(ObserveHatch(a, candidates));
        }
        catch (Exception error)
        {
            a.rejected = true;
            Debug.LogError("[MPPenwick] Could not inspect vessel metadata: " + error.Message);
        }
    }

    IEnumerator ObserveHatch(LocalActor a, List<Vessel> candidates)
    {
        // An instantiation from a coroutine can occur before end-of-frame
        // destruction. Wait past it, even when the soul picker closed late.
        yield return null;
        yield return null;
        if (a.go == null || !NetworkClient.active || !summons.Contains(a) || a.pen.retired) yield break;
        var entity = a.go.GetComponent<DaggerfallEntityBehaviour>()?.Entity as EnemyEntity;
        if (entity == null) { ForgetPenwick(a); yield break; }
        var type = (MobileTypes)entity.MobileEnemy.ID;
        if (!Supported(type)) { ForgetPenwick(a); yield break; }
        if (Undead(type))
        {
            Vessel chosen = null;
            // Do not infer identity from the nearest live corpse. Require
            // destruction of the actual same-name marker in this cast.
            foreach (var v in candidates)
            {
                if (v.loot != null) continue;
                Vector3 delta = v.position - a.go.transform.position;
                Debug.Log($"[MPPenwick] Removed candidate id={v.id} v={v.version} delta={delta}");
                if (delta.x * delta.x + delta.z * delta.z > 2.25f || Mathf.Abs(delta.y) > 4f) continue;
                if (chosen != null && chosen.id != v.id) { chosen = null; break; }
                chosen = v;
            }
            castVessels = null;
            if (chosen == null)
            {
                Debug.LogWarning($"[MPPenwick] Unresolved or already consumed vessel. Actor={a.go.name} candidates={candidates.Count} area={a.pen.area}");
                a.rejected = true;
                a.pen.pending = false;
                DaggerfallUI.AddHUDText("Reanimation cancelled. No unique shared corpse was found.");
                // Do not leave an unregistered enemy with a duplicate inventory.
                while (a.go != null && !a.go.activeSelf && NetworkClient.active && summons.Contains(a)) yield return null;
                if (a.go != null && NetworkClient.active && summons.Contains(a) &&
                    a.go.GetComponent<NetworkIdentity>().netId == 0) Destroy(a.go);
                yield break;
            }
            a.pen.vessel = chosen.id;
            a.pen.version = chosen.version;
        }
        a.pen.pending = false;
        Debug.Log("[MPPenwick] Detected " + type + " area=" + a.pen.area + " vessel=" + a.pen.vessel);
        if (!a.go.activeSelf) SendPenwickEffect(a, type);
    }

    static bool Undead(MobileTypes t)
    {
        return t == MobileTypes.Zombie || t == MobileTypes.SkeletalWarrior || t == MobileTypes.Mummy ||
               t == MobileTypes.Lich || t == MobileTypes.AncientLich;
    }
    static bool Supported(MobileTypes t)
    {
        return Undead(t) || t == MobileTypes.Imp || t == MobileTypes.FireAtronach ||
            t == MobileTypes.IceAtronach || t == MobileTypes.IronAtronach || t == MobileTypes.FleshAtronach;
    }

    bool ReadyPenwick(LocalActor a)
    {
        return !a.pen.pending && !a.pen.parked && !a.pen.retired && a.go.activeInHierarchy &&
            !string.IsNullOrEmpty(a.pen.area) && a.pen.area == LootCatcher.CurrentCorpseArea(out Transform root);
    }

    void RejectImport(LocalActor a)
    {
        a.rejected = true;
        if (a.pen == null || a.pen.vessel == 0 || a.go == null || a.imported) return;
        var identity = a.go.GetComponent<NetworkIdentity>();
        if (identity != null && identity.netId != 0) return;
        // An already consumed/stale corpse cannot yield another inventory.
        Destroy(a.go);
        DaggerfallUI.AddHUDText("Reanimation rejected. The shared corpse was unavailable.");
    }

    void TickPenwick(LocalActor a, DynamicEnemyAuthority authority)
    {
        var p = a.pen;
        if (p.pending || p.parked || p.retired || p.released || a.rejected || !a.imported ||
            !authority.hasAuthority || authority.netId == 0) return;
        var player = PlayerMultiplayer.localPlayer;
        if (player == null || authority.PersistentOwnerPlayerNetId != player.netId) return;
        if (!HasMinion(a.go))
        {
            var entity = a.go.GetComponent<DaggerfallEntityBehaviour>().Entity as EnemyEntity;
            if (entity == null || entity.CurrentHealth <= 0) return;
            p.released = true;
            var msg = new PenwickRelease { actor = authority.netId, team = (int)entity.Team,
                hostile = a.go.GetComponent<EnemyMotor>().IsHostile };
            if (NetworkServer.active) ReleasePenwick(NetworkServer.localConnection, msg);
            else NetworkClient.Send(msg);
            return;
        }
        // Penwick itself rolls MaintainControl in Update. A provocation
        // changes the network team immediately, but the owner may have
        // already won that roll by LateUpdate. Never decide from HP or
        // IsHostile alone (allies can be fighting other enemies).
        var brainOwner = a.go.GetComponent<DaggerfallEntityBehaviour>().Entity as EnemyEntity;
        var setup = a.go.GetComponent<SetupDemoEnemy>();
        if (brainOwner != null && brainOwner.CurrentHealth > 0 && setup != null)
        {
            if (brainOwner.Team != MobileTeams.PlayerAlly) p.hadBreak = true;
            else if ((p.hadBreak || !setup.AlliedToPlayer ||
                (setup.SpawnTeamOverride >= 0 && setup.SpawnTeamOverride != (int)MobileTeams.PlayerAlly)) &&
                Time.unscaledTime >= p.nextRecovery)
            {
                p.hadBreak = false;
                p.nextRecovery = Time.unscaledTime + .3f;
                var recovery = new PenwickRecovered { actor = authority.netId };
                if (NetworkServer.active) RecoverPenwick(NetworkServer.localConnection, recovery);
                else NetworkClient.Send(recovery);
            }
        }
        if (Time.unscaledTime < a.nextContext || p.area != LootCatcher.CurrentCorpseArea(out Transform root)) return;
        a.nextContext = Time.unscaledTime + .1f;
        var world = authority.GetComponent<EnemyWorldPosition>();
        if (world.TryCaptureLocalActorContext(out bool d, out bool b, out int x, out int z, out int ox, out int oz))
            world.CmdPublishBoundActorContext(d, b, x, z, ox, oz);
    }

    void RecoverPenwick(NetworkConnectionToClient sender, PenwickRecovered msg)
    {
        if (sender == null || sender.identity == null ||
            !NetworkServer.spawned.TryGetValue(msg.actor, out var identity) || identity == null ||
            identity.connectionToClient != sender ||
            !serverActors.TryGetValue(identity.gameObject.GetInstanceID(), out var actor) ||
            actor.go != identity.gameObject || actor.owner != sender ||
            !actor.request.penwick || !actor.request.controlled ||
            identity.GetComponent<DynamicEnemyAuthority>().PersistentOwnerPlayerNetId != sender.identity.netId)
            return;
        var entity = identity.GetComponent<DaggerfallEntityBehaviour>().Entity as EnemyEntity;
        if (entity == null || entity.CurrentHealth <= 0) return;
        var setup = identity.GetComponent<SetupDemoEnemy>();
        setup.AlliedToPlayer = true;
        setup.SpawnTeamOverride = (int)MobileTeams.PlayerAlly;
        setup.ApplySpawnTeamOverride();
        // A break and recovery can occur before a single Mirror flush.
        // In that case the SyncVar hook can observe equal old/new values.
        foreach (var peer in NetworkServer.connections.Values)
            if (peer != null && peer != sender && peer != NetworkServer.localConnection && peer.isReady &&
                identity.observers.ContainsKey(peer.connectionId))
                peer.Send(msg);
        Debug.Log($"[MPPenwick] Restored PlayerAlly after MaintainControl net={msg.actor} owner={sender.identity.netId}");
    }

    void ApplyPenwickRecovery(PenwickRecovered msg)
    {
        if (NetworkServer.active || !NetworkClient.spawned.TryGetValue(msg.actor, out var identity) || identity == null) return;
        var authority = identity.GetComponent<DynamicEnemyAuthority>();
        if (authority == null || authority.hasAuthority || authority.PersistentOwnerPlayerNetId == 0) return;
        var behaviour = identity.GetComponent<DaggerfallEntityBehaviour>();
        var entity = behaviour != null ? behaviour.Entity as EnemyEntity : null;
        if (entity == null || entity.CurrentHealth <= 0) return;
        var mobile = entity.MobileEnemy;
        mobile.Team = MobileTeams.PlayerAlly;
        entity.SetMobileEnemy(mobile);
        entity.Team = mobile.Team;
        Debug.Log($"[MPPenwick] Observer restored ally net={msg.actor}");
    }

    void ReleasePenwick(NetworkConnectionToClient sender, PenwickRelease msg)
    {
        if (sender == null || sender.identity == null || !NetworkServer.spawned.TryGetValue(msg.actor, out var identity) ||
            identity == null || identity.connectionToClient != sender ||
            !serverActors.TryGetValue(identity.gameObject.GetInstanceID(), out var actor) ||
            !actor.request.penwick || actor.owner != sender || !actor.request.controlled ||
            !Enum.IsDefined(typeof(MobileTeams), msg.team) || msg.team == (int)MobileTeams.PlayerAlly) return;
        var setup = identity.GetComponent<SetupDemoEnemy>();
        setup.AlliedToPlayer = false;
        setup.SpawnTeamOverride = msg.team;
        setup.ApplySpawnTeamOverride();
        setup.SyncedMotorIsHostile = msg.hostile;
        identity.GetComponent<EnemyMotor>().IsHostile = msg.hostile;
        identity.GetComponent<DynamicEnemyAuthority>().SetPersistentOwner(false, sender);
        Debug.Log($"[MPPenwick] Released renegade net={msg.actor} team={msg.team}");
    }

    // Keep an outdoor minion in its own area. Never publish the player's new
    // building/dungeon coordinates for it. Do not disable Mirror components.
    void ParkPenwick(LocalActor a, bool park, bool register = true)
    {
        var p = a.pen;
        if (p.parked == park || a.go == null) return;
        var list = minionList?.GetValue(null) as IList;
        p.parked = park;
        if (!park) p.wasParked = !register;
        if (park)
        {
            p.brain = a.go.GetComponent(penType);
            if (p.brain != null) list?.Remove(p.brain);
            foreach (var b in a.go.GetComponents<Behaviour>())
            {
                if ((b is EnemyMotor || b is EnemySenses || b is EnemyAttack || b == p.brain) && b.enabled)
                { p.disabled.Add(b); b.enabled = false; }
            }
            foreach (var c in a.go.GetComponentsInChildren<Collider>(true))
                if (c.enabled) { p.solids.Add(c); c.enabled = false; }
            foreach (var r in a.go.GetComponentsInChildren<Renderer>(true))
                if (!r.forceRenderingOff) { p.hidden.Add(r); r.forceRenderingOff = true; }
        }
        else
        {
            foreach (var b in p.disabled) if (b != null) b.enabled = true;
            foreach (var c in p.solids) if (c != null) c.enabled = true;
            foreach (var r in p.hidden) if (r != null) r.forceRenderingOff = false;
            p.hidden.Clear(); p.solids.Clear(); p.disabled.Clear();
            if (register && p.brain != null && list != null && !list.Contains(p.brain)) list.Add(p.brain);
        }
    }

    void RetirePenwick(LocalActor a, PlayerMultiplayer player)
    {
        if (a.go == null || player == null || a.pen.retired || a.pen.released || a.rejected) return;
        var authority = a.go.GetComponent<DynamicEnemyAuthority>();
        if (authority == null) return;
        if (authority.netId == 0)
        {
            if (!a.imported && !a.pen.sent) { a.pen.retired = true; Destroy(a.go); }
            return;
        }
        if (authority.PersistentOwnerPlayerNetId != player.netId) return;
        a.pen.retired = true;
        var msg = new RetireLoadedFollower { actor = authority.netId, owner = player.netId };
        if (NetworkServer.active) RetireOnServer(NetworkServer.localConnection, msg);
        else NetworkClient.Send(msg);
    }

    void RetirePenwickOnLoad(PlayerMultiplayer player)
    {
        castVessels = null;
        foreach (var a in summons) RetirePenwick(a, player);
        if (watcher != null) { watcher.owner = null; Destroy(watcher); watcher = null; }
    }

    void ForgetPenwick(LocalActor a)
    {
        summons.Remove(a);
        if (locals.TryGetValue(a.instanceId, out var current) && current == a) locals.Remove(a.instanceId);
        byToken.Remove(a.token);
    }

    // Only the original locally controlled objects that survived disconnect.
    // Penwick prunes inactive entries, including children of the hidden exterior.
    // Keep a reference to the original component, never create a new controller.
    readonly List<LocalActor> returnedMinions = new List<LocalActor>();

    void TrackReturnedMinion(LocalActor actor)
    {
        actor.retainedMinion = actor.go.GetComponent(penType);
        Debug.Log($"[MPPenwick] Retained {actor.go.name} parked={actor.pen.wasParked} area={actor.pen.area} active={actor.go.activeInHierarchy}");
        actor.pendingLocalSenses = true;
        actor.activeSince = -1;
        if (!returnedMinions.Contains(actor)) returnedMinions.Add(actor);
        if (actor.pen.wasParked || !actor.go.activeInHierarchy ||
            actor.pen.area != LootCatcher.CurrentCorpseArea(out Transform root))
        {
            (minionList?.GetValue(null) as IList)?.Remove(actor.retainedMinion);
            Debug.Log($"[MPPenwick] Waiting for SP area={actor.pen.area} actor={actor.go.name}");
        }
        else
        {
            RebindSenses(actor.go);
            actor.pendingLocalSenses = false;
        }
    }

    void ClearReturnedMinions()
    {
        foreach (var actor in returnedMinions) actor.retainedMinion = null;
        returnedMinions.Clear();
    }

    void UpdateReturnedMinions()
    {
        if (NetworkClient.active || NetworkServer.active)
        {
            ClearReturnedMinions();
            return;
        }
        if (SaveLoadManager.Instance == null || SaveLoadManager.Instance.LoadInProgress) return;
        string area = LootCatcher.CurrentCorpseArea(out Transform root);
        for (int i = returnedMinions.Count - 1; i >= 0; --i)
        {
            var actor = returnedMinions[i];
            var go = actor.go;
            var brain = actor.retainedMinion;
            var body = go != null ? go.GetComponent<DaggerfallEntityBehaviour>() : null;
            var identity = go != null ? go.GetComponent<NetworkIdentity>() : null;
            if (brain == null || go == null || brain.gameObject != go || actor.pen == null ||
                actor.pen.released || actor.pen.retired || identity == null || identity.netId != 0 ||
                body == null || !(body.Entity is EnemyEntity entity) || entity.CurrentHealth <= 0 ||
                entity.Team != MobileTeams.PlayerAlly)
            {
                Debug.Log($"[MPPenwick] End SP tracking actor={go?.name} brain={brain != null} net={identity?.netId} team={body?.Entity?.Team}");
                actor.retainedMinion = null;
                returnedMinions.RemoveAt(i);
                continue;
            }
            if (!go.activeInHierarchy || root == null || area != actor.pen.area)
            {
                actor.activeSince = -1;
                continue;
            }
            if (actor.activeSince < 0) actor.activeSince = Time.frameCount;
            if (Time.frameCount - actor.activeSince < 2) continue;
            if (actor.pendingLocalSenses)
            {
                if (actor.pen.wasParked)
                {
                    var motor = go.GetComponent<EnemyMotor>();
                    var cc = go.GetComponent<CharacterController>();
                    var attack = go.GetComponent<EnemyAttack>();
                    Debug.Log($"[MPPenwick] SP exterior wake {go.name} motor={motor?.enabled} cc={cc?.enabled} attack={attack?.enabled} body={body.enabled}");
                    if (cc != null) cc.enabled = true;
                    body.enabled = true;
                    if (motor != null) motor.enabled = true;
                    if (attack != null) attack.enabled = true;
                    if (brain is Behaviour control) control.enabled = true;
                    // Preserve Follow/Stay and the original component. Rebuild only
                    // a vanished movement marker through the installed mod.
                    try
                    {
                        var field = penType.GetField("proxyTarget", VisualMember);
                        if (field != null && typeof(DaggerfallEntityBehaviour).IsAssignableFrom(field.FieldType) &&
                            (field.GetValue(brain) as DaggerfallEntityBehaviour) == null)
                        {
                            var factory = penType.Assembly.GetType("ThePenwickPapers.Utility")?.GetMethod(
                                "CreateTarget", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                                null, new Type[] { typeof(Vector3), typeof(MobileTypes) }, null);
                            if (factory != null)
                            {
                                var proxy = factory.Invoke(null, new object[] { go.transform.position, Type.Missing });
                                field.SetValue(brain, proxy);
                                Debug.Log("[MPPenwick] Restored missing movement marker");
                            }
                        }
                    }
                    catch (Exception ex) { Debug.LogWarning("[MPPenwick] Movement marker: " + ex.Message); }
                }
                actor.pendingLocalSenses = false;
                try { RebindSenses(go); }
                catch (Exception ex) { Debug.LogException(ex); }
            }
            // Read the current list after the transition, never a cached list.
            var live = minionList?.GetValue(null) as IList;
            if (live == null) continue;
            bool missing = !live.Contains(brain);
            if (missing) live.Add(brain);
            // Allow subsequent exterior activation callbacks to finish and
            // recheck membership for a short window, never indefinitely.
            if (Time.frameCount - actor.activeSince < 45)
            {
                if (missing) Debug.Log("[MPPenwick] Rejoined active minion list " + go.name);
                continue;
            }
            actor.pen.wasParked = false;
            actor.retainedMinion = null;
            returnedMinions.RemoveAt(i);
            Debug.Log($"[MPPenwick] SP handoff actor={go.name} area={area} reattached={missing} " +
                $"motor={go.GetComponent<EnemyMotor>()?.enabled} controller={go.GetComponent<CharacterController>()?.enabled}");
        }
    }

    void ResetPenwick()
    {
        if (watchedCaster != null) watchedCaster.OnReleaseFrame -= ObserveCast;
        watchedCaster = null;
        castVessels = null;
        if (watcher != null) { watcher.owner = null; Destroy(watcher); watcher = null; }
        foreach (var a in summons.ToArray())
        {
            ParkPenwick(a, false);
            if (a.go == null || !HasMinion(a.go)) ForgetPenwick(a);
            else
            {
                // A disconnect inside a building does not change an outdoor actor's origin.
                string origin = a.pen.area;
                if (string.IsNullOrEmpty(origin)) origin = LootCatcher.CurrentCorpseArea(out Transform root);
                a.pen = new PenwickState { area = origin, wasParked = a.pen.wasParked };
            }
        }
    }

    // LootCatcher has no public single-corpse retirement API. Only touch its
    // existing dictionaries for a verified id. Never infer a vessel on the server
    // from a nearest-position search. Check all bindings before spawning.
    const BindingFlags LootFlags = BindingFlags.Static | BindingFlags.NonPublic;
    static T Ledger<T>(string field) where T : class
    {
        T result = typeof(LootCatcher).GetField(field, LootFlags)?.GetValue(null) as T;
        if (result == null) throw new InvalidOperationException("Missing LootCatcher field " + field);
        return result;
    }

    sealed class Vessel
    {
        public uint id;
        public int instance;
        public string display;
        public int version;
        public DaggerfallLoot loot;
        public Vector3 position;
    }

    static List<Vessel> NearbyVessels(string display)
    {
        var result = new List<Vessel>();
        var player = GameManager.Instance.PlayerObject;
        if (player == null) return result;
        // Penwick selects a physical marker within three metres. A second
        // marker with the same id can occupy the dictionary slot instead.
        var objects = Ledger<Dictionary<uint, DaggerfallLoot>>("localLootById");
        foreach (var item in objects) AddVessel(result, display, player, item.Value, item.Key);
        // Only inspect scene components on an actual summon, not each tick.
        if (display != null)
            foreach (var sync in FindObjectsOfType<LootMultiplayer>())
                if (LootCatcher.IsCorpseLootId(sync.lootId))
                    AddVessel(result, display, player, sync.GetComponent<DaggerfallLoot>(), sync.lootId);
        return result;
    }

    static void AddVessel(List<Vessel> list, string display, GameObject player, DaggerfallLoot loot, uint id)
    {
        if (!LootCatcher.IsCorpseLootId(id) || loot == null || !loot.gameObject.activeInHierarchy ||
            (loot.transform.position - player.transform.position).sqrMagnitude > 36f) return;
        string name = "Penwick Summoned[" + loot.entityName + "]";
        if (display != null && name != display) return;
        int key = loot.GetInstanceID();
        if (list.Exists(v => v.instance == key)) return;
        var sync = loot.GetComponent<LootMultiplayer>();
        if (sync == null || sync.lootId != id) return;
        list.Add(new Vessel { id = id, instance = key, display = name, version = sync.lootVersion,
            loot = loot, position = loot.transform.position });
    }

    static string ServerArea(NetworkConnection owner)
    {
        var position = owner.identity.GetComponent<PositionMultiplayer>();
        var method = typeof(LootCatcher).GetMethod("ServerCorpseArea", LootFlags);
        return method == null ? null : method.Invoke(null, new object[] { position }) as string;
    }

    static void RemoveLocalVessel(uint id)
    {
        if (!LootCatcher.IsCorpseLootId(id)) return;
        // ApplyRetireCorpse tombstones the ledger but RemoveLootContainer
        // deliberately ignores CorpseMarker. Remove every loaded copy by ID.
        typeof(LootCatcher).GetMethod("ApplyRetireCorpse", LootFlags)?.Invoke(null, new object[] { id });
        int count = 0;
        foreach (var sync in Resources.FindObjectsOfTypeAll<LootMultiplayer>())
        {
            if (sync == null || sync.lootId != id || !sync.gameObject.scene.IsValid() ||
                !sync.gameObject.scene.isLoaded) continue;
            var loot = sync.GetComponent<DaggerfallLoot>();
            if (loot == null || loot.ContainerType != LootContainerTypes.CorpseMarker) continue;
            sync.SuppressRemovalNotification();
            loot.gameObject.SetActive(false);
            Destroy(loot.gameObject);
            count++;
        }
        Debug.Log($"[MPPenwick] Consumed id={id} removedMarkers={count} host={NetworkServer.active}");
    }

    static Action ValidatePenwick(NetworkConnectionToClient owner, ImportRequest request, Snapshot snapshot)
    {
        if (!request.penwick) return null;
        var type = (MobileTypes)snapshot.mobile.ID;
        if (request.controlled != (snapshot.state.team == (int)MobileTeams.PlayerAlly + 1))
            throw new InvalidOperationException("Inconsistent Penwick minion team.");
        if (!Supported(type) || string.IsNullOrEmpty(snapshot.state.gameObjectName) ||
            !snapshot.state.gameObjectName.StartsWith("Penwick ", StringComparison.Ordinal))
            throw new InvalidOperationException("Invalid Penwick actor.");
        if (request.vessel == 0)
        {
            if (Undead(type) && !request.controlled)
                throw new InvalidOperationException("Uncontrolled undead missing their vessel.");
            return null; // Existing SP minions have no current-session corpse.
        }
        uint id = request.vessel;
        var versions = Ledger<Dictionary<uint,int>>("serverLootVersionById");
        var retired = Ledger<HashSet<uint>>("retiredCorpseIds");
        var captured = Ledger<HashSet<uint>>("capturedCorpseIds");
        if (!Undead(type) || !LootCatcher.IsCorpseLootId(id) || retired.Contains(id) || !captured.Contains(id) ||
            !versions.TryGetValue(id, out int version) || version != request.vesselVersion ||
            Ledger<IDictionary>("lootEdits").Contains(id))
            throw new InvalidOperationException("Corpse changed, already consumed or busy: " + id);

        string area = ServerArea(owner);
        var position = owner.identity.GetComponent<PositionMultiplayer>();
        if (string.IsNullOrEmpty(area) || position == null) throw new InvalidOperationException("Missing corpse context.");
        List<LootCatcher.CorpseAppearance> entries = null;
        foreach (object bucket in Ledger<IDictionary>("corpseLedgers").Values)
        {
            var list = bucket.GetType().GetField("corpses")?.GetValue(bucket) as List<LootCatcher.CorpseAppearance>;
            if (list == null) continue;
            int index = list.FindIndex(x => x.id == id);
            if (index < 0) continue;
            var corpse = list[index];
            if (corpse.area != area) break;
            if (area == "E")
            {
                double dx = (corpse.worldX - position.x) / 40.0, dz = (corpse.worldZ - position.z) / 40.0;
                if (dx * dx + dz * dz > 144) break;
            }
            else if ((request.position - owner.identity.transform.position).sqrMagnitude > 144f) break;
            entries = list;
            break;
        }
        if (entries == null || typeof(LootCatcher).GetMethod("ApplyRetireCorpse", LootFlags) == null)
            throw new InvalidOperationException("Vessel inaccessible or out of range: " + id);
        var items = Ledger<IDictionary>("serverLootItemsById");
        var pending = Ledger<IDictionary>("serverPendingUnknownCorpseItemsById");
        var unloaded = Ledger<IDictionary>("corpseUnloadedSince");
        var initialized = Ledger<HashSet<uint>>("clientInitializedCorpses");
        // Imports execute synchronously on the server main thread. Commit only
        // after SpawnPreparedObject succeeds, before processing another request.
        return () =>
        {
            retired.Add(id); captured.Remove(id); versions.Remove(id);
            items.Remove(id); pending.Remove(id); unloaded.Remove(id); initialized.Remove(id);
            entries.RemoveAll(x => x.id == id);
            foreach (var peer in NetworkServer.connections.Values)
            {
                if (peer == null || !peer.isReady || peer == NetworkServer.localConnection) continue;
                try { peer.Send(new PenwickConsumed { id = id }); }
                catch (Exception error) { Debug.LogException(error); }
            }
            try { RemoveLocalVessel(id); }
            catch (Exception error) { Debug.LogException(error); }
            Debug.Log("[MPPenwick] Retired vessel " + id);
        };
    }

    // Only cosmetics travel before the creature is ready. Offsets are relative
    // to the caster's representation on the receiving peer, including seams.
    void SendPenwickEffect(LocalActor a, MobileTypes type)
    {
        var player = PlayerMultiplayer.localPlayer;
        if (player == null || string.IsNullOrEmpty(a.pen.area)) return;
        if (type != MobileTypes.Imp && a.pen.shellTint == 0)
        {
            // A missing cosmetic sample must not suppress the network event.
            // Use the mod's undead RGB metadata or its runtime variant table.
            a.pen.shellTint = BackupTint(type);
            Debug.Log($"[MPPenwick] Shell used backup RGB={a.pen.shellTint:X8}");
        }
        var unit = a.go.GetComponent<DaggerfallEnemy>().MobileUnit;
        Vector2 size = unit.GetSize();
        var msg = new PenwickEffect { owner = player.netId, area = a.pen.area, type = (int)type,
            shellTint = a.pen.shellTint, width = size.x, height = size.y, offset = a.go.transform.position - GameManager.Instance.PlayerObject.transform.position };
        Debug.Log($"[MPPenwick] FX sent owner={msg.owner} kind={type} size={size} area={msg.area}");
        if (NetworkServer.active) RelayPenwickEffect(NetworkServer.localConnection, msg);
        else NetworkClient.Send(msg);
    }

    void RelayPenwickEffect(NetworkConnectionToClient sender, PenwickEffect fx)
    {
        if (sender == null || sender.identity == null || sender.identity.netId != fx.owner ||
            string.IsNullOrEmpty(fx.area) || fx.area != ServerArea(sender) ||
            !Supported((MobileTypes)fx.type) || !(fx.offset.sqrMagnitude < 100f) ||
            !(fx.width > 0 && fx.width < 20 && fx.height > .1f && fx.height < 20) ||
            ((MobileTypes)fx.type != MobileTypes.Imp && (fx.shellTint >> 24) != 1u)) return;
        foreach (var peer in NetworkServer.connections.Values)
        {
            if (peer == null || !peer.isReady || peer == sender || peer.identity == null) continue;
            if (ServerArea(peer) != fx.area) continue;
            Debug.Log($"[MPPenwick] FX relay owner={fx.owner} to={peer.connectionId}");
            if (peer == NetworkServer.localConnection) PlayPenwickEffect(fx);
            else peer.Send(fx);
        }
    }

    void PlayPenwickEffect(PenwickEffect fx)
    {
        if (!NetworkClient.ready || fx.area != LootCatcher.CurrentCorpseArea(out Transform root) ||
            !NetworkClient.spawned.TryGetValue(fx.owner, out var caster) || caster == null || caster.isLocalPlayer) return;
        Debug.Log($"[MPPenwick] FX received owner={fx.owner} kind={(MobileTypes)fx.type}");
        var pos = caster.transform.position + fx.offset;
        if ((pos - GameManager.Instance.PlayerObject.transform.position).sqrMagnitude > 10000) return;
        if (!PenwickLoaded()) return;
        try
        {
            if ((MobileTypes)fx.type == MobileTypes.Imp)
                StartCoroutine(CloudPreview(pos, fx));
            else
                StartCoroutine(ShowRemoteShell(pos, fx));
        }
        catch (Exception ex) { ReportPreviewFailure(ex); }
    }

    const BindingFlags VisualMember = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    static void ReportPreviewFailure(Exception ex)
    {
        Debug.LogWarning("[MPPenwick] Skipping optional observer visual. " + (ex.InnerException ?? ex));
    }

    // Only advance the installed mod's cloud through the visual yield.
    // The following resume would register a minion. The inactive marker has
    // neither an entity nor an identity, and its temporary collider is isolated.
    IEnumerator CloudPreview(Vector3 point, PenwickEffect fx)
    {
        var marker = new GameObject("MP cloud anchor");
        marker.SetActive(false);
        marker.transform.position = point;
        var anchor = new GameObject("MP cloud pose");
        anchor.transform.SetParent(marker.transform, false);
        var bounds = anchor.AddComponent<CharacterController>();
        bounds.radius = fx.width * .5f;
        bounds.height = fx.height;
        IEnumerator routine = null;
        try
        {
            object wait = null;
            try
            {
                var type = penType.Assembly.GetType("ThePenwickPapers.SummonImp", true);
                var method = type.GetMethod("SpawnCloud", VisualMember);
                routine = method?.Invoke(Activator.CreateInstance(type), new object[] { anchor }) as IEnumerator;
                if (routine != null && routine.MoveNext()) wait = routine.Current;
            }
            catch (Exception ex) { ReportPreviewFailure(ex); }
            if (!(wait is WaitForSeconds)) yield break;
            yield return wait;
            if (anchor == null || !NetworkClient.ready || LootCatcher.CurrentCorpseArea(out Transform root) != fx.area) yield break;
            try { routine.MoveNext(); }
            catch (Exception ex) { ReportPreviewFailure(ex); }
        }
        finally
        {
            (routine as IDisposable)?.Dispose();
            if (marker != null) Destroy(marker);
        }
    }

    PenwickState awaitingTint;
    int tintFrame = -1;

    uint BackupTint(MobileTypes kind)
    {
        if (Undead(kind)) return 0x01C80000u;
        var source = penType.Assembly.GetType("ThePenwickPapers.CreateAtronach");
        var rows = source?.GetField("variants", LootFlags)?.GetValue(null) as Array;
        if (rows != null)
            foreach (var row in rows)
            {
                var t = row.GetType();
                if (Equals(t.GetField("mobileType", VisualMember)?.GetValue(row), kind) &&
                    t.GetField("eggColor", VisualMember)?.GetValue(row) is Color32 rgb)
                    return 0x01000000u | ((uint)rgb.r << 16) | ((uint)rgb.g << 8) | rgb.b;
            }
        return 0x01FFFFFFu;
    }

    Texture2D InstalledShellTexture()
    {
        var mod = penType.Assembly.GetType("ThePenwickPapers.ThePenwickPapersMod", true);
        return mod.GetField("SummoningEggTexture").GetValue(mod.GetField("Instance").GetValue(null)) as Texture2D;
    }

    // DFU parents the newly summoned object first. The next sibling added
    // after the shell is its temporary marker. At that instant the mod has
    // finished building the shell but has not started pulsing the material.
    void CaptureShellTint(Transform parent)
    {
        if (parent.childCount < 2) return;
        var shell = parent.GetChild(parent.childCount - 2);
        if (shell == null || shell.childCount == 0) return;
        var skin = shell.GetComponent<Renderer>()?.sharedMaterial;
        if (skin == null || skin.mainTexture == null || skin.mainTexture != InstalledShellTexture()) return;
        var glow = shell.GetChild(0).GetComponent<Renderer>()?.sharedMaterial;
        if (glow == null || !glow.HasProperty("_EmissionColor")) return;
        Color32 c = glow.GetColor("_EmissionColor");
        awaitingTint.shellTint = 0x01000000u | ((uint)c.r << 16) | ((uint)c.g << 8) | c.b;
        awaitingTint = null;
        Debug.Log($"[MPPenwick] Caster egg RGB={c.r},{c.g},{c.b}");
    }

    // A disabled, unregistered size provider. No enemy prefab, entity,
    // network identity, AI, save component or actual summon is instantiated.
    static DaggerfallEnemy MakeVisualAnchor(Transform parent, PenwickEffect fx)
    {
        var pose = new GameObject("MP visual dimensions");
        pose.SetActive(false);
        pose.transform.SetParent(parent, false);
        var unit = pose.AddComponent<DaggerfallMobileUnit>();
        var holder = typeof(DaggerfallMobileUnit).BaseType.GetField("summary", VisualMember);
        if (holder == null) throw new MissingFieldException("MobileUnit.summary");
        object data = holder.GetValue(unit);
        var dimensions = data.GetType().GetField("RecordSizes", VisualMember);
        dimensions.SetValue(data, new Vector2[] { new Vector2(fx.width, fx.height) });
        holder.SetValue(unit, data);
        var anchor = pose.AddComponent<DaggerfallEnemy>();
        typeof(DaggerfallEnemy).GetProperty("MobileUnit", VisualMember).GetSetMethod(true)
            .Invoke(anchor, new object[] { unit });
        if (anchor.MobileUnit == null || anchor.MobileUnit.GetSize().y != fx.height)
            throw new InvalidOperationException("Incompatible mobile size provider");
        return anchor;
    }

    // Use the observed shell transform as the visual boundary. Compiler-
    // generated coroutine field names differ between Penwick builds.
    IEnumerator ShowRemoteShell(Vector3 point, PenwickEffect fx)
    {
        var root = new GameObject("MP Penwick visual");
        root.transform.position = point;
        GameObject shell = null;
        IEnumerator routine = null;
        DaggerfallEnemy anchor = null;
        float end = fx.height * .5f;
        try
        {
            object wait = null;
            try
            {
                var asm = penType.Assembly;
                var type = asm.GetType("ThePenwickPapers.SummoningEgg", true);
                var texture = InstalledShellTexture();
                if (texture == null) throw new InvalidOperationException("No installed egg texture");
                var assets = asm.GetType("ThePenwickPapers.Assets", true);
                var key = Enum.Parse(assets, Undead((MobileTypes)fx.type) ? "ReanimateWarp" : "WarpIn");
                var sound = asm.GetType("ThePenwickPapers.AssetsExtension", true).GetMethod("Get")
                    .MakeGenericMethod(typeof(AudioClip)).Invoke(null, new object[] { key });
                uint rgb = fx.shellTint;
                Color tint = new Color32((byte)((rgb >> 16) & 255), (byte)((rgb >> 8) & 255), (byte)(rgb & 255), 255);
                anchor = MakeVisualAnchor(root.transform, fx);
                var egg = Activator.CreateInstance(type, new object[] { anchor, texture, tint, sound });
                shell = (GameObject)type.GetField("outerEgg", VisualMember).GetValue(egg);
                routine = (IEnumerator)type.GetMethod("Hatch", VisualMember).Invoke(egg, null);
                if (!routine.MoveNext() || !(routine.Current is WaitForSeconds))
                    throw new InvalidOperationException("Unknown hatch entry");
                foreach (var collider in root.GetComponentsInChildren<Collider>(true)) collider.enabled = false;
                
                if (!(end > .05f && end <= fx.height) || shell == null || shell.transform.parent != root.transform)
                    throw new InvalidOperationException("Invalid hatch state");
                shell.SetActive(false);
                wait = routine.Current;
            }
            catch (Exception ex) { ReportPreviewFailure(ex); }
            if (wait == null) yield break;
            yield return wait;
            // Each MoveNext below is permitted only while a visual step
            // remains. Never resume after the last visual yield.
            float previous = 0;
            while (root != null && shell != null && NetworkClient.ready &&
                LootCatcher.CurrentCorpseArea(out Transform areaRoot) == fx.area)
            {
                wait = null;
                try
                {
                    
                    if (previous >= end || Mathf.Approximately(previous, end))
                    {
                        Debug.Log($"[MPPenwick] Native hatch visual complete owner={fx.owner}");
                        break;
                    }
                    if (!routine.MoveNext() || !(routine.Current is WaitForSeconds))
                        throw new InvalidOperationException("Unknown hatch visual yield");
                    float current = shell.transform.localScale.y;
                    if (!(current > previous) || current > end * 1.1f)
                        throw new InvalidOperationException("Incompatible hatch progress");
                    // The animator has read the pose. Remove the inactive
                    // anchor before another frame can use it for gameplay.
                    if (anchor != null)
                    {
                        Debug.Log($"[MPPenwick] Native egg visible owner={fx.owner} at={shell.transform.position}");
                        Destroy(anchor.gameObject);
                    }
                    previous = current;
                    wait = routine.Current;
                }
                catch (Exception ex) { ReportPreviewFailure(ex); }
                if (wait == null) yield break;
                yield return wait;
            }
        }
        finally
        {
            if (root != null)
            {
                foreach (var surface in root.GetComponentsInChildren<Renderer>(true))
                    if (surface.sharedMaterial != null && surface.sharedMaterial.name.EndsWith(" (Instance)", StringComparison.Ordinal))
                        Destroy(surface.sharedMaterial);
                Destroy(root);
            }
            (routine as IDisposable)?.Dispose();
        }
    }

    #endregion
}
