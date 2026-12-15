// Optional MP compatibility adapter. All mod-only networking and death state live here.
// No third-party source or DLL. Removing this file needs no changes to base scripts.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using Mirror;
using DaggerfallConnect.Arena2;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.Entity;
using DaggerfallWorkshop.Game.Questing;
using DaggerfallWorkshop.Game.Utility.ModSupport;

// Standalone reliable messages, registered only by this helper, after authentication.
public struct DDMPHello : NetworkMessage { public bool enabled; }
public struct DDMPSession : NetworkMessage { public bool enabled; }
public struct DDMPDecision : NetworkMessage
{
    public uint enemy;
    public bool delayed, owner;
    public Vector3 direction;
}
public struct DDMPSettled : NetworkMessage
{
    public uint enemy;
    public Vector3 pose, corpseOffset;
    public bool hasCorpse, mirrored;
}
public struct DDMPFinish : NetworkMessage { public uint enemy; public bool hasCorpse; }

public sealed class DramaticDeathsMultiplayerCompatibility : MonoBehaviour
{
    const string Prefix = "[DramaticDeathsMP] ";
    const string DelayerName = "DramaticDeaths.DramaticDeathsDelayer";
    const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    // Leave a margin before the unmodified five-second server corpse grace expires.
    const float ServerDeadline = 4.5f;
    const float OwnerDeadline = 3.8f;
    static DramaticDeathsMultiplayerCompatibility instance;
    Type delayerType;
    FieldInfo dyingField, diedField;
    MethodInfo completeMethod, onDeathMethod, onSetEntityMethod;
    bool incompatibleLogged;
    int probeFrame = -1;
    bool modAvailable;
    bool serverRegistered, clientRegistered, advertised, advertisedValue, sessionEnabled, localReady;
    NetworkConnection clientConnection;
    float nextMaintenance;
    readonly Dictionary<NetworkConnectionToClient, bool> capabilities = new Dictionary<NetworkConnectionToClient, bool>();
    readonly Dictionary<uint, Actor> actors = new Dictionary<uint, Actor>();
    readonly List<uint> expired = new List<uint>();
    // Only unfinished owner corpses need a visual preview. The real loot object
    // remains inactive and follows exactly the existing server-confirmed handoff.
    readonly List<Actor> corpsePreviews = new List<Actor>();
    MaterialPropertyBlock previewProperties;
    readonly List<NetworkConnectionToClient> stalePeers = new List<NetworkConnectionToClient>();

    sealed class Actor
    {
        public uint id;
        public DaggerfallEntityBehaviour behaviour;
        public DaggerfallEntity entity;
        public DaggerfallEntity.OnDeathHandler onDeath;
        public DaggerfallEntityBehaviour.OnSetEntityHandler onSet;
        public bool deathSeen, decisionSeen, delayed, ownerLocal, routineStarted, reported, finished;
        public float deathTime, decisionTime;
        public NetworkConnectionToClient remoteOwner;
        public MonoBehaviour delayer;
        public DaggerfallLoot hiddenCorpse;
        public MeshRenderer[] previewRenderers;
        public string previewArea;
        public Transform previewRoot;
        public bool serverConfirmedCorpse;
        public Vector3 direction;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Boot()
    {
        if (instance != null) return;
        var go = new GameObject("MP Dramatic Deaths Compatibility");
        DontDestroyOnLoad(go);
        go.AddComponent<DramaticDeathsMultiplayerCompatibility>();
    }

    void Awake()
    {
        if (instance != null && instance != this) { Destroy(this); return; }
        instance = this;
        DynamicEnemyAuthority.LocalActorUpdate += OnActorUpdate;
        GameManager.OnEnemySpawn += OnSpawn;
        EnemyDeath.OnEnemyDeath += OnCorpseCompleted;
    }

    void OnDestroy()
    {
        if (instance != this) return;
        DynamicEnemyAuthority.LocalActorUpdate -= OnActorUpdate;
        GameManager.OnEnemySpawn -= OnSpawn;
        EnemyDeath.OnEnemyDeath -= OnCorpseCompleted;
        ClearActors();
        if (serverRegistered && NetworkServer.active) NetworkServer.UnregisterHandler<DDMPHello>();
        if (serverRegistered && NetworkServer.active) NetworkServer.UnregisterHandler<DDMPSettled>();
        if (clientRegistered && NetworkClient.active)
        {
            NetworkClient.UnregisterHandler<DDMPSession>();
            NetworkClient.UnregisterHandler<DDMPDecision>();
            NetworkClient.UnregisterHandler<DDMPFinish>();
        }
        instance = null;
    }

