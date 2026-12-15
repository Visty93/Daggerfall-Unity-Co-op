using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;
using Mirror;
using DaggerfallCoop.API;
using DaggerfallCoop.ObjectSync;
using System.IO;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.MagicAndEffects;
using DaggerfallWorkshop.Game.Utility;
using DaggerfallWorkshop.Utility;
using DaggerfallWorkshop.Game.Utility.ModSupport;

[DefaultExecutionOrder(31000)]
public sealed class DragonRiderCompatibility : MonoBehaviour
{
    const string Address = "dfucoop.dragonrider.mount.v1";
    const string ShotChannel = "fireball";
    const string ImpactChannel = "impact";
    const string AttackAudioChannel = "attack-audio";
    const string AlternateFactory = "dragon-rider-alternate";
    static readonly System.Random cosmeticRandom = new System.Random();
    readonly Dictionary<uint, float> nextServerAttackAudio = new Dictionary<uint, float>();
    [Serializable]
    sealed class AttackAudio
    {
        public uint Owner;
        public ModWorldPose Pose;
        public int Sound;
    }
    struct MountAppearance
    {
        public float Scale, AlternateHeight;
    }
    const float ImpactTimeout = 60f;
    uint nextImpactId;
    float nextImpactScan;
    readonly List<SourceImpact> sourceImpacts = new List<SourceImpact>();
    readonly Dictionary<ulong, RemoteImpact> remoteImpacts = new Dictionary<ulong, RemoteImpact>();
    readonly HashSet<Light> seenImpactLights = new HashSet<Light>();
    readonly HashSet<GameObject> seenImpactFlames = new HashSet<GameObject>();
    readonly List<GameObject> impactRoots = new List<GameObject>();
    readonly List<Light> impactLights = new List<Light>();
    readonly List<GameObject> impactFlames = new List<GameObject>();
    readonly List<ulong> impactScratch = new List<ulong>();
    readonly Dictionary<uint, float> nextServerImpact = new Dictionary<uint, float>();

    [Serializable]
    sealed class ImpactFlame
    {
        public Vector3 Offset;
        public float Scale;
    }

    [Serializable]
    sealed class ImpactVisual
    {
        public uint Owner, Id;
        public bool Spawn;
        public int Mask;
        public ModWorldPose Pose;
        public ImpactFlame[] Flames;
        public Color Color;
        public float Range, Intensity;
    }

    sealed class SourceImpact
    {
        public uint Id;
        public int Mask;
        public Light Light;
        public GameObject[] Flames;
        public float Expires;
    }
    static readonly FieldInfo releasedField = typeof(DaggerfallMissile).GetField("missileReleased", BindingFlags.Instance | BindingFlags.NonPublic);
    static readonly FieldInfo impactField = typeof(DaggerfallMissile).GetField("impactDetected", BindingFlags.Instance | BindingFlags.NonPublic);
    static readonly FieldInfo directionField = typeof(DaggerfallMissile).GetField("direction", BindingFlags.Instance | BindingFlags.NonPublic);
    readonly List<PendingShot> pendingShots = new List<PendingShot>();
    readonly List<SourceShot> sourceShots = new List<SourceShot>();
    readonly Dictionary<ulong, RemoteShot> remoteShots = new Dictionary<ulong, RemoteShot>();
    readonly List<ulong> shotScratch = new List<ulong>();
    uint nextShotId;
    FieldInfo mountedTimerField, followerTimerField;
    float previousMountedTimer = float.NaN, previousFollowerTimer = float.NaN;
    float lastMountedLaunch = -100f, lastFollowerLaunch = -100f;
    static readonly FieldInfo lifespanField = typeof(DaggerfallMissile).GetField("lifespan", BindingFlags.Instance | BindingFlags.NonPublic);
    readonly HashSet<int> seenMissiles = new HashSet<int>();
    readonly Dictionary<uint, float> nextServerShot = new Dictionary<uint, float>();

    [Serializable]
    sealed class FireballVisual
    {
        public uint Owner, Id;
        public ModWorldPose Pose;
        public Vector3 Direction;
        public float Speed, Lifetime;
        public bool End, Hit, Lit;
        public int ImpactSound = -1;
    }

    sealed class PendingShot
    {
        public Vector3 Origin;
        public float Deadline;
    }
    sealed class SourceShot
    {
        public uint Id;
        public DaggerfallMissile Missile;
        public float Expires;
    }
    static DragonRiderCompatibility instance;
    FieldInfo mountedField, dragonField, instanceField, alternateField;
    float nextProbe, nextSample, nextCleanup, lastScale = 2.5f, lastSent = -1f;
    float lastAlternateHeight = 3.75f, lastSentAlternate = -1f;
    uint localId;
    bool modEnabled;
    readonly HashSet<uint> serverMounted = new HashSet<uint>();
    readonly Dictionary<uint, MountAppearance> mounted = new Dictionary<uint, MountAppearance>();
    readonly Dictionary<uint, View> views = new Dictionary<uint, View>();
    readonly List<uint> scratch = new List<uint>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Boot()
    {
        if (instance != null) return;
        var go = new GameObject("Dragon Rider MP Compatibility");
        DontDestroyOnLoad(go);
        go.AddComponent<DragonRiderCompatibility>();
    }

    void Awake()
    {
        instance = this;
        GenericModObjectSync.RegisterFactory(AlternateFactory, CaptureAlternateGeometry, CreateAlternateFollower);
        MultiplayerAPI.RegisterServerHandler(Address, AttackAudioChannel, ReceiveAttackAudio);
        MultiplayerAPI.RegisterClientHandler(Address, AttackAudioChannel, ShowAttackAudio);
        MultiplayerAPI.RegisterServerHandler(Address, "mount", ReceiveMount);
        MultiplayerAPI.SubscribeState(Address, ReceiveState, Reconcile);
        MultiplayerAPI.SessionEnded += ResetSession;
        MultiplayerAPI.RegisterServerHandler(Address, ShotChannel, ReceiveFireball);
        MultiplayerAPI.RegisterClientHandler(Address, ShotChannel, ShowFireball);
        MultiplayerAPI.RegisterServerHandler(Address, ImpactChannel, ReceiveImpact);
        MultiplayerAPI.RegisterClientHandler(Address, ImpactChannel, ShowImpact);
        Application.logMessageReceived += OnDragonLaunch;
    }

    void OnDestroy()
    {
        if (instance != this) return;
        MultiplayerAPI.UnregisterServerHandler(Address, AttackAudioChannel);
        MultiplayerAPI.UnregisterClientHandler(Address, AttackAudioChannel);
        MultiplayerAPI.UnregisterServerHandler(Address, "mount");
        MultiplayerAPI.UnsubscribeState(Address);
        MultiplayerAPI.SessionEnded -= ResetSession;
        MultiplayerAPI.UnregisterServerHandler(Address, ShotChannel);
        MultiplayerAPI.UnregisterClientHandler(Address, ShotChannel);
        MultiplayerAPI.UnregisterServerHandler(Address, ImpactChannel);
        MultiplayerAPI.UnregisterClientHandler(Address, ImpactChannel);
        Application.logMessageReceived -= OnDragonLaunch;
        ResetSession();
        instance = null;
    }