    void Update()
    {
        bool server = NetworkServer.active;
        bool client = NetworkClient.active && !server;
        if (server != serverRegistered)
        {
            ClearActors(); capabilities.Clear(); sessionEnabled = false;
            serverRegistered = server;
            if (server)
            {
                NetworkServer.RegisterHandler<DDMPHello>(OnHello);
                NetworkServer.RegisterHandler<DDMPSettled>(OnSettled);
            }
        }
        if (client != clientRegistered || (client && !ReferenceEquals(clientConnection, NetworkClient.connection)))
        {
            ClearActors(); advertised = false; sessionEnabled = false;
            clientRegistered = client;
            clientConnection = client ? NetworkClient.connection : null;
            if (client)
            {
                NetworkClient.ReplaceHandler<DDMPSession>(OnSession);
                NetworkClient.ReplaceHandler<DDMPDecision>(OnDecision);
                NetworkClient.ReplaceHandler<DDMPFinish>(OnFinish);
            }
        }
        if (!server && !client) { localReady = false; return; }
        bool ready = LocalModReady();
        if (ready && !localReady)
        {
            // Subscribe after the installed mod has registered its normal spawn listener.
            // No generic spawn event is raised for network replicas.
            GameManager.OnEnemySpawn -= OnSpawn;
            GameManager.OnEnemySpawn += OnSpawn;
        }
        localReady = ready;
        if (client && NetworkClient.ready && clientConnection != null && clientConnection.isAuthenticated &&
            (!advertised || advertisedValue != localReady))
        {
            NetworkClient.Send(new DDMPHello { enabled = localReady });
            advertised = true; advertisedValue = localReady;
        }
        if (Time.unscaledTime >= nextMaintenance)
        {
            nextMaintenance = Time.unscaledTime + 0.5f;
            if (server)
            {
                stalePeers.Clear();
                foreach (var peer in capabilities)
                    if (!PeerValid(peer.Key)) stalePeers.Add(peer.Key);
                foreach (var peer in stalePeers) capabilities.Remove(peer);
                RefreshSession();
            }
            expired.Clear();
            foreach (var pair in actors)
            {
                var a = pair.Value;
                if (a.behaviour == null || a.behaviour.netId != a.id ||
                    (client && !NetworkClient.spawned.ContainsKey(a.id)) ||
                    (!sessionEnabled && !localReady && !a.deathSeen && !a.decisionSeen))
                    expired.Add(pair.Key);
            }
            foreach (uint id in expired) { Untrack(actors[id]); actors.Remove(id); }
        }
    }

    static bool PeerValid(NetworkConnectionToClient peer)
    {
        NetworkConnectionToClient current;
        return peer != null && peer != NetworkServer.localConnection && peer.isAuthenticated && peer.isReady &&
            NetworkServer.connections.TryGetValue(peer.connectionId, out current) && ReferenceEquals(peer, current);
    }

    void OnHello(NetworkConnection sender, DDMPHello message)
    {
        var peer = sender as NetworkConnectionToClient;
        if (!PeerValid(peer)) return;
        capabilities[peer] = message.enabled;
        RefreshSession();
        peer.Send(new DDMPSession { enabled = sessionEnabled });
        Debug.Log(Prefix + "Owner capability conn=" + peer.connectionId + " enabled=" + message.enabled);
    }

    void RefreshSession()
    {
        bool enabled = localReady;
        foreach (var peer in capabilities)
            if (peer.Value && PeerValid(peer.Key)) { enabled = true; break; }
        if (enabled == sessionEnabled) return;
        sessionEnabled = enabled;
        foreach (var peer in capabilities)
            if (PeerValid(peer.Key)) peer.Key.Send(new DDMPSession { enabled = enabled });
    }

    void OnSession(DDMPSession message) { sessionEnabled = message.enabled; }

    void OnSpawn(GameObject enemy)
    {
        if (enemy == null || (!sessionEnabled && !localReady)) return;
        var b = enemy.GetComponent<DaggerfallEntityBehaviour>();
        // Pre-network and single-player actors remain untouched. LocalActorUpdate
        // covers the normal pre-Spawn event order once the actor has its netId.
        if (b != null && b.netId != 0 && enemy.GetComponent<DynamicEnemyAuthority>() != null)
        {
            var a = Track(b);
            if (a != null && !a.deathSeen && !a.decisionSeen) RemoveInstalledObserverHandler(b);
        }
    }

    void OnActorUpdate(DynamicEnemyAuthority authority)
    {
        if ((!sessionEnabled && !localReady) || authority == null || authority.netId == 0) return;
        Actor existing;
        if (actors.TryGetValue(authority.netId, out existing) && existing.behaviour != null) return;
        Track(authority.GetComponent<DaggerfallEntityBehaviour>());
    }

    Actor Track(DaggerfallEntityBehaviour b)
    {
        if (b == null || b.netId == 0 || !(b.Entity is EnemyEntity) || b.GetComponent<EnemyDeath>() == null) return null;
        Actor a;
        if (actors.TryGetValue(b.netId, out a))
        {
            if (a.behaviour == b) return a;
            Untrack(a); actors.Remove(b.netId);
        }
        a = new Actor { id = b.netId, behaviour = b, entity = b.Entity };
        // Detach just this installed mod's own listener from network replicas.
        // All vanilla/quest/other mod death listeners remain subscribed.
        RemoveInstalledObserverHandler(b);
        a.onDeath = entity => OnActorDeath(a, entity);
        a.onSet = (oldEntity, newEntity) =>
        {
            if (oldEntity != null) oldEntity.OnDeath -= a.onDeath;
            a.entity = newEntity;
            if (newEntity is EnemyEntity) newEntity.OnDeath += a.onDeath;
        };
        b.OnSetEntity += a.onSet;
        a.entity.OnDeath += a.onDeath;
        actors.Add(a.id, a);
        return a;
    }

    void RemoveInstalledObserverHandler(DaggerfallEntityBehaviour b)
    {
        try
        {
            if (DetachDelayers(b))
            {
                var vanilla = b.GetComponent<EnemyDeath>();
                if (vanilla != null) vanilla.enabled = true;
            }
        }
        catch (Exception ex) { Debug.LogWarning(Prefix + "Could not detach installed handler: " + ex.GetBaseException().Message); }
    }

    void Untrack(Actor a)
    {
        if (a.entity != null) a.entity.OnDeath -= a.onDeath;
        if (a.behaviour != null) a.behaviour.OnSetEntity -= a.onSet;
        StopCorpsePreview(a);
        if (a.hiddenCorpse != null)
        {
            // Native server publication is ordered before the reliable network destroy.
            // Do not expose the owner's provisional inventory before that destroy.
            if (a.serverConfirmedCorpse && NetworkClient.active && !NetworkClient.spawned.ContainsKey(a.id))
                a.hiddenCorpse.gameObject.SetActive(true);
            else Destroy(a.hiddenCorpse.gameObject);
            a.hiddenCorpse = null;
        }
    }

    void ClearActors()
    {
        StopAllCoroutines();
        foreach (var a in actors.Values) Untrack(a);
        actors.Clear();
    }

    void OnActorDeath(Actor a, DaggerfallEntity entity)
    {
        var b = a.behaviour;
        if (b == null || a.deathSeen || a.finished || entity != b.Entity || entity.CurrentHealth > 0) return;
        a.deathSeen = true;
        a.deathTime = Time.time;
        if (b.isServer && NetworkServer.active)
        {
            a.remoteOwner = RemoteOwner(b);
            bool capable;
            a.delayed = a.remoteOwner == null ? localReady :
                PeerValid(a.remoteOwner) && capabilities.TryGetValue(a.remoteOwner, out capable) && capable;
            a.decisionSeen = true;
            a.ownerLocal = a.delayed && a.remoteOwner == null;
            a.decisionTime = Time.time;
            var motor = b.GetComponent<EnemyMotor>();
            a.direction = motor != null ? motor.KnockbackDirection : Vector3.zero;
            if (a.delayed)
            {
                HoldVanilla(b);
                PauseAuthorityChecksForDeath(b);
                StartCoroutine(ServerDeath(a));
                Debug.Log(Prefix + "Begin net=" + a.id + " remoteOwner=" + (a.remoteOwner != null));
            }
            // Clients in a session with this optional behaviour may have held their
            // local vanilla corpse for the server's reliable decision.
            if (sessionEnabled || a.delayed)
                foreach (var peer in capabilities)
                    if (PeerValid(peer.Key)) peer.Key.Send(new DDMPDecision {
                        enemy = a.id, delayed = a.delayed, owner = a.delayed && peer.Key == a.remoteOwner, direction = a.direction });
            if (!a.delayed) a.finished = true;
        }
        else if (b.isClientOnly && (sessionEnabled || localReady || a.decisionSeen))
        {
            if (!a.decisionSeen || a.delayed)
            {
                HoldVanilla(b);
                StartCoroutine(ClientDeath(a));
            }
            else EnableVanilla(b);
        }
    }

    void OnDecision(DDMPDecision message)
    {
        if (NetworkServer.active) return;
        NetworkIdentity identity;
        if (!NetworkClient.spawned.TryGetValue(message.enemy, out identity) || identity == null) return;
        var a = Track(identity.GetComponent<DaggerfallEntityBehaviour>());
        if (a == null || a.finished || a.decisionSeen) return;
        a.decisionSeen = true; a.delayed = message.delayed; a.ownerLocal = message.owner;
        a.direction = message.direction; a.decisionTime = Time.time;
        if (!a.delayed) { EnableVanilla(a.behaviour); a.finished = true; return; }
        HoldVanilla(a.behaviour);
        // If a lethal health RPC preceded our lifecycle hook, start from the
        // already-raised death. Do not raise DFU's quest/death event a second time.
        if (!a.deathSeen && a.behaviour.Entity.CurrentHealth <= 0)
        {
            a.deathSeen = true; a.deathTime = Time.time;
            StartCoroutine(ClientDeath(a));
        }
    }

    static void EnableVanilla(DaggerfallEntityBehaviour b)
    {
        if (b == null) return;
        var vanilla = b.GetComponent<EnemyDeath>();
        if (vanilla != null) vanilla.enabled = true;
    }

    void StartOwner(Actor a)
    {
        if (a.routineStarted || a.behaviour == null || !a.behaviour.gameObject.activeInHierarchy) return;
        a.routineStarted = true;
        try
        {
            a.delayer = AttachOwnerDelayer(a.behaviour);
            if (a.delayer == null) return;
            var motor = a.behaviour.GetComponent<EnemyMotor>();
            if (motor != null && motor.KnockbackDirection.sqrMagnitude < 0.0001f && a.direction.sqrMagnitude >= 0.0001f)
                motor.KnockbackDirection = a.direction;
            onDeathMethod.Invoke(a.delayer, new object[] { a.behaviour.Entity });
            Debug.Log(Prefix + "Owner mod routine started net=" + a.id);
        }
        catch (Exception ex) { Debug.LogWarning(Prefix + "Owner start failed: " + ex.GetBaseException().Message); }
    }