    void ResetSession()
    {
        foreach (var view in views.Values) view.Dispose();
        views.Clear(); mounted.Clear(); serverMounted.Clear();
        pendingShots.Clear(); sourceShots.Clear(); seenMissiles.Clear(); nextServerShot.Clear();
        foreach (var shot in remoteShots.Values) shot.Dispose();
        remoteShots.Clear(); shotScratch.Clear(); nextShotId = 0;
        previousMountedTimer = previousFollowerTimer = float.NaN;
        lastMountedLaunch = lastFollowerLaunch = -100f;
        foreach (var impact in remoteImpacts.Values) impact.Dispose();
        remoteImpacts.Clear(); sourceImpacts.Clear(); seenImpactLights.Clear(); seenImpactFlames.Clear();
        nextServerImpact.Clear(); impactRoots.Clear(); impactLights.Clear(); impactFlames.Clear(); impactScratch.Clear();
        nextImpactId = 0; nextImpactScan = 0f;
        nextServerAttackAudio.Clear();
        localId = 0; lastSent = -1f; lastScale = 2.5f;
        lastAlternateHeight = 3.75f; lastSentAlternate = -1f;
        nextProbe = nextSample = nextCleanup = 0f;
    }

    void ProbeMod()
    {
        var mod = ModManager.Instance != null ? ModManager.Instance.GetMod("Dragon Rider") : null;
        modEnabled = mod != null && mod.Enabled && mod.IsReady;
        if (!modEnabled || mountedField != null) return;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var type = assembly.GetType("DragonRider.DragonRider", false);
            if (type == null) continue;
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            mountedField = type.GetField("dragonMounted", flags);
            dragonField = type.GetField("dragonObject", flags);
            alternateField = type.GetField("settingAlternateSkin", flags);
            instanceField = type.GetField("instance", flags);
            const BindingFlags instanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            mountedTimerField = type.GetField("mountedFireballTimer", instanceFlags);
            followerTimerField = type.GetField("fireballCooldownTimer", instanceFlags);
            if (mountedField != null && mountedField.FieldType != typeof(bool)) mountedField = null;
            break;
        }
    }

    static bool ValidScale(float scale)
    {
        return !float.IsNaN(scale) && !float.IsInfinity(scale) && scale >= 0.1f && scale <= 10f;
    }

    void SampleLocal(float now)
    {
        uint id = MultiplayerAPI.LocalPlayerId;
        if (id == 0) return;
        if (id != localId) { localId = id; lastSent = -1f; lastSentAlternate = -1f; lastScale = 2.5f; lastAlternateHeight = 3.75f; }
        if (now >= nextProbe) { nextProbe = now + 1f; ProbeMod(); }
        bool riding = false, alternate = false;
        if (modEnabled && mountedField != null)
        {
            var controller = instanceField != null ? instanceField.GetValue(null) as MonoBehaviour : null;
            if (controller != null && controller.isActiveAndEnabled)
            {
                riding = (bool)mountedField.GetValue(null);
                var dragon = dragonField != null ? dragonField.GetValue(null) as GameObject : null;
                alternate = alternateField != null && alternateField.FieldType == typeof(bool) && (bool)alternateField.GetValue(null);
                if (dragon != null && dragon.activeInHierarchy)
                {
                    if (dragon.name == "DragonRider_AltBillboard")
                    {
                        if (now >= nextSample)
                        {
                            try { GenericModObjectSync.Track("dragon-rider", "alternate-dragon", dragon); }
                            catch (Exception) { }
                        }
                        float height = ReadAlternateGeometry(dragon).y * Mathf.Abs(dragon.transform.lossyScale.y);
                        if (ValidAlternateHeight(height)) lastAlternateHeight = height;
                    }
                    else if (ValidScale(dragon.transform.lossyScale.x)) lastScale = dragon.transform.lossyScale.x;
                }
            }
        }
        float value = riding ? lastScale : 0f;
        float altHeight = riding && alternate ? lastAlternateHeight : 0f;
        if (now < nextSample) return;
        nextSample = now + 0.1f;
        if ((lastSent == value && lastSentAlternate == altHeight) || (lastSent < 0 && value == 0))
        { lastSent = value; lastSentAlternate = altHeight; return; }
        var payload = new byte[8];
        Buffer.BlockCopy(BitConverter.GetBytes(value), 0, payload, 0, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(altHeight), 0, payload, 4, 4);
        if (MultiplayerAPI.SendToServer(Address, "mount", payload)) { lastSent = value; lastSentAlternate = altHeight; }
    }

    void ReceiveMount(ModMessageContext context, byte[] payload)
    {
        uint id = context.SenderPlayerId;
        if (!context.IsServer || id == 0 || payload == null || (payload.Length != 4 && payload.Length != 8)) return;
        float value = BitConverter.ToSingle(payload, 0);
        float alternateHeight = payload.Length == 8 ? BitConverter.ToSingle(payload, 4) : 0f;
        if (alternateHeight != 0f && !ValidAlternateHeight(alternateHeight)) return;
        if (value == 0f)
        {
            MultiplayerAPI.RemoveState(Address, id.ToString(), ulong.MaxValue);
            serverMounted.Remove(id);
        }
        else if (ValidScale(value))
        {
            ModStateRecord old;
            if (MultiplayerAPI.TryGetState(Address, id.ToString(), out old) &&
                old.Payload != null && (old.Payload.Length == 4 || old.Payload.Length == 8) &&
                BitConverter.ToSingle(old.Payload, 0) == value &&
                (old.Payload.Length == 8 ? BitConverter.ToSingle(old.Payload, 4) : 0f) == alternateHeight) return;
            ulong revision;
            if (MultiplayerAPI.SetState(Address, id.ToString(), payload, id, ulong.MaxValue, out revision))
                serverMounted.Add(id);
        }
    }

    void RemoveView(uint id)
    {
        View view;
        if (views.TryGetValue(id, out view)) { view.Dispose(); views.Remove(id); }
    }

    void ReceiveState(ModStateChange change)
    {
        uint id;
        if (!uint.TryParse(change.Record.Key, out id) || id == 0) return;
        if (change.Removed) { mounted.Remove(id); RemoveView(id); return; }
        byte[] bytes = change.Record.Payload;
        if (change.Record.OwnerPlayerId != id || bytes == null || (bytes.Length != 4 && bytes.Length != 8)) return;
        float scale = BitConverter.ToSingle(bytes, 0);
        float height = bytes.Length == 8 ? BitConverter.ToSingle(bytes, 4) : 0f;
        if (ValidScale(scale) && (height == 0f || ValidAlternateHeight(height)))
            mounted[id] = new MountAppearance { Scale = scale, AlternateHeight = height };
    }

    void Reconcile(ModStateSnapshot snapshot)
    {
        var keys = new HashSet<string>(snapshot.Keys ?? new string[0]);
        scratch.Clear();
        foreach (var id in mounted.Keys) if (!keys.Contains(id.ToString())) scratch.Add(id);
        foreach (var id in scratch) { mounted.Remove(id); RemoveView(id); }
    }

    void LateUpdate()
    {
        float now = Time.unscaledTime;
        if (NetworkServer.active && now >= nextCleanup)
        {
            nextCleanup = now + 1f;
            scratch.Clear();
            foreach (var id in serverMounted)
                if (!NetworkServer.spawned.ContainsKey(id)) scratch.Add(id);
            foreach (var id in scratch)
            {
                MultiplayerAPI.RemoveState(Address, id.ToString(), ulong.MaxValue);
                serverMounted.Remove(id);
            }
            scratch.Clear();
            foreach (var id in nextServerShot.Keys)
                if (!NetworkServer.spawned.ContainsKey(id)) scratch.Add(id);
            foreach (var id in scratch) nextServerShot.Remove(id);
            scratch.Clear();
            foreach (var id in nextServerImpact.Keys)
                if (!NetworkServer.spawned.ContainsKey(id)) scratch.Add(id);
            foreach (var id in scratch) nextServerImpact.Remove(id);
            scratch.Clear();
            foreach (var id in nextServerAttackAudio.Keys)
                if (!NetworkServer.spawned.ContainsKey(id)) scratch.Add(id);
            foreach (var id in scratch) nextServerAttackAudio.Remove(id);
        }
        if (!NetworkClient.active || !NetworkClient.ready)
        {
            foreach (var view in views.Values) view.StopFlightAudio();
            return;
        }
        SampleLocal(now);
        SampleAttackTimers(now);
        PublishFireballs(now);
        UpdateFireballs(now);
        ScanImpacts(now);
        UpdateImpacts(now);
        scratch.Clear();
        foreach (var pair in views)
        {
            NetworkIdentity identity;
            if (!NetworkClient.spawned.TryGetValue(pair.Key, out identity) || identity == null || identity.gameObject != pair.Value.Root)
                scratch.Add(pair.Key);
        }
        foreach (var id in scratch) RemoveView(id);
        foreach (var pair in mounted)
        {
            if (pair.Key == MultiplayerAPI.LocalPlayerId) continue;
            NetworkIdentity identity;
            if (!NetworkClient.spawned.TryGetValue(pair.Key, out identity) || identity == null) continue;
            View view;
            if (!views.TryGetValue(pair.Key, out view))
            {
                var player = identity.GetComponent<PlayerMultiplayer>();
                if (player == null || player.isLocalPlayer) continue;
                views.Add(pair.Key, view = new View(player));
            }
            view.Tick(pair.Value.Scale, pair.Value.AlternateHeight, now);
        }
    }

    static bool FiniteDirection(Vector3 value)
    {
        float length = value.sqrMagnitude;
        return !float.IsNaN(length) && !float.IsInfinity(length) && length > 0.0001f && length < 100f;
    }

    static bool ReadFlag(FieldInfo field, DaggerfallMissile missile)
    {
        return field != null && (bool)field.GetValue(missile);
    }

    void OnDragonLaunch(string message, string stack, LogType type)
    {
        if (type != LogType.Log || string.IsNullOrEmpty(message)) return;
        bool riding = message == "[Dragon Rider] Mounted fireball launched via spell missile.";
        bool following = message.StartsWith("[Dragon Rider] Follow-mode fireball launched at ", StringComparison.Ordinal) &&
            message.EndsWith(" via spell missile.", StringComparison.Ordinal);
        if (riding || following) QueueFireball(riding, Time.unscaledTime);
    }

    void QueueFireball(bool riding, float now)
    {
        if (!NetworkClient.active || !NetworkClient.ready || !modEnabled || pendingShots.Count >= 8 ||
            !GameManager.HasInstance || !GameManager.Instance.IsPlayingGame() ||
            GameManager.Instance.PlayerEnterExit == null || GameManager.Instance.PlayerEnterExit.IsPlayerInside) return;
        if (now - (riding ? lastMountedLaunch : lastFollowerLaunch) < 0.18f) return;
        try
        {
            var dragon = dragonField != null ? dragonField.GetValue(null) as GameObject : null;
            var camera = GameManager.Instance.MainCamera;
            if ((riding && camera == null) || (!riding && dragon == null)) return;
            if (riding) lastMountedLaunch = now; else lastFollowerLaunch = now;
            pendingShots.Add(new PendingShot
            {
                Origin = riding ? camera.transform.position : dragon.transform.position,
                Deadline = now + 0.4f
            });
            // Play a cosmetic attack cue independently of projectile discovery.
            // The closed-source mod's exact PlayOneShot choice is not observable here.
            if (cosmeticRandom.Next(4) != 0)
            {
                int sound = cosmeticRandom.Next(2) == 0 ? (int)SoundClips.EnemyFaeryDragonAttack : (int)SoundClips.EnemyFaeryDragonBark;
                MultiplayerAPI.SendJsonToServer(Address, AttackAudioChannel, new AttackAudio
                {
                    Pose = ModWorldPose.Capture(riding ? camera.transform : dragon.transform), Sound = sound
                });
            }
        }
        catch (Exception) { }
    }

    void SampleAttackTimers(float now)
    {
        if (!modEnabled || instanceField == null || mountedField == null ||
            !GameManager.HasInstance || !GameManager.Instance.IsPlayingGame())
        { previousMountedTimer = previousFollowerTimer = float.NaN; return; }
        try
        {
            var controller = instanceField.GetValue(null) as MonoBehaviour;
            if (controller == null || !controller.isActiveAndEnabled)
            { previousMountedTimer = previousFollowerTimer = float.NaN; return; }
            bool riding = (bool)mountedField.GetValue(null);
            if (mountedTimerField != null && mountedTimerField.FieldType == typeof(float))
            {
                float timer = (float)mountedTimerField.GetValue(controller);
                if (riding && Finite(previousMountedTimer) && timer > previousMountedTimer + 0.1f)
                    QueueFireball(true, now);
                previousMountedTimer = timer;
            }
            if (followerTimerField != null && followerTimerField.FieldType == typeof(float))
            {
                float timer = (float)followerTimerField.GetValue(controller);
                if (!riding && Finite(previousFollowerTimer) && timer > previousFollowerTimer + 0.1f)
                    QueueFireball(false, now);
                previousFollowerTimer = timer;
            }
        }
        catch (Exception) { previousMountedTimer = previousFollowerTimer = float.NaN; }
    }

    void PublishFireballs(float now)
    {
        bool outside = modEnabled && GameManager.HasInstance && GameManager.Instance.IsPlayingGame() &&
            GameManager.Instance.PlayerEnterExit != null && !GameManager.Instance.PlayerEnterExit.IsPlayerInside;
        for (int i = sourceShots.Count - 1; i >= 0; --i)
        {
            var shot = sourceShots[i];
            var missile = shot.Missile;
            bool hit = outside && missile != null && ReadFlag(impactField, missile);
            if (outside && missile != null && missile.isActiveAndEnabled && !hit && now < shot.Expires) continue;
            var end = new FireballVisual { Id = shot.Id, End = true };
            if (hit)
            {
                try
                {
                    end.Pose = ModWorldPose.Capture(missile.transform); end.Hit = end.Pose.Area == "E";
                    end.ImpactSound = missile.ImpactSound == SoundClips.None ? -1 : (int)missile.ImpactSound;
                }
                catch (Exception) { }
            }
            if (MultiplayerAPI.SendJsonToServer(Address, ShotChannel, end)) sourceShots.RemoveAt(i);
        }
        if (!outside) { pendingShots.Clear(); return; }
        if (pendingShots.Count == 0) return;
        var missiles = FindObjectsOfType<DaggerfallMissile>();
        for (int i = pendingShots.Count - 1; i >= 0; --i)
        {
            var shot = pendingShots[i];
            if (now > shot.Deadline) { pendingShots.RemoveAt(i); continue; }
            try
            {
                DaggerfallMissile match = null;
                Vector3 aim = Vector3.zero;
                float best = float.MaxValue;
                foreach (var missile in missiles)
                {
                    if (missile == null || missile.name != "FireMissile(Clone)" || !missile.isActiveAndEnabled ||
                        missile.VisualOnly || missile.OwnerDrivenEnemyProjectile || seenMissiles.Contains(missile.GetInstanceID()) ||
                        !ReadFlag(releasedField, missile) || ReadFlag(impactField, missile)) continue;
                    float age = lifespanField != null ? (float)lifespanField.GetValue(missile) : 0f;
                    if (age > 0.5f) continue;
                    Vector3 direction = directionField != null ? (Vector3)directionField.GetValue(missile) : Vector3.zero;
                    if (!FiniteDirection(direction)) direction = missile.CustomAimDirection;
                    if (!FiniteDirection(direction)) continue;
                    // Match the just-launched projectile near the actual dragon or camera.
                    // Do not require CustomAimPosition/Direction to have been assigned.
                    Vector3 launch = missile.transform.position - direction.normalized * (missile.MovementSpeed * age);
                    float distance = (launch - shot.Origin).sqrMagnitude;
                    if (distance > 12f * 12f) continue;
                    float score = distance + age * 10f;
                    if (FiniteDirection(missile.CustomAimDirection)) score -= 2f;
                    if (score < best) { best = score; match = missile; aim = direction.normalized; }
                }
                if (match == null || sourceShots.Count >= 32) continue;
                var light = match.GetComponent<Light>();
                var visual = new FireballVisual
                {
                    Id = ++nextShotId,
                    Pose = ModWorldPose.Capture(match.transform),
                    Direction = aim,
                    Speed = match.MovementSpeed,
                    Lifetime = Mathf.Clamp(match.LifespanInSeconds, 0.1f, 15f),
                    Lit = light != null && light.enabled
                };
                if (ValidFireball(visual) && MultiplayerAPI.SendJsonToServer(Address, ShotChannel, visual))
                {
                    if (seenMissiles.Count >= 2048) seenMissiles.Clear();
                    seenMissiles.Add(match.GetInstanceID());
                    sourceShots.Add(new SourceShot { Id = visual.Id, Missile = match, Expires = now + visual.Lifetime + 2f });
                    pendingShots.RemoveAt(i);
                }
            }
            catch (Exception) { pendingShots.RemoveAt(i); }
        }
    }

    static bool ValidFireball(FireballVisual visual)
    {
        if (visual == null || visual.Id == 0) return false;
        if (visual.End) return !visual.Hit || (visual.Pose.Area == "E" &&
            (visual.ImpactSound == -1 || ValidSound(visual.ImpactSound)));
        return visual.Pose.Area == "E" && FiniteDirection(visual.Direction) &&
            Finite(visual.Speed) && visual.Speed > 0f && visual.Speed <= 100f &&
            Finite(visual.Lifetime) && visual.Lifetime > 0f && visual.Lifetime <= 15f;
    }

    void ReceiveFireball(ModMessageContext context, byte[] payload)
    {
        uint id = context.SenderPlayerId;
        if (!context.IsServer || id == 0 || payload == null || payload.Length > 2048) return;
        try
        {
            var visual = MultiplayerAPI.FromJsonPayload<FireballVisual>(payload);
            if (!ValidFireball(visual)) return;
            if (!visual.End)
            {
                float now = Time.unscaledTime, next;
                if (nextServerShot.TryGetValue(id, out next) && now < next) return;
                nextServerShot[id] = now + 0.2f;
                visual.Direction = visual.Direction.normalized;
            }
            visual.Owner = id;
            MultiplayerAPI.SendJsonToAll(Address, ShotChannel, visual);
        }
        catch (Exception) { }
    }

    void ShowFireball(ModMessageContext context, byte[] payload)
    {
        if (!context.IsClient || !NetworkClient.active || !NetworkClient.ready) return;
        try
        {
            var visual = MultiplayerAPI.FromJsonPayload<FireballVisual>(payload);
            if (!ValidFireball(visual) || visual.Owner == 0 || visual.Owner == MultiplayerAPI.LocalPlayerId) return;
            ulong key = ((ulong)visual.Owner << 32) | visual.Id;
            RemoteShot shot;
            if (visual.End)
            {
                if (!remoteShots.TryGetValue(key, out shot)) return;
                if (visual.Hit)
                {
                    PlayPositionalSound(visual.Pose, visual.ImpactSound);
                    shot.Impact(visual.Pose);
                }
                else { shot.Dispose(); remoteShots.Remove(key); }
                return;
            }
            if (!remoteShots.ContainsKey(key) && remoteShots.Count < 128)
                remoteShots.Add(key, new RemoteShot(visual));
        }
        catch (Exception) { }
    }

    void UpdateFireballs(float now)
    {
        shotScratch.Clear();
        foreach (var pair in remoteShots)
        {
            try
            {
                if (NetworkClient.spawned.ContainsKey(pair.Value.Owner) && pair.Value.Tick(now)) continue;
            }
            catch (Exception) { }
            pair.Value.Dispose(); shotScratch.Add(pair.Key);
        }
        foreach (var key in shotScratch) remoteShots.Remove(key);
    }

    sealed class RemoteShot
    {
        readonly FireballVisual visual;
        ModWorldPose pose;
        GameObject root;
        float elapsed, expires;
        bool hit;
        public uint Owner { get { return visual.Owner; } }

        public RemoteShot(FireballVisual visual)
        {
            this.visual = visual;
            pose = visual.Pose;
            expires = Time.unscaledTime + visual.Lifetime + 1f;
        }

        public void Impact(ModWorldPose impactPose)
        {
            Dispose();
            pose = impactPose;
            hit = true;
            elapsed = 0f;
            expires = Time.unscaledTime + 0.6f;
        }

        public bool Tick(float now)
        {
            if (now >= expires) return false;
            if (!hit) elapsed = Mathf.Min(elapsed + Time.deltaTime, visual.Lifetime);
            Vector3 point; Quaternion rotation;
            var player = GameManager.HasInstance && GameManager.Instance.IsPlayingGame() ? GameManager.Instance.PlayerEntityBehaviour : null;
            if (player == null || !pose.TryLocal(out point, out rotation) || !FinitePoint(point))
            { if (root != null) root.SetActive(false); return true; }
            if (!hit) point += visual.Direction * (elapsed * visual.Speed);
            if ((point - player.transform.position).sqrMagnitude > 250f * 250f)
            { if (root != null) root.SetActive(false); return true; }
            if (root == null)
            {
                root = new GameObject("MP Dragon Fireball Visual");
                root.transform.position = point;
                var sprite = GameObjectHelper.CreateDaggerfallBillboardGameObject(375, hit ? 1 : 0, root.transform);
                if (sprite == null) { Dispose(); return false; }
                sprite.transform.localPosition = Vector3.zero;
                var billboard = sprite.GetComponent<Billboard>();
                if (billboard != null)
                {
                    billboard.FramesPerSecond = hit ? 15 : 5;
                    billboard.FaceY = true;
                    billboard.OneShot = hit;
                }
                foreach (var collider in sprite.GetComponentsInChildren<Collider>(true)) collider.enabled = false;
                var renderer = sprite.GetComponent<MeshRenderer>();
                if (renderer != null) renderer.receiveShadows = false;
                if (!hit && visual.Lit && DaggerfallUnity.Settings.EnableSpellLighting)
                {
                    var light = root.AddComponent<Light>();
                    light.type = LightType.Point;
                    light.color = Color.red;
                    light.range = 6f;
                    light.intensity = 1f;
                    light.shadows = LightShadows.None;
                }
            }
            root.transform.position = point;
            root.SetActive(true);
            return true;
        }

        public void Dispose()
        {
            if (root != null) { root.SetActive(false); UnityEngine.Object.Destroy(root); }
            root = null;
        }
    }

    static bool Finite(float value)
    {
        return !float.IsNaN(value) && !float.IsInfinity(value);
    }

    static bool FinitePoint(Vector3 value)
    {
        return Finite(value.x) && Finite(value.y) && Finite(value.z);
    }

    static bool ActiveFlame(GameObject go)
    {
        return go != null && go.activeInHierarchy;
    }

    static bool ActiveLight(Light light)
    {
        return light != null && light.isActiveAndEnabled;
    }

    void ScanImpacts(float now)
    {
        if (now < nextImpactScan) return;
        nextImpactScan = now + 0.15f;
        bool outside = modEnabled && GameManager.HasInstance && GameManager.Instance.IsPlayingGame() &&
            GameManager.Instance.PlayerEnterExit != null && !GameManager.Instance.PlayerEnterExit.IsPlayerInside;
        for (int i = sourceImpacts.Count - 1; i >= 0; --i)
        {
            var source = sourceImpacts[i];
            int mask = 0;
            if (outside && now < source.Expires)
            {
                for (int j = 0; j < source.Flames.Length; ++j)
                    if (ActiveFlame(source.Flames[j])) mask |= 1 << j;
                if (ActiveLight(source.Light)) mask |= 8;
                mask &= source.Mask;
            }
            if (mask == source.Mask) continue;
            if (!MultiplayerAPI.SendJsonToServer(Address, ImpactChannel,
                new ImpactVisual { Id = source.Id, Mask = mask })) continue;
            source.Mask = mask;
            if (mask == 0) sourceImpacts.RemoveAt(i);
        }
        seenImpactLights.RemoveWhere(light => light == null);
        seenImpactFlames.RemoveWhere(flame => flame == null);
        if (!outside || sourceImpacts.Count >= 32) return;

        impactLights.Clear();
        impactFlames.Clear();
        for (int i = 0; i < SceneManager.sceneCount; ++i)
        {
            var scene = SceneManager.GetSceneAt(i);
            if (!scene.isLoaded) continue;
            impactRoots.Clear();
            scene.GetRootGameObjects(impactRoots);
            foreach (var go in impactRoots)
            {
                if (!go.activeInHierarchy) continue;
                if (go.name == "DragonBreathImpactLight")
                {
                    var light = go.GetComponent<Light>();
                    if (ActiveLight(light)) impactLights.Add(light);
                }
                else if (go.name == "DaggerfallBillboard [TEXTURE.375, Index=0]" && !seenImpactFlames.Contains(go))
                {
                    var billboard = go.GetComponent<DaggerfallBillboard>();
                    if (billboard != null && billboard.Summary.Archive == 375 && billboard.Summary.Record == 0)
                        impactFlames.Add(go);
                }
            }
        }
        foreach (var light in impactLights)
        {
            if (sourceImpacts.Count >= 32) break;
            if (seenImpactLights.Contains(light)) continue;
            try
            {
                var candidates = new List<GameObject>(3);
                Vector3 center = light.transform.position;
                foreach (var flame in impactFlames)
                {
                    if (seenImpactFlames.Contains(flame)) continue;
                    Vector3 delta = flame.transform.position - center;
                    float distance = delta.sqrMagnitude;
                    if (distance > 3.5f * 3.5f) continue;
                    bool nearest = true;
                    foreach (var other in impactLights)
                    {
                        if (other != light && (flame.transform.position - other.transform.position).sqrMagnitude < distance)
                        { nearest = false; break; }
                    }
                    if (nearest) candidates.Add(flame);
                }
                candidates.Sort((a, b) => (a.transform.position - center).sqrMagnitude.CompareTo((b.transform.position - center).sqrMagnitude));
                if (candidates.Count > 3) candidates.RemoveRange(3, candidates.Count - 3);
                var flames = candidates.ToArray();
                var visual = new ImpactVisual
                {
                    Id = ++nextImpactId,
                    Spawn = true,
                    Pose = ModWorldPose.Capture(light.transform),
                    Mask = 8 | ((1 << flames.Length) - 1),
                    Flames = new ImpactFlame[flames.Length],
                    Color = light.color,
                    Range = light.range,
                    Intensity = light.intensity
                };
                for (int j = 0; j < flames.Length; ++j)
                {
                    visual.Flames[j] = new ImpactFlame
                    {
                        Offset = flames[j].transform.position - center,
                        Scale = flames[j].transform.lossyScale.x
                    };
                }
                if (!ValidImpact(visual) || !MultiplayerAPI.SendJsonToServer(Address, ImpactChannel, visual)) continue;
                seenImpactLights.Add(light);
                foreach (var flame in flames) seenImpactFlames.Add(flame);
                sourceImpacts.Add(new SourceImpact
                {
                    Id = visual.Id, Mask = visual.Mask, Light = light, Flames = flames,
                    Expires = now + ImpactTimeout
                });
            }
            catch (Exception) { }
        }
    }

    static bool ValidImpact(ImpactVisual visual)
    {
        if (visual == null || visual.Id == 0 || visual.Mask < 0 || visual.Mask > 15) return false;
        if (!visual.Spawn) return true;
        if (visual.Pose.Area != "E" || visual.Flames == null || visual.Flames.Length > 3 ||
            visual.Mask != (8 | ((1 << visual.Flames.Length) - 1)) ||
            !Finite(visual.Range) || visual.Range < 0f || visual.Range > 16f ||
            !Finite(visual.Intensity) || visual.Intensity < 0f || visual.Intensity > 8f ||
            !Finite(visual.Color.r) || !Finite(visual.Color.g) || !Finite(visual.Color.b) || !Finite(visual.Color.a) ||
            visual.Color.r < 0f || visual.Color.r > 1f || visual.Color.g < 0f || visual.Color.g > 1f ||
            visual.Color.b < 0f || visual.Color.b > 1f || visual.Color.a < 0f || visual.Color.a > 1f) return false;
        foreach (var flame in visual.Flames)
            if (flame == null || !FinitePoint(flame.Offset) || flame.Offset.sqrMagnitude > 3.5f * 3.5f ||
                !Finite(flame.Scale) || flame.Scale < 0.1f || flame.Scale > 3f) return false;
        return true;
    }

    void ReceiveImpact(ModMessageContext context, byte[] payload)
    {
        uint id = context.SenderPlayerId;
        if (!context.IsServer || id == 0 || payload == null || payload.Length > 2048) return;
        try
        {
            var visual = MultiplayerAPI.FromJsonPayload<ImpactVisual>(payload);
            if (!ValidImpact(visual)) return;
            if (visual.Spawn)
            {
                float now = Time.unscaledTime, next;
                if (nextServerImpact.TryGetValue(id, out next) && now < next) return;
                nextServerImpact[id] = now + 0.1f;
            }
            visual.Owner = id;
            MultiplayerAPI.SendJsonToAll(Address, ImpactChannel, visual);
        }
        catch (Exception) { }
    }

    void ShowImpact(ModMessageContext context, byte[] payload)
    {
        if (!context.IsClient || !NetworkClient.active || !NetworkClient.ready) return;
        try
        {
            var visual = MultiplayerAPI.FromJsonPayload<ImpactVisual>(payload);
            if (!ValidImpact(visual) || visual.Owner == 0 || visual.Owner == MultiplayerAPI.LocalPlayerId) return;
            ulong key = ((ulong)visual.Owner << 32) | visual.Id;
            RemoteImpact remote;
            if (!visual.Spawn)
            {
                if (!remoteImpacts.TryGetValue(key, out remote)) return;
                remote.Mask &= visual.Mask;
                if (remote.Mask == 0) { remote.Dispose(); remoteImpacts.Remove(key); }
                else remote.ApplyMask();
                return;
            }
            if (remoteImpacts.ContainsKey(key) || remoteImpacts.Count >= 128) return;
            remoteImpacts.Add(key, new RemoteImpact(visual, Time.unscaledTime + ImpactTimeout));
        }
        catch (Exception) { }
    }

    void UpdateImpacts(float now)
    {
        impactScratch.Clear();
        foreach (var pair in remoteImpacts)
        {
            var remote = pair.Value;
            if (now >= remote.Expires || !NetworkClient.spawned.ContainsKey(remote.Owner))
            {
                remote.Dispose(); impactScratch.Add(pair.Key); continue;
            }
            try { remote.Tick(now); }
            catch (Exception) { remote.Dispose(); impactScratch.Add(pair.Key); }
        }
        foreach (var key in impactScratch) remoteImpacts.Remove(key);
    }

    sealed class RemoteImpact
    {
        readonly ImpactVisual visual;
        GameObject root;
        GameObject[] flames;
        Light light;
        public int Mask;
        public readonly float Expires;
        public uint Owner { get { return visual.Owner; } }

        public RemoteImpact(ImpactVisual visual, float expires)
        {
            this.visual = visual;
            Mask = visual.Mask;
            Expires = expires;
        }

        public void Tick(float now)
        {
            Vector3 point; Quaternion rotation;
            var player = GameManager.HasInstance && GameManager.Instance.IsPlayingGame() ? GameManager.Instance.PlayerEntityBehaviour : null;
            if (player == null || !visual.Pose.TryLocal(out point, out rotation) || !FinitePoint(point) ||
                (point - player.transform.position).sqrMagnitude > 250f * 250f)
            {
                if (root != null) root.SetActive(false);
                return;
            }
            if (root == null)
            {
                root = new GameObject("MP Dragon Breath Impact");
                root.transform.position = point;
                flames = new GameObject[visual.Flames.Length];
                for (int i = 0; i < flames.Length; ++i)
                {
                    if ((Mask & (1 << i)) == 0) continue;
                    var flame = GameObjectHelper.CreateDaggerfallBillboardGameObject(375, 0, null);
                    if (flame == null) continue;
                    flame.name = "MP Dragon Breath Flame";
                    flame.transform.SetParent(root.transform, false);
                    flame.transform.localPosition = visual.Flames[i].Offset;
                    flame.transform.localScale = Vector3.one * visual.Flames[i].Scale;
                    foreach (var collider in flame.GetComponentsInChildren<Collider>(true)) collider.enabled = false;
                    flames[i] = flame;
                }
                if ((Mask & 8) != 0)
                {
                    var lightObject = new GameObject("MP Dragon Breath Light");
                    lightObject.transform.SetParent(root.transform, false);
                    light = lightObject.AddComponent<Light>();
                    light.type = LightType.Point;
                    light.color = visual.Color;
                    light.range = visual.Range;
                    light.intensity = visual.Intensity;
                    light.shadows = LightShadows.None;
                }
                ApplyMask();
            }
            root.transform.position = point;
            root.SetActive(true);
        }

        public void ApplyMask()
        {
            if (flames != null)
                for (int i = 0; i < flames.Length; ++i)
                    if (flames[i] != null && (Mask & (1 << i)) == 0) flames[i].SetActive(false);
            if (light != null && (Mask & 8) == 0) light.enabled = false;
        }

        public void Dispose()
        {
            if (root != null) { root.SetActive(false); UnityEngine.Object.Destroy(root); }
            root = null;
        }
    }

    static bool ValidAlternateHeight(float height)
    {
        return Finite(height) && height >= 0.1f && height <= 25f;
    }

    static Vector3 ReadAlternateGeometry(GameObject source)
    {
        // Mesh geometry is in root-local space; generic object sync applies the root scale separately.
        var filter = source.GetComponentInChildren<MeshFilter>(true);
        if (filter != null && filter.sharedMesh != null)
        {
            var bounds = filter.sharedMesh.bounds;
            var local = source.transform.worldToLocalMatrix * filter.transform.localToWorldMatrix;
            var center = local.MultiplyPoint3x4(bounds.center);
            Vector3 right = local.MultiplyVector(Vector3.right * bounds.size.x);
            Vector3 up = local.MultiplyVector(Vector3.up * bounds.size.y);
            Vector3 depth = local.MultiplyVector(Vector3.forward * bounds.size.z);
            float width = Mathf.Sqrt(right.x * right.x + right.z * right.z) +
                Mathf.Sqrt(up.x * up.x + up.z * up.z) + Mathf.Sqrt(depth.x * depth.x + depth.z * depth.z);
            float height = Mathf.Abs(right.y) + Mathf.Abs(up.y) + Mathf.Abs(depth.y);
            if (ValidAlternateHeight(width) && ValidAlternateHeight(height) && Finite(center.y) && Mathf.Abs(center.y) <= 25f)
                return new Vector3(width, height, center.y);
        }
        return new Vector3(3.75f * 500f / 313f, 3.75f, 0f);
    }

    static string CaptureAlternateGeometry(GameObject source)
    {
        return JsonUtility.ToJson(new AlternateGeometry { Size = ReadAlternateGeometry(source) });
    }

    [Serializable]
    sealed class AlternateGeometry { public Vector3 Size; }

    static GameObject CreateAlternateFollower(ObjectSyncVisual visual, GameObject existing)
    {
        var data = JsonUtility.FromJson<AlternateGeometry>(visual.CustomData ?? "");
        if (data == null || !ValidAlternateHeight(data.Size.x) || !ValidAlternateHeight(data.Size.y) ||
            !Finite(data.Size.z) || Mathf.Abs(data.Size.z) > 25f) return existing;
        if (existing != null)
        {
            var animation = existing.GetComponent<DragonRiderAlternateVisual>();
            if (animation != null) animation.SetGeometry(data.Size);
            return existing;
        }
        return CreateAlternateBillboard(visual.InstalledMod, data.Size);
    }

    static Mod frameMod;
    static Texture2D[] alternateFrames;
    static float nextFrameLoad;
    static Texture2D[] GetAlternateFrames(Mod mod)
    {
        if (mod == null || !mod.Enabled || !mod.IsReady) return null;
        if (frameMod == mod && alternateFrames != null)
        {
            bool ready = true;
            foreach (var frame in alternateFrames) if (frame == null) ready = false;
            if (ready) return alternateFrames;
        }
        if (frameMod == mod && Time.unscaledTime < nextFrameLoad) return null;
        frameMod = mod; alternateFrames = null; nextFrameLoad = Time.unscaledTime + 3f;
        var frames = new Texture2D[8];
        try
        {
            for (int i = 0; i < frames.Length; ++i)
            {
                string key = "dragonbillboard_" + (i + 1).ToString("00");
                string asset = null;
                foreach (var name in mod.AssetNames ?? new string[0])
                    if (string.Equals(Path.GetFileNameWithoutExtension(name), key, StringComparison.OrdinalIgnoreCase))
                    { asset = name; break; }
                if (asset != null)
                {
                    try { frames[i] = mod.GetAsset<Texture2D>(asset); }
                    catch (Exception) { }
                }
                if (frames[i] == null) frames[i] = mod.GetAsset<Texture2D>(key);
                if (frames[i] == null) return null;
            }
            alternateFrames = frames;
            return frames;
        }
        catch (Exception) { return null; }
    }

    static GameObject CreateAlternateBillboard(Mod mod, Vector3 geometry)
    {
        var frames = GetAlternateFrames(mod);
        if (frames == null) return null;
        var shader = Shader.Find("Daggerfall/Billboard");
        if (shader == null || !shader.isSupported) shader = Shader.Find("Unlit/Transparent Cutout");
        if (shader == null || !shader.isSupported) return null;
        var go = new GameObject("MP Alternate Dragon Billboard");
        try
        {
            go.AddComponent<DragonRiderAlternateVisual>().Initialize(frames, shader, geometry);
            return go;
        }
        catch (Exception) { Destroy(go); return null; }
    }

    static bool ValidSound(int sound)
    {
        return sound >= 0 && sound < 458 && sound != (int)SoundClips.None && Enum.IsDefined(typeof(SoundClips), sound);
    }

    static bool ValidAttackAudio(AttackAudio audio)
    {
        return audio != null && audio.Pose.Area == "E" &&
            (audio.Sound == (int)SoundClips.EnemyFaeryDragonAttack || audio.Sound == (int)SoundClips.EnemyFaeryDragonBark);
    }

    void ReceiveAttackAudio(ModMessageContext context, byte[] payload)
    {
        uint id = context.SenderPlayerId;
        if (!context.IsServer || id == 0 || payload == null || payload.Length > 2048) return;
        try
        {
            var audio = MultiplayerAPI.FromJsonPayload<AttackAudio>(payload);
            if (!ValidAttackAudio(audio)) return;
            float now = Time.unscaledTime, next;
            if (nextServerAttackAudio.TryGetValue(id, out next) && now < next) return;
            nextServerAttackAudio[id] = now + 0.2f;
            audio.Owner = id;
            MultiplayerAPI.SendJsonToAll(Address, AttackAudioChannel, audio);
        }
        catch (Exception) { }
    }

    void ShowAttackAudio(ModMessageContext context, byte[] payload)
    {
        if (!context.IsClient || !NetworkClient.active || !NetworkClient.ready) return;
        try
        {
            var audio = MultiplayerAPI.FromJsonPayload<AttackAudio>(payload);
            if (!ValidAttackAudio(audio) || audio.Owner == 0 || audio.Owner == MultiplayerAPI.LocalPlayerId ||
                !NetworkClient.spawned.ContainsKey(audio.Owner)) return;
            PlayPositionalSound(audio.Pose, audio.Sound);
        }
        catch (Exception) { }
    }

    static void PlayPositionalSound(ModWorldPose pose, int sound)
    {
        if (!ValidSound(sound) || !GameManager.HasInstance || !GameManager.Instance.IsPlayingGame()) return;
        GameObject go = null;
        try
        {
            Vector3 point; Quaternion rotation;
            var player = GameManager.Instance.PlayerEntityBehaviour;
            if (player == null || !pose.TryLocal(out point, out rotation) || !FinitePoint(point) ||
                (point - player.transform.position).sqrMagnitude > 50f * 50f) return;
            var unity = DaggerfallUnity.Instance;
            if (unity == null || !unity.IsReady || unity.SoundReader == null) return;
            var clip = unity.SoundReader.GetAudioClip(sound);
            if (clip == null) return;
            go = new GameObject("MP Dragon Attack Audio");
            go.transform.position = point;
            var audio = go.AddComponent<AudioSource>();
            audio.playOnAwake = false;
            audio.spatialBlend = 1f;
            audio.rolloffMode = AudioRolloffMode.Linear;
            audio.minDistance = 1f;
            audio.maxDistance = 50f;
            audio.volume = DaggerfallUnity.Settings.SoundVolume;
            audio.PlayOneShot(clip);
            Destroy(go, Mathf.Clamp(clip.length + 0.2f, 0.5f, 15f));
        }
        catch (Exception) { if (go != null) Destroy(go); }
    }

    sealed class View
    {
        readonly PlayerMultiplayer player;
        readonly PositionMultiplayer position;
        readonly PlayerAssets assets;
        readonly Dictionary<Renderer, bool> suppressed = new Dictionary<Renderer, bool>();
        GameObject dragon;
        bool dragonAlternate, requestedAlternate;
        float retryAt;
        GameObject flightAudio;
        AudioSource windAudio, flapAudio;
        Vector3 lastFlightPosition;
        float flightSampleTime, flightSpeed, nextFlap, nextAudioRetry;
        bool hasFlightSample;
        const float FlightAudioDistance = 50f;
        const int WindSoundIndex = 70, FlapSoundIndex = 216;
        public GameObject Root { get { return player != null ? player.gameObject : null; } }
        public View(PlayerMultiplayer player)
        {
            this.player = player;
            position = player.GetComponent<PositionMultiplayer>();
            assets = player.GetComponent<PlayerAssets>();
        }
        void Suppress(Renderer renderer)
        {
            if (renderer == null) return;
            if (!suppressed.ContainsKey(renderer)) suppressed.Add(renderer, renderer.forceRenderingOff);
            renderer.forceRenderingOff = true;
        }
        void Restore()
        {
            foreach (var entry in suppressed) if (entry.Key != null) entry.Key.forceRenderingOff = entry.Value;
            suppressed.Clear();
        }
        public void Tick(float scale, float alternateHeight, float now)
        {
            if (player == null) { Dispose(); return; }
            var sprite = assets != null ? assets.spriteMultiplayer : null;
            if (sprite == null) sprite = player.GetComponentInChildren<SpriteMultiplayer>(true);
            bool show = sprite != null && !player.IsDownedForRevive && !sprite.IsDownedVisualActive &&
                (position == null || (position.ShouldShowRemoteVisualForCurrentCoordinates() &&
                (position.visual == null || position.visual.activeInHierarchy)));
            if (!show)
            {
                StopFlightAudio();
                if (dragon != null) dragon.SetActive(false);
                Restore(); return;
            }
            bool alternate = alternateHeight > 0f;
            if (requestedAlternate != alternate)
            {
                requestedAlternate = alternate;
                Dispose(); retryAt = 0f;
            }
            if (dragon == null || (alternate && !dragonAlternate && now >= retryAt))
            {
                if (now < retryAt) return;
                retryAt = now + 3f;
                GameObject replacement = null;
                bool replacementAlternate = false;
                try
                {
                    if (alternate)
                    {
                        var mod = ModManager.Instance != null ? ModManager.Instance.GetMod("Dragon Rider") : null;
                        replacement = CreateAlternateBillboard(mod, new Vector3(alternateHeight * 500f / 313f, alternateHeight, 0f));
                        replacementAlternate = replacement != null;
                    }
                    if (replacement == null && dragon != null) return;
                    if (replacement == null) replacement = GameObjectHelper.CreateDaggerfallBillboardGameObject(289, 0, null);
                    if (replacement == null) return;
                    replacement.name = replacementAlternate ? "MP Mounted Alternate Dragon" : "MP Mounted Dragonling";
                    replacement.transform.SetParent(player.transform, false);
                    replacement.transform.localPosition = Vector3.zero;
                    foreach (var collider in replacement.GetComponentsInChildren<Collider>(true)) collider.enabled = false;
                    DisposeFlightAudio();
                    if (dragon != null) { dragon.SetActive(false); UnityEngine.Object.Destroy(dragon); }
                    dragon = replacement; dragonAlternate = replacementAlternate;
                }
                catch (Exception)
                {
                    if (replacement != null) UnityEngine.Object.Destroy(replacement);
                    return;
                }
            }
            if (dragonAlternate)
            {
                dragon.transform.localScale = Vector3.one;
                var animation = dragon.GetComponent<DragonRiderAlternateVisual>();
                if (animation != null) animation.SetGeometry(new Vector3(alternateHeight * 500f / 313f, alternateHeight, 0f));
            }
            else dragon.transform.localScale = Vector3.one * scale;
            dragon.SetActive(true);
            TickFlightAudio(now);
            if (sprite.sprite != null)
                foreach (var renderer in sprite.sprite.GetComponentsInChildren<Renderer>(true))
                    if (!renderer.transform.IsChildOf(dragon.transform)) Suppress(renderer);
            var paperdoll = player.transform.Find("MP Paperdoll (visual only)");
            if (paperdoll != null)
                foreach (var renderer in paperdoll.GetComponentsInChildren<Renderer>(true)) Suppress(renderer);
        }
        static AudioSource MakeFlightSource(GameObject parent, AudioClip clip, bool loop)
        {
            if (clip == null) return null;
            var audio = parent.AddComponent<AudioSource>();
            audio.playOnAwake = false;
            audio.clip = clip;
            audio.loop = loop;
            audio.spatialBlend = 1f;
            audio.rolloffMode = AudioRolloffMode.Linear;
            audio.minDistance = 1f;
            audio.maxDistance = FlightAudioDistance;
            audio.dopplerLevel = 0f;
            return audio;
        }

        void TickFlightAudio(float now)
        {
            // No audio network messages: the existing remote mounted view owns these sources.
            if (dragon == null || !dragon.activeInHierarchy || !GameManager.HasInstance ||
                !GameManager.Instance.IsPlayingGame() || Time.timeScale <= 0f)
            { StopFlightAudio(); return; }
            var listener = GameManager.Instance.PlayerEntityBehaviour;
            Vector3 point = dragon.transform.position;
            if (listener == null || (point - listener.transform.position).sqrMagnitude >= FlightAudioDistance * FlightAudioDistance)
            { StopFlightAudio(); return; }

            if (flightAudio == null)
            {
                if (now < nextAudioRetry) return;
                nextAudioRetry = now + 3f;
                try
                {
                    var unity = DaggerfallUnity.Instance;
                    if (unity == null || !unity.IsReady || unity.SoundReader == null) return;
                    // Index values taken from the original mod's two AudioSource clips.
                    var windClip = unity.SoundReader.GetAudioClip(WindSoundIndex);
                    var flapClip = unity.SoundReader.GetAudioClip(FlapSoundIndex);
                    if (windClip == null && flapClip == null) return;
                    flightAudio = new GameObject("MP Dragon Flight Audio");
                    flightAudio.transform.SetParent(dragon.transform, false);
                    windAudio = MakeFlightSource(flightAudio, windClip, true);
                    flapAudio = MakeFlightSource(flightAudio, flapClip, false);
                }
                catch (Exception) { DisposeFlightAudio(); nextAudioRetry = now + 3f; return; }
            }

            // Estimate movement from existing rendered positions. Ignore floating-origin
            // shifts/teleports and smooth the estimate; it is only an audio-volume hint.
            if (!hasFlightSample)
            {
                hasFlightSample = true;
                lastFlightPosition = point;
                flightSampleTime = now;
                flightSpeed = 0f;
                nextFlap = now + (dragonAlternate ? 0.75f : 0.25f);
            }
            else if (now - flightSampleTime >= 0.15f)
            {
                float dt = now - flightSampleTime;
                float speed = (point - lastFlightPosition).magnitude / dt;
                if (dt > 1f || !Finite(speed) || speed > 65f) speed = 0f;
                flightSpeed = Mathf.Lerp(flightSpeed, speed, Mathf.Clamp01(dt * 4f));
                lastFlightPosition = point;
                flightSampleTime = now;
            }

            float soundVolume = Mathf.Clamp01(DaggerfallUnity.Settings.SoundVolume);
            if (windAudio != null)
            {
                windAudio.volume = soundVolume * Mathf.Lerp(0.06f, 0.8f, Mathf.Clamp01(flightSpeed / 26f));
                if (!windAudio.isPlaying && soundVolume > 0f) windAudio.Play();
                else if (soundVolume <= 0f && windAudio.isPlaying) windAudio.Stop();
            }
            if (flapAudio != null)
            {
                flapAudio.volume = soundVolume;
                // Match each skin's nominal visual cycle locally; exact owner flap
                // timing and flight modes are deliberately not transmitted.
                if (now >= nextFlap)
                {
                    nextFlap = now + (dragonAlternate ? 1.2f : 4f);
                    if (!flapAudio.isPlaying && soundVolume > 0f) flapAudio.Play();
                }
                if (soundVolume <= 0f && flapAudio.isPlaying) flapAudio.Stop();
            }
        }

        public void StopFlightAudio()
        {
            if (windAudio != null && windAudio.isPlaying) windAudio.Stop();
            if (flapAudio != null && flapAudio.isPlaying) flapAudio.Stop();
            hasFlightSample = false;
            flightSpeed = 0f;
        }

        void DisposeFlightAudio()
        {
            StopFlightAudio();
            if (flightAudio != null)
            {
                flightAudio.SetActive(false);
                UnityEngine.Object.Destroy(flightAudio);
            }
            flightAudio = null;
            windAudio = flapAudio = null;
            nextAudioRetry = 0f;
        }

        public void Dispose()
        {
            Restore();
            DisposeFlightAudio();
            if (dragon != null) { dragon.SetActive(false); UnityEngine.Object.Destroy(dragon); }
            dragon = null;
        }
    }
}