    void OnCorpseCompleted(object sender, EventArgs args)
    {
        if (!NetworkClient.active || NetworkServer.active) return;
        var death = sender as EnemyDeath;
        var b = death != null ? death.GetComponent<DaggerfallEntityBehaviour>() : null;
        Actor a;
        if (b == null || !actors.TryGetValue(b.netId, out a) || a.behaviour != b ||
            !a.delayed || !a.ownerLocal || a.finished || b.CorpseLootContainer == null) return;
        // The installed mod raises this native event after populating its corpse.
        // Keep the real provisional loot inactive, but show its visual immediately.
        HideOwnerCorpse(a, b.CorpseLootContainer);
    }

    void HideOwnerCorpse(Actor a, DaggerfallLoot corpse)
    {
        if (a.hiddenCorpse == corpse && corpse != null && !corpse.gameObject.activeSelf) return;
        StopCorpsePreview(a);
        a.hiddenCorpse = corpse;
        if (corpse == null) return;
        try
        {
            // Snapshot only currently visible mesh renderers, before disabling
            // the loot object (the culler may change renderer flags on disable).
            Transform root;
            string area = LootCatcher.CurrentCorpseArea(out root);
            if (!string.IsNullOrEmpty(area) && root != null && corpse.gameObject.activeInHierarchy &&
                (corpse.transform == root || corpse.transform.IsChildOf(root)))
            {
                var visible = new List<MeshRenderer>();
                foreach (var renderer in corpse.GetComponentsInChildren<MeshRenderer>())
                {
                    if (renderer == null || !renderer.enabled || renderer.forceRenderingOff) continue;
                    var filter = renderer.GetComponent<MeshFilter>();
                    if (filter != null && filter.sharedMesh != null) visible.Add(renderer);
                }
                if (visible.Count != 0)
                {
                    a.previewRenderers = visible.ToArray();
                    a.previewArea = area;
                    a.previewRoot = root;
                    corpsePreviews.Add(a);
                }
            }
        }
        catch (Exception ex)
        {
            StopCorpsePreview(a);
            Debug.LogWarning(Prefix + "Corpse visual preview unavailable: " + ex.GetBaseException().Message);
        }
        // Always preserve the original interaction/inventory restriction,
        // including if the visual preview cannot be rendered.
        corpse.gameObject.SetActive(false);
    }

    void StopCorpsePreview(Actor a)
    {
        corpsePreviews.Remove(a);
        a.previewRenderers = null;
        a.previewArea = null;
        a.previewRoot = null;
    }

    void LateUpdate()
    {
        if (corpsePreviews.Count == 0 || !NetworkClient.active || NetworkServer.active) return;
        Camera camera = Camera.main;
        if (camera == null) return;
        Transform root;
        string area = LootCatcher.CurrentCorpseArea(out root);
        for (int i = corpsePreviews.Count - 1; i >= 0; i--)
        {
            var a = corpsePreviews[i];
            var corpse = a.hiddenCorpse;
            // Never render across a layout change or over the active real corpse.
            if (corpse == null || corpse.gameObject.activeSelf || root == null ||
                root != a.previewRoot || area != a.previewArea || !root.gameObject.activeInHierarchy ||
                (corpse.transform != root && !corpse.transform.IsChildOf(root)))
            {
                StopCorpsePreview(a);
                continue;
            }
            try
            {
                if (previewProperties == null) previewProperties = new MaterialPropertyBlock();
                foreach (var renderer in a.previewRenderers)
                {
                    if (renderer == null) continue;
                    var filter = renderer.GetComponent<MeshFilter>();
                    var mesh = filter != null ? filter.sharedMesh : null;
                    if (mesh == null) continue;
                    // Read the actual marker's transform, including authoritative
                    // position corrections and negative (mirrored) scale.
                    Transform t = renderer.transform;
                    Matrix4x4 matrix = t.localToWorldMatrix;
                    var billboard = renderer.GetComponent<Billboard>();
                    if (billboard != null && billboard.enabled)
                    {
                        Vector3 forward = camera.transform.forward;
                        Vector3 view = -new Vector3(forward.x, billboard.FaceY ? forward.y : 0f, forward.z);
                        if (view.sqrMagnitude > 0.000001f)
                        {
                            // Same camera-facing orientation as a regular DFU
                            // billboard, without moving or enabling the loot object.
                            Quaternion turn = Quaternion.LookRotation(view) * Quaternion.Inverse(t.rotation);
                            matrix = Matrix4x4.Translate(t.position) * Matrix4x4.Rotate(turn) *
                                Matrix4x4.Translate(-t.position) * matrix;
                        }
                    }
                    var materials = renderer.sharedMaterials;
                    int count = Mathf.Min(mesh.subMeshCount, materials.Length);
                    for (int sub = 0; sub < count; sub++)
                    {
                        if (materials[sub] == null) continue;
                        previewProperties.Clear();
                        renderer.GetPropertyBlock(previewProperties, sub);
                        if (previewProperties.isEmpty) renderer.GetPropertyBlock(previewProperties);
                        // One-frame rendering only: no GameObject, collider, loot
                        // component, item collection, network ID or RPC is created.
                        Graphics.DrawMesh(mesh, matrix, materials[sub], renderer.gameObject.layer,
                            camera, sub, previewProperties, renderer.shadowCastingMode, renderer.receiveShadows);
                    }
                }
            }
            catch (Exception ex)
            {
                StopCorpsePreview(a);
                Debug.LogWarning(Prefix + "Corpse visual preview stopped: " + ex.GetBaseException().Message);
            }
        }
    }

    IEnumerator ClientDeath(Actor a)
    {
        // Finish the original event dispatch and any deferred Destroy of the old mod component.
        yield return null;
        while (NetworkClient.active && !NetworkServer.active && a.behaviour != null && !a.finished)
        {
            var b = a.behaviour;
            if (!a.decisionSeen)
            {
                // A server paused in UI may not decide until its normal death event runs.
                // Do not wait forever if the peer disconnects or no decision arrives.
                if (Time.time - a.deathTime >= 5f) { EnableVanilla(b); a.finished = true; yield break; }
            }
            else if (!a.delayed) { EnableVanilla(b); yield break; }
            else if (a.ownerLocal && b.hasAuthority && !a.reported)
            {
                StartOwner(a);
                if (b.CorpseLootContainer != null || a.delayer == null || Time.time - a.decisionTime >= OwnerDeadline)
                {
                    if (b.CorpseLootContainer == null)
                    {
                        RemoveInstalledObserverHandler(b);
                        HoldVanilla(b);
                    }
                    // Do not allow this provisional client inventory to initialize the server ledger.
                    HideOwnerCorpse(a, b.CorpseLootContainer);
                    ReportOwner(a);
                    a.reported = true;
                }
            }
            else if (!a.ownerLocal && b.gameObject.activeInHierarchy) ShowHurt(b);
            yield return null;
        }
    }

    IEnumerator ServerDeath(Actor a)
    {
        yield return null;
        var b = a.behaviour;
        if (a.ownerLocal) StartOwner(a);
        while (NetworkServer.active && b != null && !a.finished && b.CorpseLootContainer == null &&
            Time.time - a.deathTime < ServerDeadline)
        {
            if (!a.ownerLocal && b.gameObject.activeInHierarchy) ShowHurt(b);
            yield return null;
        }
        if (!NetworkServer.active || b == null || a.finished) yield break;
        // The native server grace coroutine still publishes and destroys the enemy.
        // Fall back before its five-second deadline, never bypass quest processing.
        FinishServer(a, false, default(DDMPSettled));
    }

    void OnSettled(NetworkConnection sender, DDMPSettled message)
    {
        Actor a;
        var peer = sender as NetworkConnectionToClient;
        if (!PeerValid(peer) || !actors.TryGetValue(message.enemy, out a) || a.finished || !a.delayed ||
            a.remoteOwner != peer || a.behaviour == null || RemoteOwner(a.behaviour) != peer ||
            a.behaviour.Entity == null || a.behaviour.Entity.CurrentHealth > 0 ||
            !Finite(message.pose) || !Finite(message.corpseOffset) || message.corpseOffset.sqrMagnitude > 400f) return;
        // Quest callbacks may finish later than the owner animation. Wait within the
        // existing grace period rather than forcing an unfinished quest's corpse.
        StartCoroutine(FinishWhenQuestReady(a, message));
    }

    IEnumerator FinishWhenQuestReady(Actor a, DDMPSettled message)
    {
        while (NetworkServer.active && a.behaviour != null && !a.finished && Time.time - a.deathTime < ServerDeadline)
        {
            if (QuestReady(a.behaviour)) { FinishServer(a, true, message); yield break; }
            yield return null;
        }
    }

    void FinishServer(Actor a, bool ownerReported, DDMPSettled message)
    {
        if (a.finished || a.behaviour == null) return;
        var b = a.behaviour;
        a.finished = true;
        try
        {
            if (b.CorpseLootContainer == null && QuestReady(b))
            {
                bool accepted = false;
                if (ownerReported && RemoteOwner(b) == a.remoteOwner)
                {
                    try { accepted = TryApplyOwnerPose(b, message.pose); }
                    catch (Exception ex) { Debug.LogWarning(Prefix + "Final pose rejected: " + ex.GetBaseException().Message); }
                }
                RemoveInstalledObserverHandler(b);
                CompleteVanilla(b);
                if (b.CorpseLootContainer != null && ownerReported && message.hasCorpse)
                {
                    if (accepted) b.CorpseLootContainer.transform.position = b.transform.position + message.corpseOffset;
                    LootCatcher.SetCorpseHorizontalMirror(b.CorpseLootContainer, message.mirrored);
                }
                Debug.Log(Prefix + "Server corpse net=" + a.id + " finalPoseAccepted=" + accepted + " corpse=" + (b.CorpseLootContainer != null));
            }
            else if (b.CorpseLootContainer == null)
                Debug.LogWarning(Prefix + "Quest not ready at grace limit net=" + a.id);
        }
        catch (Exception ex) { Debug.LogError(Prefix + "Server completion failed: " + ex.GetBaseException().Message); }
        // For a completed host-owned mod the original routine has already created
        // the corpse; for remote owners the server creates only the native corpse.
        SendFinish(a);
    }