[DefaultExecutionOrder(32000)]
public sealed class DragonRiderAlternateVisual : MonoBehaviour
{
    Texture2D[] frames;
    Mesh mesh;
    Material material;
    Transform face;
    Vector3 geometry;
    int lastFrame = -1;
    float elapsed;

    public void Initialize(Texture2D[] textures, Shader shader, Vector3 size)
    {
        frames = textures;
        var child = new GameObject("Dragon Animated Quad");
        face = child.transform;
        face.SetParent(transform, false);
        var filter = child.AddComponent<MeshFilter>();
        var renderer = child.AddComponent<MeshRenderer>();
        mesh = new Mesh { name = "MP Dragon Quad" };
        var bl = new Vector3(-0.5f,-0.5f,0f);
        var br = new Vector3(0.5f,-0.5f,0f);
        var tr = new Vector3(0.5f,0.5f,0f);
        var tl = new Vector3(-0.5f,0.5f,0f);
        mesh.vertices = new[] { bl, br, tr, tl, bl, br, tr, tl };
        mesh.uv = new[] { Vector2.zero, Vector2.right, Vector2.one, Vector2.up, Vector2.zero, Vector2.right, Vector2.one, Vector2.up };
        mesh.normals = new[] { Vector3.back, Vector3.back, Vector3.back, Vector3.back, Vector3.forward, Vector3.forward, Vector3.forward, Vector3.forward };
        mesh.triangles = new[] { 0,2,1, 0,3,2, 4,5,6, 4,6,7 };
        mesh.RecalculateBounds();
        filter.sharedMesh = mesh;
        material = new Material(shader) { name = "MP Dragon Animated Material", mainTexture = frames[0] };
        renderer.sharedMaterial = material;
        renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        renderer.receiveShadows = false;
        SetGeometry(size);
    }

    public void SetGeometry(Vector3 size)
    {
        if (face == null || geometry == size) return;
        geometry = size;
        face.localPosition = new Vector3(0f, size.z, 0f);
        face.localScale = new Vector3(size.x, size.y, 1f);
    }

    void LateUpdate()
    {
        if (face == null || material == null || frames == null) return;
        var camera = GameManager.HasInstance ? GameManager.Instance.MainCamera : null;
        if (camera == null) camera = Camera.main;
        if (camera != null)
        {
            // The quad's visible side faces -Z; keep it upright like a DFU billboard.
            var direction = face.position - camera.transform.position;
            direction.y = 0f;
            if (direction.sqrMagnitude > 0.0001f) face.rotation = Quaternion.LookRotation(direction, Vector3.up);
        }
        elapsed = (elapsed + Time.deltaTime) % (frames.Length * 0.15f);
        int frame = Mathf.Min(frames.Length - 1, (int)(elapsed / 0.15f));
        if (frame != lastFrame) { material.mainTexture = frames[frame]; lastFrame = frame; }
    }

    void OnDestroy()
    {
        if (mesh != null) Destroy(mesh);
        if (material != null) Destroy(material);
    }
}