    void SendFinish(Actor a)
    {
        bool corpse = a.behaviour != null && a.behaviour.CorpseLootContainer != null;
        foreach (var peer in capabilities)
            if (PeerValid(peer.Key)) peer.Key.Send(new DDMPFinish { enemy = a.id, hasCorpse = corpse });
    }

    void OnFinish(DDMPFinish message)
    {
        Actor a;
        if (!actors.TryGetValue(message.enemy, out a) || a.finished) return;
        a.finished = true;
        if (a.behaviour != null && a.behaviour.CorpseLootContainer == null)
        {
            RemoveInstalledObserverHandler(a.behaviour);
            HoldVanilla(a.behaviour);
        }
        // The server publishes the final corpse and authoritative loot before
        // destroying the enemy. Do not wait for the half-second maintenance pass.
        a.serverConfirmedCorpse = message.hasCorpse;
        if (!a.serverConfirmedCorpse) StopCorpsePreview(a);
        if (a.serverConfirmedCorpse && a.hiddenCorpse != null)
            StartCoroutine(RevealConfirmedCorpse(a));
    }

    IEnumerator RevealConfirmedCorpse(Actor a)
    {
        // Only a dying owner starts this short wait; living actors are not polled.
        while (NetworkClient.active && !NetworkServer.active && a.hiddenCorpse != null)
        {
            Actor current;
            if (!actors.TryGetValue(a.id, out current) || !ReferenceEquals(current, a)) yield break;
            if (!NetworkClient.spawned.ContainsKey(a.id))
            {
                // Reliable corpse publication precedes the despawn. The ordinary
                // maintenance cleanup remains a fallback, not the visual timer.
                StopCorpsePreview(a);
                a.hiddenCorpse.gameObject.SetActive(true);
                a.hiddenCorpse = null;
                yield break;
            }
            yield return null;
        }
    }

    // Final position transport stays in the adapter. Reuse the pre-existing owner
    // publication and travel guards; do not add a death protocol to EnemyWorldPosition.
    static readonly FieldInfo nextPublish = typeof(EnemyWorldPosition).GetField("nextOwnerWorldPublishTime", InstanceMembers);
    static readonly MethodInfo publishWorld = typeof(EnemyWorldPosition).GetMethod("PublishAuthorityWorldPositionIfNeeded", InstanceMembers);
    static readonly FieldInfo lastUnity = typeof(EnemyWorldPosition).GetField("lastUnityPos", InstanceMembers);
    static readonly MethodInfo normalize = typeof(EnemyWorldPosition).GetMethod("NormalizeExteriorUnityOffset", InstanceMembers);

    static void ReportOwner(Actor a)
    {
        var b = a.behaviour;
        var world = b.GetComponent<EnemyWorldPosition>();
        if (world != null)
        {
            try { nextPublish?.SetValue(world, 0f); publishWorld?.Invoke(world, null); }
            catch (Exception ex) { Debug.LogWarning(Prefix + "Final world publication failed: " + ex.GetBaseException().Message); }
        }
        Vector3 pose = b.transform.position;
        if (world != null && !IsDungeon(world) && GameManager.Instance != null && GameManager.Instance.StreamingWorld != null)
            pose.y -= GameManager.Instance.StreamingWorld.WorldCompensation.y;
        var corpse = b.CorpseLootContainer;
        NetworkClient.Send(new DDMPSettled {
            enemy = a.id, pose = pose, hasCorpse = corpse != null,
            corpseOffset = corpse != null ? corpse.transform.position - b.transform.position : Vector3.zero,
            mirrored = corpse != null && corpse.transform.localScale.x < 0f });
        Debug.Log(Prefix + "Owner settled net=" + a.id + " corpse=" + (corpse != null));
    }

    static bool IsDungeon(EnemyWorldPosition world)
    { return world.isDungeonSpawn || !string.IsNullOrEmpty(world.PresentationDungeonInstanceId); }
    static bool Finite(Vector3 v) { return !float.IsNaN(v.sqrMagnitude) && !float.IsInfinity(v.sqrMagnitude); }

    static bool TryApplyOwnerPose(DaggerfallEntityBehaviour b, Vector3 pose)
    {
        var world = b.GetComponent<EnemyWorldPosition>();
        var authority = b.GetComponent<DynamicEnemyAuthority>();
        if (world == null || !world.initialized || lastUnity == null || normalize == null ||
            (authority != null && authority.PersistentOwnerPlayerNetId != 0)) return false;
        bool dungeon = IsDungeon(world);
        if (!dungeon && GameManager.Instance != null && GameManager.Instance.StreamingWorld != null)
            pose.y += GameManager.Instance.StreamingWorld.WorldCompensation.y;
        Vector3 delta = pose - b.transform.position;
        if (!Finite(delta) || Mathf.Abs(delta.x) > 32768f || Mathf.Abs(delta.z) > 32768f) return false;
        if (!dungeon) delta = (Vector3)normalize.Invoke(world, new object[] { delta });
        if (delta.sqrMagnitude > 400f) return false;
        Vector3 final = b.transform.position + delta;
        if (world.isInteriorSpawn && !dungeon)
        {
            Vector3 unsampled = final - (Vector3)lastUnity.GetValue(world);
            if (unsampled.x * unsampled.x + unsampled.z * unsampled.z >= 144f) return false;
            world.worldX += Mathf.RoundToInt(unsampled.x * 40f);
            world.worldZ += Mathf.RoundToInt(unsampled.z * 40f);
            world.mapPixel = MapsFile.WorldCoordToMapPixel(world.worldX, world.worldZ);
        }
        b.transform.position = final;
        lastUnity.SetValue(world, final);
        return true;
    }

    bool Bind(Type type)
    {
        if (type == null || type.FullName != DelayerName) return false;
        if (delayerType == type && completeMethod != null) return true;
        var dying = type.GetField("dying", InstanceMembers);
        var died = type.GetField("died", InstanceMembers);
        var complete = type.GetMethod("CompleteDeath", InstanceMembers, null, new[] { typeof(bool) }, null);
        var onDeath = type.GetMethod("EnemyEntity_OnDeath", InstanceMembers, null, new[] { typeof(DaggerfallEntity) }, null);
        var onSet = type.GetMethod("EntityBehaviour_OnSetEntity", InstanceMembers, null,
            new[] { typeof(DaggerfallEntity), typeof(DaggerfallEntity) }, null);
        if (dying == null || dying.FieldType != typeof(IEnumerator) || died == null ||
            died.FieldType != typeof(bool) || complete == null || onDeath == null || onSet == null)
        {
            if (!incompatibleLogged)
            {
                incompatibleLogged = true;
                Debug.LogWarning(Prefix + "Installed mod has an unsupported death-handler layout.");
            }
            return false;
        }
        delayerType = type;
        dyingField = dying; diedField = died; completeMethod = complete;
        onDeathMethod = onDeath; onSetEntityMethod = onSet;
        Debug.Log(Prefix + "Bound installed death handler by reflection.");
        return true;
    }

    MonoBehaviour FindDelayer(DaggerfallEntityBehaviour behaviour)
    {
        if (behaviour == null) return null;
        if (delayerType != null)
            return behaviour.GetComponent(delayerType) as MonoBehaviour;
        foreach (var component in behaviour.GetComponents<MonoBehaviour>())
            if (component != null && component.GetType().FullName == DelayerName && Bind(component.GetType()))
                return component;
        return null;
    }

    bool ModAvailable()
    {
        if (probeFrame == Time.frameCount) return modAvailable;
        probeFrame = Time.frameCount;
        var manager = ModManager.Instance;
        var mod = manager != null ? manager.GetMod("Dramatic Deaths") : null;
        modAvailable = mod != null && mod.Enabled && mod.IsReady;
        return modAvailable;
    }

    bool BindInstalledType()
    {
        if (delayerType != null && completeMethod != null) return true;
        // DFU loads dfmod assemblies at runtime. Resolve the specific installed
        // type, including spawn paths which invoke the mod event AFTER Spawn().
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type type = assembly.GetType(DelayerName, false);
            if (type != null && Bind(type)) return true;
        }
        return false;
    }

    // Keep this compatibility-only pause here, not in DynamicEnemyAuthority.
    // These are existing coroutine handles, not the movement/observer/network
    // routines. A dying enemy is already scheduled for bounded server cleanup;
    // never stop all coroutines or change authority/ownership to hold it.
    static readonly FieldInfo authorityRoutineField = typeof(DynamicEnemyAuthority).GetField("retainedAuthorityRoutine", InstanceMembers);
    static readonly MethodInfo cancelDistanceCleanupMethod = typeof(DynamicEnemyAuthority).GetMethod(
        "CancelDestroyCountdown", InstanceMembers, null, Type.EmptyTypes, null);
    static bool authorityPauseWarningLogged;

    static void PauseAuthorityChecksForDeath(DaggerfallEntityBehaviour behaviour)
    {
        if (!NetworkServer.active || behaviour == null || !behaviour.isServer || behaviour.netId == 0) return;
        var authority = behaviour.GetComponent<DynamicEnemyAuthority>();
        if (authority == null) return;
        try
        {
            if (authorityRoutineField == null || authorityRoutineField.FieldType != typeof(Coroutine) ||
                cancelDistanceCleanupMethod == null)
                throw new MissingMemberException("Existing authority coroutine/cleanup handle unavailable.");
            // Cancel an already scheduled distance cleanup as well. The normal
            // death-grace coroutine on GameManager still owns destruction.
            cancelDistanceCleanupMethod.Invoke(authority, null);
            var routine = authorityRoutineField.GetValue(authority) as Coroutine;
            if (routine == null) return; // already paused, or Start has not run yet
            authority.StopCoroutine(routine);
            authorityRoutineField.SetValue(authority, null);
            Debug.Log(Prefix + "Paused proximity authority checks for dying enemy net=" + behaviour.netId);
        }
        catch (Exception ex)
        {
            // If a future base revision changes its private implementation,
            // retain normal authority behavior and the existing death fallback.
            if (!authorityPauseWarningLogged)
            {
                authorityPauseWarningLogged = true;
                Debug.LogWarning(Prefix + "Could not pause authority checks; using normal authority and death fallback: " + ex.GetBaseException().Message);
            }
        }
    }

    static NetworkConnectionToClient RemoteOwner(DaggerfallEntityBehaviour behaviour)
    {
        var owner = behaviour.netIdentity != null ? behaviour.netIdentity.connectionToClient : null;
        return owner != null && owner != NetworkServer.localConnection ? owner : null;
    }

    bool LocalModReady()
    {
        try { return ModAvailable() && BindInstalledType(); }
        catch (Exception ex) { Debug.LogWarning(Prefix + "Mod probe failed: " + ex.GetBaseException().Message); return false; }
    }

    MonoBehaviour AttachOwnerDelayer(DaggerfallEntityBehaviour behaviour)
    {
        if (!LocalModReady() || !(behaviour.Entity is EnemyEntity) ||
            behaviour.GetComponent<EnemyDeath>() == null || behaviour.GetComponent<EnemyMotor>() == null ||
            behaviour.GetComponent<DaggerfallEnemy>() == null) return null;
        var delayer = FindDelayer(behaviour);
        if (delayer == null)
        {
            delayer = behaviour.gameObject.AddComponent(delayerType) as MonoBehaviour;
            Debug.Log(Prefix + "Attached owner death handler net=" + behaviour.netId);
        }
        return delayer;
    }

    // Remove ONLY the installed mod's subscriptions. Disabling a MonoBehaviour
    // alone does not remove its Entity.OnDeath delegate. Never fire OnEnemySpawn.
    bool DetachDelayers(DaggerfallEntityBehaviour behaviour)
    {
        var first = FindDelayer(behaviour);
        if (first == null) return false;
        foreach (var component in behaviour.GetComponents(delayerType))
        {
            var delayer = component as MonoBehaviour;
            if (delayer == null) continue;
            CancelRoutine(delayer);
            diedField.SetValue(delayer, true);
            if (behaviour.Entity != null)
                behaviour.Entity.OnDeath -= (DaggerfallEntity.OnDeathHandler)Delegate.CreateDelegate(
                    typeof(DaggerfallEntity.OnDeathHandler), delayer, onDeathMethod);
            behaviour.OnSetEntity -= (DaggerfallEntityBehaviour.OnSetEntityHandler)Delegate.CreateDelegate(
                typeof(DaggerfallEntityBehaviour.OnSetEntityHandler), delayer, onSetEntityMethod);
            delayer.enabled = false;
            Destroy(delayer);
        }
        return true;
    }

    void CancelRoutine(MonoBehaviour delayer)
    {
        var routine = dyingField.GetValue(delayer) as IEnumerator;
        if (routine != null) delayer.StopCoroutine(routine);
        dyingField.SetValue(delayer, null);
    }

    static void HoldVanilla(DaggerfallEntityBehaviour behaviour)
    {
        var vanilla = behaviour.GetComponent<EnemyDeath>();
        if (vanilla != null) vanilla.enabled = false;
    }

    static bool QuestReady(DaggerfallEntityBehaviour behaviour)
    {
        var quest = behaviour.GetComponent<QuestResourceBehaviour>();
        return quest == null || quest.IsFoeDead;
    }

    static void ShowHurt(DaggerfallEntityBehaviour behaviour)
    {
        // Pure dedicated servers and hidden observers have no presentation work.
        if (!NetworkClient.active) return;
        var authority = behaviour.GetComponent<DynamicEnemyAuthority>();
        if (authority != null && authority.IsLocalPresentationSuspended) return;
        var enemy = behaviour.GetComponent<DaggerfallEnemy>();
        var mobile = enemy != null ? enemy.MobileUnit : null;
        if (mobile != null && mobile.IsSetup) mobile.ChangeEnemyState(MobileStates.Hurt);
    }

    static void CompleteVanilla(DaggerfallEntityBehaviour behaviour)
    {
        if (behaviour == null || behaviour.CorpseLootContainer != null || !QuestReady(behaviour)) return;
        // EnemyDeath may have been disabled before its Start could run.
        // Initialize its ordinary DFU references and invoke its native completion;
        // do not reproduce the mod's (or DFU's) corpse/inventory generation code.
        var vanilla = behaviour.GetComponent<EnemyDeath>();
        var enemy = behaviour.GetComponent<DaggerfallEnemy>();
        if (vanilla == null || enemy == null || enemy.MobileUnit == null || !(behaviour.Entity is EnemyEntity))
            return;
        Type type = typeof(EnemyDeath);
        type.GetField("mobile", InstanceMembers)?.SetValue(vanilla, enemy.MobileUnit);
        type.GetField("entityBehaviour", InstanceMembers)?.SetValue(vanilla, behaviour);
        type.GetField("enemyEntity", InstanceMembers)?.SetValue(vanilla, behaviour.Entity);
        var complete = type.GetMethod("CompleteDeath", InstanceMembers, null, Type.EmptyTypes, null);
        if (complete != null) complete.Invoke(vanilla, null);
    }
}
