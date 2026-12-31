// WA runtime hull bridge. No Warm Ashes assembly dependency or encounter replay.
// v3.15 helper7: WA-specific native placement and timeout handling live here.
// v3.15 wreck5: immutable per-hull wreck enemy batches and 3km exterior retention.
// v3.14 merchant3: reconcile the actual installed WA npcItems inventory from confirmed key signatures, preserving reload2 and network message layouts.
using System;
using System.Reflection;
using System.Collections;
using DaggerfallWorkshop.Game.UserInterface;
using DaggerfallWorkshop.Game.UserInterfaceWindows;
using System.Globalization;
using System.Text;
using DaggerfallWorkshop.Game.Questing;
using DaggerfallWorkshop.Game.Entity;
using DaggerfallWorkshop.Game.Items;
using System.Collections.Generic;
using DaggerfallConnect.Arena2;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.Serialization;
using DaggerfallWorkshop.Utility;
using DaggerfallWorkshop.Utility.AssetInjection;
using Mirror;
using UnityEngine;

public struct WaShipRecord
{
    public uint id, model, source;
    public string boardingType, boardingData;
    public int worldX, worldZ;
    public float height;
    public Quaternion rotation;
    public Vector3 scale, boundsCenter, boundsSize;
}
public struct WaShipOffer : NetworkMessage { public WaShipRecord ship; public int token; }
public struct WaShipSnapshot : NetworkMessage { public WaShipRecord ship; public int token; public WaShipMotion motion; public WaShipPart[] parts; public uint detailsRevision; }
public struct WaShipInterest : NetworkMessage { public uint[] loaded; public uint[] revisions; }

// A batch offer is authorized against an already-accepted server ship ID.
public struct WaWreckFoePoint
{
    public Vector3 offset, scale;
    public int enemyType, gender, team, reaction, spawnLevel;
    public bool allied;
    public float yaw;
}
public struct WaWreckFoeOffer : NetworkMessage { public uint ship, model; public WaWreckFoePoint[] points; }
public struct WaWreckFoeSnapshot : NetworkMessage { public uint ship; public WaWreckFoePoint[] points; public byte[] states; }
public struct WaWreckFoeActivate : NetworkMessage
{
    public uint ship;
    public int[] indices;
    public float[] relativeY;
    public int playerWorldX, playerWorldZ;
    public Vector3 playerUnityPosition;
}

/// <summary>
/// First observed hull owns its population cell. Only that owner's explicit exterior save reload may retire its nearby previous generations. The server stores records, never needs
/// to load remote geometry. Peers load at 3 km and retain to 3.3 km. Native WA loot
/// remains a sibling: its association is a network ID, not a Transform parent.
/// </summary>
[DefaultExecutionOrder(-100)]
public sealed class WarmAshesMultiplayerCompatibility : MonoBehaviour
{
    const string Tag = "[WAShipMP v3.15-wreck5] ";

    // Non-development players and headless servers omit trace calls entirely.
    [System.Diagnostics.Conditional("UNITY_EDITOR"), System.Diagnostics.Conditional("DEVELOPMENT_BUILD")]
    internal static void Trace(string message) { UnityEngine.Debug.Log(message); }

    public const float DiscoveryMetres = 3000f;
    const float RetainMetres = 3300f;
    const float MatchMetres = 2f;
    const float LootOriginLimit = 250f;
    const float LootBoundsMargin = 40f;
    const int MaxShips = 4096;
    const int MaxLoaded = 256;
    static WarmAshesMultiplayerCompatibility instance;

    // Register the compatibility adapter once at startup, before any multiplayer
    // external foe request. GameObjectHelper remains unaware of individual mods.
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void RegisterExternalFoePlacement()
    {
        GameObjectHelper.ExternalFoePlacementRequested -= TryHandleExternalFoePlacement;
        GameObjectHelper.ExternalFoePlacementRequested += TryHandleExternalFoePlacement;
    }

    static bool TryHandleExternalFoePlacement(System.Diagnostics.StackTrace trace, int frameIndex,
        string callerKey, Vector3 position, MobileTypes foeType, int count,
        MobileReactions reaction, Foe foeResource, bool allied, int level, out GameObject[] result)
    {
        result = null;
        if (trace == null || frameIndex < 0 || frameIndex >= trace.FrameCount ||
            (!NetworkClient.active && !NetworkServer.active) || foeResource != null)
            return false;
        var frame = trace.GetFrame(frameIndex);
        var method = frame != null ? frame.GetMethod() : null;
        Type callerType = method != null ? method.DeclaringType : null;
        if (!IsWarmAshesAssembly(callerType)) return false;

        // Only the verified wreck call chain, not every WA event.
        bool wreckEncounter = false;
        if (callerType.FullName == "WarmAshes.WOD_Event" && method.Name == "SpawnHandPlacedFoe")
        {
            bool ruinedBoat = false, summonShip = false;
            for (int j = frameIndex + 1; j < trace.FrameCount; j++)
            {
                var parentFrame = trace.GetFrame(j);
                var parent = parentFrame != null ? parentFrame.GetMethod() : null;
                if (parent == null || parent.DeclaringType != callerType) continue;
                if (parent.Name == "SpawnRuinedBoatEncounterEnemies") ruinedBoat = true;
                if (parent.Name == "SummonShip") summonShip = true;
            }
            wreckEncounter = ruinedBoat && summonShip;
        }
        if (wreckEncounter)
        {
            // WA calls this before the hull has been offered/accepted.
            result = GameObjectHelper.CreatePendingExternalFoeGameObjects(position, foeType, count,
                reaction, null, allied, level, false);
            if (CanQueueWreckFoes())
                QueueWreckFoes(result, position, foeType, reaction, allied, level);
            else
            {
                Debug.LogWarning("[WAWreckMP] Ship encounter bridge unavailable; no generic wreck spawn.");
                foreach (GameObject stage in result) if (stage != null) stage.SetActive(false);
                if (GameManager.Instance != null)
                    GameManager.Instance.StartCoroutine(DiscardUnqueuedWaWreckStages(result));
            }
            return true;
        }
        if (IsWaSneakyGroundCaller(callerType, callerKey, position, foeType, reaction, foeResource))
        {
            result = CreateWaSneakyStages(callerType, position, foeType, count, reaction, allied, level);
            return true;
        }
        return false;
    }

    // WA's SneakyFoeSpawner is not the DFU FoeSpawner. Its Update creates
    // placeholders at zero, then its own PlaceFoeFreely advances a pending
    // index only when WA has placed that particular enemy. Never submit the
    // generic four-frame fallback or a host's immediate zero-position spawn
    // for this verified caller.
    static uint waSneakyWorldGeneration;
    static bool waSneakyHooks;
    static void InvalidateWaSneakyWorld() { unchecked { waSneakyWorldGeneration++; } }
    static void WaSneakyLoadStarted(SaveData_v1 ignored) { InvalidateWaSneakyWorld(); }

    sealed class WaSneakyBatch
    {
        public GameObject[] Foes, ReturnedArray;
        public Vector3[] Initial;
        public bool[] Submitted;
        public Type SpawnerType;
        public FieldInfo PendingField, CountField, ProgressField;
        public Component Spawner;
        public GameObject[] BoundArray;
        public int Confirmed;
        public bool Host;
        public uint Generation;
        public NetworkConnection Connection;
        public MobileTypes FoeType;
        public bool Allied;
        public int Level;
    }

    static bool IsWarmAshesAssembly(Type type)
    {
        return type != null && type.Assembly.GetName().Name == "Warm Ashes - Wilderness.dll";
    }

    static bool IsWaSneakyGroundCaller(Type type, string caller, Vector3 position,
        MobileTypes foeType, MobileReactions reaction, Foe foeResource)
    {
        if ((!NetworkClient.active && !NetworkServer.active) || !IsWarmAshesAssembly(type) ||
            caller != "DaggerfallWorkshop.Game.SneakyFoeSpawner.Update" ||
            position != Vector3.zero || reaction != MobileReactions.Hostile || foeResource != null)
            return false;
        // The verified WA wilderness caller can run during world transitions.
        // Still intercept it if the exterior isn't ready; never fall back to
        // the immediate zero-position networking path just because of a load.
        MobileEnemy enemy;
        return GameObjectHelper.EnemyDict.TryGetValue((int)foeType, out enemy) &&
            enemy.Behaviour != MobileBehaviour.Flying;
    }

    static bool SameWaSneakyBatch(GameObject[] expected, GameObject[] actual)
    {
        if (ReferenceEquals(expected, actual)) return actual != null;
        if (actual == null || expected.Length != actual.Length) return false;
        for (int i = 0; i < expected.Length; i++)
            if (!ReferenceEquals(expected[i], actual[i])) return false;
        return true;
    }

    static void DiscardWaSneakyStage(GameObject go)
    {
        if (go == null) return;
        NetworkIdentity identity = go.GetComponent<NetworkIdentity>();
        if (identity != null && identity.netId != 0) return; // already handed to server ownership
        go.SetActive(false);
        UnityEngine.Object.Destroy(go);
    }

    static GameObject[] CreateWaSneakyStages(Type spawnerType, Vector3 position, MobileTypes foeType,
        int count, MobileReactions reaction, bool allied, int level)
    {
        if (!waSneakyHooks)
        {
            StreamingWorld.OnClearStreamingWorld += InvalidateWaSneakyWorld;
            SaveLoadManager.OnStartLoad += WaSneakyLoadStarted;
            waSneakyHooks = true;
        }

        var batch = new WaSneakyBatch {
            SpawnerType = spawnerType, Host = NetworkServer.active, Generation = waSneakyWorldGeneration,
            Connection = NetworkClient.connection, FoeType = foeType, Allied = allied, Level = level
        };
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        batch.PendingField = spawnerType.GetField("pendingFoeGameObjects", fields);
        batch.CountField = spawnerType.GetField("pendingFoesSpawned", fields);
        batch.ProgressField = spawnerType.GetField("spawnInProgress", fields);

        batch.ReturnedArray = GameObjectHelper.CreatePendingExternalFoeGameObjects(position, foeType, count, reaction, null, allied, level, false);
        batch.Foes = (GameObject[])batch.ReturnedArray.Clone(); // retain originals even if WA edits its array
        batch.Initial = new Vector3[batch.Foes.Length];
        batch.Submitted = new bool[batch.Foes.Length];
        for (int i = 0; i < batch.Foes.Length; i++)
        {
            GameObject go = batch.Foes[i];
            if (go == null) continue;
            batch.Initial[i] = go.transform.position;
            // The normal prefab is active. Until WA finishes its native placement,
            // it must not fall through the ocean, attack, be saved as a live enemy,
            // or register on the network. WA can still set its parent/transform.
            go.SetActive(false);
        }

        WarmAshesMultiplayerCompatibility.Trace("[WASneakyMP] Staged " + batch.Foes.Length + " " + foeType +
            " on " + (batch.Host ? "host" : "client") + "; waiting for WA's placement counter.");
        // A SneakyFoeSpawner.Update normally has a live GameManager; use
        // the existing local-player coroutine runner as a secondary option.
        MonoBehaviour runner = GameManager.Instance;
        if (runner == null) runner = PlayerMultiplayer.GetLocalPlayer();
        if (runner != null) runner.StartCoroutine(WatchWaSneakyPlacement(batch));
        else
        {
            Debug.LogWarning("[WASneakyMP] No placement watcher available; keeping placeholders unnetworked.");
            foreach (GameObject go in batch.Foes) DiscardWaSneakyStage(go);
        }
        return batch.ReturnedArray;
    }

    static bool TryBindWaSneakyBatch(WaSneakyBatch batch)
    {
        foreach (UnityEngine.Object candidate in UnityEngine.Object.FindObjectsOfType(batch.SpawnerType))
        {
            Component component = candidate as Component;
            if (component == null) continue;
            GameObject[] pending = batch.PendingField.GetValue(component) as GameObject[];
            if (!ReferenceEquals(batch.ReturnedArray, pending) && !SameWaSneakyBatch(batch.Foes, pending)) continue;
            batch.Spawner = component;
            batch.BoundArray = pending;
            WarmAshesMultiplayerCompatibility.Trace("[WASneakyMP] Bound exact pending WA batch type=" + batch.FoeType +
                " spawner=" + component.GetInstanceID());
            return true;
        }
        return false;
    }

    static bool WaSneakyStillCurrent(WaSneakyBatch batch)
    {
        var enterExit = GameManager.Instance != null ? GameManager.Instance.PlayerEnterExit : null;
        return NetworkClient.active && NetworkServer.active == batch.Host &&
            (batch.Connection == null || ReferenceEquals(batch.Connection, NetworkClient.connection)) &&
            batch.Generation == waSneakyWorldGeneration && enterExit != null && !enterExit.IsPlayerInside;
    }

    static bool TryGetWaSneakyProgress(WaSneakyBatch batch, out int placed, out bool inProgress)
    {
        placed = batch.Confirmed;
        inProgress = false;
        try
        {
            if (batch.Spawner == null ||
                !ReferenceEquals(batch.PendingField.GetValue(batch.Spawner), batch.BoundArray))
                return false;
            placed = Mathf.Clamp((int)batch.CountField.GetValue(batch.Spawner), 0, batch.Foes.Length);
            inProgress = (bool)batch.ProgressField.GetValue(batch.Spawner);
            return true;
        }
        catch { return false; }
    }

    static bool WaSneakyFinite(Vector3 point)
    {
        return Mathf.Abs(point.x) < 100000f && Mathf.Abs(point.y) < 100000f && Mathf.Abs(point.z) < 100000f;
    }

    static bool TryPublishPlacedWaSneaky(WaSneakyBatch batch, int index)
    {
        GameObject go = batch.Foes[index];
        if (go == null) return true;
        Vector3 position = go.transform.position;
        if (!WaSneakyFinite(position) || (position - batch.Initial[index]).sqrMagnitude < 0.0001f)
        {
            // A consumed index without a changed placement is not evidence that
            // the placeholder is usable. This is NOT a global origin-coordinate rule.
            Debug.LogWarning("[WASneakyMP] Discarded unchanged/invalid confirmed placeholder type=" +
                batch.FoeType + " index=" + index + " pos=" + position.ToString("F3"));
            DiscardWaSneakyStage(go);
            return true;
        }

        var player = PlayerMultiplayer.GetLocalPlayer();
        var frame = player != null ? player.GetComponent<PositionMultiplayer>() : null;
        if (frame == null || !NetworkClient.ready || !frame.TryPrepareExteriorFoeSpawn())
        {
            // The mod has already recorded a successful placement; wait until the
            // same world's actual player/frame is ready, not a stale travel pose.
            if (go.activeSelf) go.SetActive(false);
            return false;
        }

        try
        {
            if (batch.Host)
            {
                var world = go.GetComponent<EnemyWorldPosition>();
                var identity = go.GetComponent<NetworkIdentity>();
                var setup = go.GetComponent<SetupDemoEnemy>();
                if (world == null || identity == null || setup == null)
                    throw new InvalidOperationException("WA staged prefab is missing multiplayer components");
                if (identity.netId != 0U) return true;
                go.transform.SetParent(null, true);
                go.transform.position = position;
                setup.isDungeonEnemy = false;
                world.SetSpawnContext(false, player.netId);
                world.intendedSpawnPos = position;
                world.isCreateFoeWaveSpawn = false;
                world.worldBakedFromRequester = true;
                world.InitializeFromPositionSnapshot(frame.x, frame.z, frame.transform.position);
                go.SetActive(true);
                NetworkServer.Spawn(go);
                if (identity.netId == 0U)
                    throw new InvalidOperationException("WA staged prefab did not receive a network identity");
                world.ResumeRetainedActorNetworking();
                WarmAshesMultiplayerCompatibility.Trace("[WASneakyMP] Host published WA-placed foe net=" + identity.netId +
                    " type=" + batch.FoeType + " index=" + index + " pos=" + position.ToString("F3"));
            }
            else
            {
                // Reuse the reliable requester-side exterior frame path. These
                // are ordinary hostile foes, not customized quest actors.
                player.CmdCreateExteriorFoeFromSnapshot(position, batch.FoeType, batch.Allied,
                    batch.Level, frame.x, frame.z, frame.transform.position);
                WarmAshesMultiplayerCompatibility.Trace("[WASneakyMP] Client submitted WA-placed foe type=" + batch.FoeType +
                    " index=" + index + " pos=" + position.ToString("F3"));
                DiscardWaSneakyStage(go);
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[WASneakyMP] Failed to publish placed foe: " + ex.Message);
            DiscardWaSneakyStage(go);
        }
        return true;
    }

    // WA may never find a usable surface (especially near shorelines).
    // A pending array which has made no progress for 30 seconds of active,
    // stable exterior gameplay is abandoned, not a real enemy encounter.
    // Never time out an actual loading/paused/repositioning period.
    const float WaSneakyStallSeconds = 30f;

    static bool WaSneakyAttemptWindowReady()
    {
        var gm = GameManager.Instance;
        if (gm == null || GameManager.IsGamePaused ||
            (SaveLoadManager.HasInstance && SaveLoadManager.Instance.LoadInProgress))
            return false;
        var world = gm.StreamingWorld;
        return world != null && world.isActiveAndEnabled && !world.IsWorldUpdateRunning &&
            !world.IsRepositioningPlayer && NetworkClient.ready;
    }

    static string DescribeWaSneakyNativeLocation(WaSneakyBatch batch)
    {
        try
        {
            if (batch.Spawner == null) return "<destroyed>";
            var gm = GameManager.Instance;
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var type = batch.SpawnerType;
            var spawnField = type.GetField("SpawnPosition", fields);
            var usePlayerField = type.GetField("UsePlayerPosition", fields);
            var destinationField = type.GetField("destination", fields);
            var minField = type.GetField("MinDistance", fields);
            var maxField = type.GetField("MaxDistance", fields);
            var player = gm != null ? gm.PlayerObject : null;
            Vector3 center = batch.Spawner.transform.position;
            if (spawnField != null && spawnField.FieldType == typeof(Vector3))
                center = (Vector3)spawnField.GetValue(batch.Spawner);
            bool usePlayer = usePlayerField != null && usePlayerField.FieldType == typeof(bool) &&
                (bool)usePlayerField.GetValue(batch.Spawner);
            if (usePlayer && player != null) center = player.transform.position;

            // Observation only: this is not WA's placement raycast, and its
            // result is never used to place the enemy or veto a valid point.
            string support = "<none within 300m>";
            RaycastHit hit;
            if (WaSneakyFinite(center) && Physics.Raycast(center + Vector3.up,
                Vector3.down, out hit, 300f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                support = hit.collider != null ? hit.collider.name + "@" + hit.point.ToString("F3") : hit.point.ToString("F3");

            return " spawner=" + batch.Spawner.transform.position.ToString("F3") +
                " spawnCenter=" + center.ToString("F3") + " usePlayer=" + usePlayer +
                " player=" + (player != null ? player.transform.position.ToString("F3") : "<none>") +
                " nativeDestination=" + (destinationField != null ? destinationField.GetValue(batch.Spawner) : "<unknown>") +
                " min=" + (minField != null ? minField.GetValue(batch.Spawner) : "<unknown>") +
                " max=" + (maxField != null ? maxField.GetValue(batch.Spawner) : "<unknown>") +
                " diagnosticDownRay=" + support;
        }
        catch { return " native pose unavailable"; }
    }

    static bool CancelExactWaSneakyNativeBatch(WaSneakyBatch batch)
    {
        if (batch.Spawner == null || batch.PendingField == null || batch.BoundArray == null)
            return false;
        try
        {
            // A spawner may have been reused for a different encounter. Do not
            // touch it unless it still owns precisely our original array.
            if (!ReferenceEquals(batch.PendingField.GetValue(batch.Spawner), batch.BoundArray))
                return false;
            for (int i = 0; i < batch.Foes.Length && i < batch.BoundArray.Length; i++)
            {
                if (batch.Submitted[i] && ReferenceEquals(batch.BoundArray[i], batch.Foes[i]))
                    batch.BoundArray[i] = null; // native teardown must not destroy already placed network actors
            }
            // Stop native Update before the deferred Destroy, while retaining
            // the pending array's unplaced objects for its normal teardown.
            if (batch.ProgressField != null && batch.ProgressField.FieldType == typeof(bool))
                batch.ProgressField.SetValue(batch.Spawner, false);
            UnityEngine.Object.Destroy(batch.Spawner.gameObject);
            return true;
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[WASneakyMP] Could not retire abandoned native batch: " + ex.Message);
            return false;
        }
    }

    static IEnumerator WatchWaSneakyPlacement(WaSneakyBatch batch)
    {
        // WA sets the pending array and attempts its first placement in the
        // calling Update. Never poll before that call returns.
        yield return null;
        try
        {
            if (batch.PendingField == null || batch.PendingField.FieldType != typeof(GameObject[]) ||
                batch.CountField == null || batch.CountField.FieldType != typeof(int) ||
                batch.ProgressField == null || batch.ProgressField.FieldType != typeof(bool))
            {
                Debug.LogWarning("[WASneakyMP] Unsupported WA spawner state; no placeholder published.");
                yield break;
            }
            for (int frame = 0; frame < 4 && WaSneakyStillCurrent(batch); frame++)
            {
                bool bound = false;
                try { bound = TryBindWaSneakyBatch(batch); }
                catch { }
                if (bound) break;
                yield return null;
            }
            if (batch.Spawner == null)
            {
                Debug.LogWarning("[WASneakyMP] No matching native pending array; no placeholder published.");
                yield break;
            }

            float nextPendingLog = Time.unscaledTime + 10f;
            float timeWithoutProgress = 0f;
            int readyFramesWithoutProgress = 0;
            bool nativeDone = false;
            while (WaSneakyStillCurrent(batch))
            {
                if (!nativeDone)
                {
                    int placed;
                    bool inProgress;
                    if (!TryGetWaSneakyProgress(batch, out placed, out inProgress) || placed < batch.Confirmed)
                        nativeDone = true;
                    else
                    {
                        if (placed > batch.Confirmed)
                        {
                            timeWithoutProgress = 0f;
                            readyFramesWithoutProgress = 0;
                        }
                        batch.Confirmed = placed;
                        nativeDone = !inProgress || placed == batch.Foes.Length;
                    }
                }

                bool waitingForFrame = false;
                for (int i = 0; i < batch.Foes.Length; i++)
                {
                    if (batch.Submitted[i]) continue;
                    if (i < batch.Confirmed)
                    {
                        if (TryPublishPlacedWaSneaky(batch, i)) batch.Submitted[i] = true;
                        else waitingForFrame = true;
                    }
                    else if (batch.Foes[i] != null && batch.Foes[i].activeSelf)
                        batch.Foes[i].SetActive(false);
                }

                if (nativeDone && !waitingForFrame)
                    yield break;
                if (!nativeDone && !waitingForFrame && WaSneakyAttemptWindowReady())
                {
                    timeWithoutProgress += Mathf.Min(.25f, Time.unscaledDeltaTime);
                    readyFramesWithoutProgress++;
                    if (timeWithoutProgress >= WaSneakyStallSeconds && readyFramesWithoutProgress >= 120)
                    {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                        string details = DescribeWaSneakyNativeLocation(batch);
#endif
                        if (CancelExactWaSneakyNativeBatch(batch))
                        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                            WarmAshesMultiplayerCompatibility.Trace("[WASneakyMP] Cancelled stalled native batch type=" + batch.FoeType +
                                " confirmed=" + batch.Confirmed + "/" + batch.Foes.Length +
                                " readySeconds=" + timeWithoutProgress.ToString("F1") + details);
#else
                            Debug.Log("[WASneakyMP] Cancelled stalled native batch type=" + batch.FoeType +
                                " confirmed=" + batch.Confirmed + "/" + batch.Foes.Length +
                                " readySeconds=" + timeWithoutProgress.ToString("F1"));
#endif
                            // The finally block discards only the unsubmitted
                            // placeholders. No fake spawns, deaths or loot.
                            yield break;
                        }
                        // If native replaced the array, the normal ownership
                        // check on the next loop will end this batch.
                        timeWithoutProgress = 0f;
                        readyFramesWithoutProgress = 0;
                    }
                }
                if (Time.unscaledTime >= nextPendingLog)
                {
                    WarmAshesMultiplayerCompatibility.Trace("[WASneakyMP] WA still placing " + batch.FoeType +
                        " confirmed=" + batch.Confirmed + "/" + batch.Foes.Length +
                        "; no unplaced placeholder is networked.");
                    nextPendingLog = Time.unscaledTime + 30f;
                }
                yield return null;
            }
        }
        finally
        {
            // A changed source array, abandoned spawner, disconnect or world
            // rebuild cannot publish the previous generation. Retain nothing
            // except foes already handed to authoritative networking.
            if (batch.Spawner != null && !WaSneakyStillCurrent(batch))
                CancelExactWaSneakyNativeBatch(batch);
            for (int i = 0; i < batch.Foes.Length; i++)
                if (!batch.Submitted[i]) DiscardWaSneakyStage(batch.Foes[i]);
            WarmAshesMultiplayerCompatibility.Trace("[WASneakyMP] Ended native placement batch type=" + batch.FoeType +
                " confirmed=" + batch.Confirmed + "/" + batch.Foes.Length);
        }
    }

    static IEnumerator DiscardUnqueuedWaWreckStages(GameObject[] stages)
    {
        yield return null;
        foreach (GameObject stage in stages) DiscardWaSneakyStage(stage);
    }

    sealed class ServerShip { public WaShipRecord Record; public uint Source; public bool ReloadRetired; public WaShipMotion Motion; public WaShipPart[] Parts = new WaShipPart[0]; public uint DetailsRevision; public readonly List<MerchantStock> Merchants = new List<MerchantStock>(); public List<ServerWreckMarker> WreckFoes; }
    struct MotionSample { public float Time; public WaShipMotion Motion; }
    sealed class LocalShip
    {
        public WaShipRecord Record;
        public GameObject Object;
        public bool Replica, HadNative;
        public float RetryAt;
        public Transform Anchor;
        public WaShipMotion Motion;
        public readonly List<MotionSample> Samples = new List<MotionSample>();
        public WaShipPart[] Parts = new WaShipPart[0];
        public uint DetailsRevision;
        public readonly Dictionary<int, string> VisualRecipes = new Dictionary<int, string>();
        public readonly Dictionary<int, GameObject> Visuals = new Dictionary<int, GameObject>();
    }
    sealed class NativeShip
    {
        public GameObject Object;
        public WaShipRecord Offer;
        public uint Id;
        public float SentAt = -10f;
        public bool Suppressed;
        public bool WasActive;
        public bool Rejected, ObservedSinking;
        public Transform Anchor;
        public WaShipMotion LastMotion;
        public float LastMotionAt, NearQuestUntil;
        public uint DetailsRevision;
        public string DetailSignature;
        public readonly Dictionary<GameObject, bool> Pieces = new Dictionary<GameObject, bool>();
        public readonly Dictionary<GameObject, bool> HiddenPieces = new Dictionary<GameObject, bool>();
    }
    sealed class Budget { public float Start; public int Count; }
    readonly Dictionary<uint, ServerShip> server = new Dictionary<uint, ServerShip>();
    readonly Dictionary<uint, LocalShip> local = new Dictionary<uint, LocalShip>();
    readonly Dictionary<int, NativeShip> native = new Dictionary<int, NativeShip>();
    readonly Dictionary<NetworkConnection, Budget> budgets = new Dictionary<NetworkConnection, Budget>();
    readonly HashSet<uint> warnedModels = new HashSet<uint>();
    uint nextId;
    float nextScan, nextInterest;
    bool wasActive;
    bool installedServer, installedClient, installedReady;
    NetworkConnection installedConnection;
    float handlerRefresh;
    readonly List<Transform> activeRoots = new List<Transform>(4096);
    readonly List<Transform> scanObjects = new List<Transform>(4096);
    bool sharingScan, haveSnapshot;
    // Explicit load generations, not an ordinary streaming or interest change.
    bool reloadArmed, reloadPending, streamingRebuild;
    uint reloadSerial;
    float nextReloadSend;
    readonly Dictionary<NetworkConnection, WaShipReloadAck> acceptedReloads = new Dictionary<NetworkConnection, WaShipReloadAck>();

    // Fixed WA wreck encounters are authored by WA's own hand-placed spawn call.
    // Keep the entire batch associated with the canonical hull generation. Native
    // rerolls can differ in type/count/positions, so never merge individual enemies
    // by distance or use a replica's existence to authorize a local offer.
    const int MaxWreckFoes = 96;
    const float WreckAssociationMetres = 80f;
    const float WreckActivationMetres = 100f;
    const float WreckServerActivationMetres = 125f;
    const float WreckRetentionMetres = 3000f;
    sealed class WreckStage
    {
        public GameObject[] Foes;
        public Vector3 Requested;
        public MobileTypes Type;
        public MobileReactions Reaction;
        public bool Allied;
        public int Level;
    }
    sealed class LocalWreckOffer
    {
        public GameObject Hull;
        public uint Model;
        public int LastFrame;
        public float NextSend;
        public bool Invalid;
        public readonly List<WaWreckFoePoint> Points = new List<WaWreckFoePoint>();
    }
    sealed class LocalWreckBatch
    {
        public WaWreckFoePoint[] Points;
        public byte[] States;
        public float NextRequest;
    }
    sealed class ServerWreckMarker
    {
        public WaWreckFoePoint Point;
        public GameObject Enemy;
        public EnemyEntity Entity;
        public bool Dead, AwaitingDeparture, WasOutsideRetention, EverSpawned;
        public float NextSpawn;
    }
    readonly List<WreckStage> wreckStages = new List<WreckStage>();
    readonly Dictionary<int, LocalWreckOffer> wreckOffers = new Dictionary<int, LocalWreckOffer>();
    readonly Dictionary<uint, LocalWreckBatch> wreckBatches = new Dictionary<uint, LocalWreckBatch>();
    readonly HashSet<GameObject> wreckOfferedNativeHulls = new HashSet<GameObject>();
    float nextWreckServerTick, nextWreckClientTick;

    public static bool CanQueueWreckFoes()
    {
        // A WA load may generate ships before NetworkClient.ready. Keep stages
        // private until the normal hull population/offer protocol has settled.
        return instance != null && (NetworkClient.active || NetworkServer.active);
    }
    public static void QueueWreckFoes(GameObject[] staging, Vector3 requestedPosition,
        MobileTypes foeType, MobileReactions reaction, bool alliedToPlayer, int spawnScalingLevel)
    {
        if (staging == null || staging.Length == 0) return;
        if (!CanQueueWreckFoes() || instance.wreckStages.Count >= MaxWreckFoes * 4)
        {
            // No fallback to generic multiplayer creation: that would leak an
            // unauthorized encounter and undo population ownership checks.
            foreach (var go in staging) if (go != null) UnityEngine.Object.Destroy(go);
            return;
        }
        // Do not permit a temporary local enemy to participate in combat or
        // visibility while waiting for the WA calling frame to return. The
        // GameObject and its Transform/root components remain available to WA.
        foreach (var go in staging) if (go != null) go.SetActive(false);
        instance.wreckStages.Add(new WreckStage { Foes = staging, Requested = requestedPosition,
            Type = foeType, Reaction = reaction, Allied = alliedToPlayer, Level = spawnScalingLevel });
    }
    void CaptureWreckStages()
    {
        if (wreckStages.Count == 0) return;
        var stages = wreckStages.ToArray(); wreckStages.Clear();
        var hulls = new List<Transform>();
        try
        {
            var gm = GameManager.Instance;
            var root = gm != null && gm.StreamingWorld != null ? gm.StreamingWorld.StreamingTarget : null;
            if (root != null) root.GetComponentsInChildren<Transform>(true, hulls);
            hulls.RemoveAll(t => {
                uint model;
                return t == null || !ReadModel(t.name, out model) || t.GetComponent<WaShipReplica>() != null ||
                    t.GetComponentInParent<DaggerfallDungeon>() != null || t.GetComponentInParent<DaggerfallInterior>() != null;
            });
            foreach (var stage in stages)
            {
                // The original WA stack has returned. Resolve the one native hull
                // at this event point, INCLUDING hidden/rejected natives so they
                // cannot accidentally be attributed to an adjacent accepted hull.
                Transform hull = null;
                Vector3 reference = stage.Requested;
                if (stage.Foes.Length > 0 && stage.Foes[0] != null && Finite(stage.Foes[0].transform.position))
                    reference = stage.Foes[0].transform.position;
                if (Finite(reference))
                    foreach (var t in hulls)
                    {
                        Vector3 d = t.position - reference;
                        if (new Vector2(d.x, d.z).magnitude > WreckAssociationMetres || Mathf.Abs(d.y) > 100f) continue;
                        if (hull != null) { hull = null; break; } // ambiguous: no guessed owner
                        hull = t;
                    }
                if (hull == null)
                { Debug.LogWarning(Tag + "Wreck foes suppressed: no unique native hull for " + stage.Type + " at " + stage.Requested); continue; }
                int token = hull.gameObject.GetInstanceID();
                if (wreckOfferedNativeHulls.Contains(hull.gameObject)) continue;
                NativeShip nativeHull;
                if (native.TryGetValue(token, out nativeHull) && nativeHull.Object == hull.gameObject &&
                    (nativeHull.Rejected || nativeHull.Suppressed)) continue;
                LocalWreckOffer offer;
                if (!wreckOffers.TryGetValue(token, out offer) || offer.Hull != hull.gameObject)
                {
                    uint model;
                    if (wreckOffers.Count >= MaxLoaded || !ReadModel(hull.name, out model)) continue;
                    offer = new LocalWreckOffer { Hull = hull.gameObject, Model = model, LastFrame = Time.frameCount };
                    wreckOffers[token] = offer;
                }
                offer.LastFrame = Time.frameCount;
                if (offer.Invalid || offer.Points.Count + stage.Foes.Length > MaxWreckFoes) { offer.Invalid = true; continue; }
                foreach (var go in stage.Foes)
                {
                    if (go == null) { offer.Invalid = true; break; }
                    var ni = go.GetComponent<NetworkIdentity>();
                    var setup = go.GetComponent<SetupDemoEnemy>();
                    var entityBehaviour = go.GetComponent<DaggerfallEntityBehaviour>();
                    var entity = entityBehaviour != null ? entityBehaviour.Entity as EnemyEntity : null;
                    if ((ni != null && ni.netId != 0) || setup == null || entity == null)
                    { offer.Invalid = true; break; }
                    Vector3 delta = go.transform.position - hull.position;
                    // WA may have applied final hand-placement/rotation after the
                    // helper returned. Never claim an actor at its staging origin
                    // if that position is not beside the actual encounter hull.
                    var point = new WaWreckFoePoint { offset = delta, scale = go.transform.lossyScale,
                        enemyType = (int)stage.Type, gender = (int)setup.EnemyGender, team = (int)entity.Team,
                        reaction = (int)stage.Reaction, allied = stage.Allied, yaw = go.transform.eulerAngles.y,
                        spawnLevel = Mathf.Clamp(stage.Level, 1, 100) };
                    if (!ValidWreckPoint(point)) { offer.Invalid = true; break; }
                    offer.Points.Add(point);
                }
            }
        }
        catch (Exception ex) { Debug.LogWarning(Tag + "Wreck staging capture failed safely: " + ex.Message); }
        finally
        {
            // No local enemy survives, regardless of acceptance. Server-created
            // actors are new objects only after a canonical batch is authorized.
            foreach (var stage in stages)
                foreach (var go in stage.Foes)
                    if (go != null)
                    {
                        var identity = go.GetComponent<NetworkIdentity>();
                        if (identity != null && identity.netId != 0)
                        {
                            Debug.LogError(Tag + "Unexpected networked wreck stage; removing unauthorized foe.");
                            if (NetworkServer.active) NetworkServer.Destroy(go);
                        }
                        else { go.SetActive(false); Destroy(go); }
                    }
        }
    }
    static bool ValidWreckPoint(WaWreckFoePoint point)
    {
        return Finite(point.offset) && new Vector2(point.offset.x, point.offset.z).magnitude <= WreckAssociationMetres &&
            Mathf.Abs(point.offset.y) <= 100f && Finite(point.yaw) && Finite(point.scale) &&
            point.scale.x >= .05f && point.scale.y >= .05f && point.scale.z >= .05f &&
            point.scale.x <= 20f && point.scale.y <= 20f && point.scale.z <= 20f &&
            GameObjectHelper.EnemyDict.ContainsKey(point.enemyType) &&
            Enum.IsDefined(typeof(MobileGender), point.gender) && Enum.IsDefined(typeof(MobileTeams), point.team) &&
            Enum.IsDefined(typeof(MobileReactions), point.reaction) && point.spawnLevel >= 1 && point.spawnLevel <= 100;
    }
    static int WreckWorldX(WaShipRecord ship, WaWreckFoePoint point)
    { return ship.worldX + Mathf.RoundToInt(point.offset.x * 40f); }
    static int WreckWorldZ(WaShipRecord ship, WaWreckFoePoint point)
    { return ship.worldZ + Mathf.RoundToInt(point.offset.z * 40f); }
    void SendWreckOffers()
    {
        if (wreckOffers.Count == 0) return;
        foreach (var pair in new List<KeyValuePair<int, LocalWreckOffer>>(wreckOffers))
        {
            var offer = pair.Value; NativeShip n; LocalShip s;
            if (offer.Hull == null || offer.Invalid || offer.Points.Count == 0)
            { wreckOffers.Remove(pair.Key); continue; }
            // One WA summon can call SpawnHandPlacedFoe many times. Collect its
            // entire synchronous batch before publishing an immutable list.
            if (Time.frameCount <= offer.LastFrame + 2 || Time.unscaledTime < offer.NextSend) continue;
            if (!native.TryGetValue(pair.Key, out n) || n.Object != offer.Hull) continue;
            if (n.Rejected || n.Suppressed)
            {
                wreckOfferedNativeHulls.Add(offer.Hull); wreckOffers.Remove(pair.Key);
                WarmAshesMultiplayerCompatibility.Trace(Tag + "Wreck enemy batch discarded with rejected native hull token=" + pair.Key);
                continue;
            }
            if (n.Id == 0 || !local.TryGetValue(n.Id, out s)) continue;
            if (s.Motion.removed || !IsLocalSource(s.Record) || s.Replica || s.Object != offer.Hull ||
                n.Offer.model != s.Record.model || offer.Model != s.Record.model)
            { wreckOfferedNativeHulls.Add(offer.Hull); wreckOffers.Remove(pair.Key); continue; }
            if (wreckBatches.ContainsKey(n.Id))
            { wreckOfferedNativeHulls.Add(offer.Hull); wreckOffers.Remove(pair.Key); continue; }
            offer.NextSend = Time.unscaledTime + 3f;
            NetworkClient.Send(new WaWreckFoeOffer { ship = n.Id, model = offer.Model, points = offer.Points.ToArray() });
        }
    }
    void ReceiveWreckOffer(NetworkConnection conn, WaWreckFoeOffer message)
    {
        var p = Player(conn); ServerShip ship;
        if (p == null || !WithinBudget(conn) || !server.TryGetValue(message.ship, out ship) ||
            ship.ReloadRetired || ship.Motion.removed || ship.Source != conn.identity.netId || message.model != ship.Record.model ||
            Horizontal(ship.Record.worldX, ship.Record.worldZ, p.x, p.z) > RetainMetres ||
            message.points == null || message.points.Length == 0 || message.points.Length > MaxWreckFoes) return;
        if (ship.WreckFoes != null)
        { conn.Send(WreckSnapshot(ship)); return; } // immutable first accepted batch, including same-owner rerolls
        var source = conn.identity.GetComponent<PlayerMultiplayer>();
        if (source == null) return;
        var markers = new List<ServerWreckMarker>(message.points.Length);
        foreach (var point in message.points)
        {
            if (!ValidWreckPoint(point)) return;
            int wx = WreckWorldX(ship.Record, point), wz = WreckWorldZ(ship.Record, point);
            if (wx < 0 || wz < 0 || wx > 100000000 || wz > 100000000) return;
            var accepted = point;
            accepted.spawnLevel = Mathf.Clamp(source.PlayerMPLevel, 1, 100);
            markers.Add(new ServerWreckMarker { Point = accepted });
        }
        ship.WreckFoes = markers;
        conn.Send(WreckSnapshot(ship));
        WarmAshesMultiplayerCompatibility.Trace(Tag + "Registered immutable wreck enemy batch ship=" + message.ship + " owner=" + ship.Source + " count=" + markers.Count);
    }
    static byte WreckState(ServerWreckMarker marker)
    {
        if (marker.Entity != null && marker.Entity.CurrentHealth <= 0) marker.Dead = true;
        return marker.Dead ? (byte)2 : marker.Enemy != null || marker.AwaitingDeparture ||
            (marker.EverSpawned && marker.Entity != null) ? (byte)1 : (byte)0;
    }
    static WaWreckFoeSnapshot WreckSnapshot(ServerShip ship)
    {
        var points = new WaWreckFoePoint[ship.WreckFoes.Count]; var states = new byte[points.Length];
        for (int i = 0; i < points.Length; i++)
        { points[i] = ship.WreckFoes[i].Point; states[i] = WreckState(ship.WreckFoes[i]); }
        return new WaWreckFoeSnapshot { ship = ship.Record.id, points = points, states = states };
    }
    void SendNearbyWreckBatches(NetworkConnection conn, PositionMultiplayer p)
    {
        int sent = 0;
        foreach (var ship in server.Values)
        {
            if (ship.WreckFoes == null || ship.ReloadRetired || ship.Motion.removed ||
                Horizontal(ship.Record.worldX, ship.Record.worldZ, p.x, p.z) > WreckActivationMetres + WreckAssociationMetres + 25f) continue;
            conn.Send(WreckSnapshot(ship));
            if (++sent >= 16) break;
        }
    }
    void ReceiveWreckSnapshot(WaWreckFoeSnapshot message)
    {
        if (!Connected || message.ship == 0 || !local.ContainsKey(message.ship) || local[message.ship].Motion.removed ||
            message.points == null || message.states == null || message.points.Length != message.states.Length ||
            message.points.Length == 0 || message.points.Length > MaxWreckFoes) return;
        foreach (var point in message.points) if (!ValidWreckPoint(point)) return;
        foreach (var state in message.states) if (state > 2) return;
        LocalWreckBatch batch;
        if (!wreckBatches.TryGetValue(message.ship, out batch))
        {
            if (wreckBatches.Count >= MaxShips) return;
            wreckBatches[message.ship] = batch = new LocalWreckBatch();
        }
        batch.Points = message.points; batch.States = message.states;
    }
    void ActivateNearbyWreckFoes()
    {
        if (wreckBatches.Count == 0) return;
        var gm = GameManager.Instance;
        var localIdentity = NetworkClient.connection != null ? NetworkClient.connection.identity : null;
        var requester = localIdentity != null ? localIdentity.GetComponent<PositionMultiplayer>() : null;
        if (requester == null || !requester.TryPrepareExteriorFoeSpawn(false)) return;
        Vector3 origin; int wx, wz;
        if (!TryTerrainFrame(out origin, out wx, out wz)) return;
        foreach (var pair in wreckBatches)
        {
            LocalShip ship; var batch = pair.Value;
            if (!local.TryGetValue(pair.Key, out ship) || ship.Motion.removed || !HullReady(pair.Key) ||
                Time.unscaledTime < batch.NextRequest ||
                Horizontal(ship.Record.worldX, ship.Record.worldZ, gm.PlayerGPS.WorldX, gm.PlayerGPS.WorldZ) > WreckActivationMetres + WreckAssociationMetres) continue;
            batch.NextRequest = Time.unscaledTime + 2f;
            var indices = new List<int>(); var heights = new List<float>();
            Vector3 hullPosition = RecordPosition(ship.Record);
            Vector3 playerPosition = gm.PlayerObject.transform.position;
            for (int i = 0; i < batch.Points.Length; i++)
            {
                var point = batch.Points[i];
                if (batch.States[i] != 0 || Horizontal(WreckWorldX(ship.Record, point), WreckWorldZ(ship.Record, point),
                    gm.PlayerGPS.WorldX, gm.PlayerGPS.WorldZ) > WreckActivationMetres) continue;
                float dy = hullPosition.y + point.offset.y - playerPosition.y;
                if (!Finite(dy) || Mathf.Abs(dy) > 150f) continue;
                indices.Add(i); heights.Add(dy);
            }
            if (indices.Count == 0 || !requester.TryPrepareExteriorFoeSpawn()) continue;
            NetworkClient.Send(new WaWreckFoeActivate { ship = pair.Key, indices = indices.ToArray(), relativeY = heights.ToArray(),
                playerWorldX = requester.x, playerWorldZ = requester.z, playerUnityPosition = gm.PlayerObject.transform.position });
        }
    }
    void ReceiveWreckActivation(NetworkConnection conn, WaWreckFoeActivate message)
    {
        var p = Player(conn); ServerShip ship;
        if (p == null || !WithinBudget(conn) || !server.TryGetValue(message.ship, out ship) || ship.WreckFoes == null ||
            ship.Motion.removed || ship.ReloadRetired || message.indices == null || message.relativeY == null ||
            message.indices.Length != message.relativeY.Length || message.indices.Length > MaxWreckFoes ||
            !Finite(message.playerUnityPosition) || message.playerUnityPosition.magnitude > 100000f ||
            Horizontal(message.playerWorldX, message.playerWorldZ, p.x, p.z) > 40f) return;
        for (int i = 0; i < message.indices.Length; i++)
        {
            int index = message.indices[i]; float dy = message.relativeY[i];
            if (index < 0 || index >= ship.WreckFoes.Count || !Finite(dy) || Mathf.Abs(dy) > 150f) continue;
            var marker = ship.WreckFoes[index];
            if (WreckState(marker) != 0 || Time.unscaledTime < marker.NextSpawn) continue;
            int wx = WreckWorldX(ship.Record, marker.Point), wz = WreckWorldZ(ship.Record, marker.Point);
            if (Horizontal(wx, wz, p.x, p.z) > WreckServerActivationMetres ||
                Horizontal(wx, wz, message.playerWorldX, message.playerWorldZ) > WreckServerActivationMetres) continue;
            Vector3 pose = message.playerUnityPosition + new Vector3((float)((wx - (double)message.playerWorldX) / 40.0), dy,
                (float)((wz - (double)message.playerWorldZ) / 40.0));
            SpawnWreckMarker(conn, ship, marker, index, wx, wz, pose);
        }
        conn.Send(WreckSnapshot(ship));
    }
    void SpawnWreckMarker(NetworkConnection conn, ServerShip ship, ServerWreckMarker marker, int index, int wx, int wz, Vector3 pose)
    {
        GameObject enemy = null;
        marker.NextSpawn = Time.unscaledTime + 5f;
        try
        {
            var point = marker.Point;
            var prefab = DaggerfallUnity.Instance.Option_EnemyPrefab;
            if (prefab == null || !Finite(pose)) throw new InvalidOperationException("enemy prefab/pose unavailable");
            enemy = Instantiate(prefab.gameObject, pose, Quaternion.Euler(0, point.yaw, 0));
            enemy.name = "WA wreck " + (MobileTypes)point.enemyType;
            enemy.transform.SetParent(null, true); enemy.transform.localScale = point.scale;
            var setup = enemy.GetComponent<SetupDemoEnemy>(); var identity = enemy.GetComponent<NetworkIdentity>();
            var world = enemy.GetComponent<EnemyWorldPosition>(); var authority = enemy.GetComponent<DynamicEnemyAuthority>();
            if (setup == null || identity == null || identity.assetId == Guid.Empty || world == null || authority == null)
                throw new InvalidOperationException("enemy prefab lacks MP components");
            setup.SpawnTeamOverride = point.team;
            setup.ApplyEnemySettingsWithScalingLevel((MobileTypes)point.enemyType, (MobileReactions)point.reaction,
                (MobileGender)point.gender, 0, point.allied, point.spawnLevel);
            var behaviour = enemy.GetComponent<DaggerfallEntityBehaviour>();
            var entity = behaviour != null ? behaviour.Entity as EnemyEntity : null;
            if (entity == null) throw new InvalidOperationException("enemy entity did not initialize");
            entity.WorldContext = WorldContext.Exterior;
            var dfEnemy = enemy.GetComponent<DaggerfallEnemy>();
            if (dfEnemy != null) dfEnemy.LoadID = DaggerfallUnity.NextUID;
            setup.SpawnTeamOverride = point.team;
            setup.AlliedToPlayer = point.allied || (MobileTeams)point.team == MobileTeams.PlayerAlly;
            setup.ApplySpawnTeamOverride(); setup.isDungeonEnemy = false;
            setup.syncedInitialY = pose.y; setup.SyncedSpawnHealth = entity.CurrentHealth;
            var motor = enemy.GetComponent<EnemyMotor>();
            if (motor != null) motor.IsHostile = point.reaction == (int)MobileReactions.Hostile;
            setup.SyncedMotorIsHostile = setup.SpawnedMotorIsHostile = setup.CurrentMotorIsHostile = setup.LastAppliedMotorIsHostile =
                point.reaction == (int)MobileReactions.Hostile;
            // Fixed point was chosen by native WA, not by server-side terrain.
            // The requester may be kilometres away from the host's streamed world.
            enemy.transform.SetPositionAndRotation(pose, Quaternion.Euler(0, point.yaw, 0));
            world.isInteriorSpawn = world.isDungeonSpawn = false;
            world.requesterNetId = conn.identity.netId;
            world.SetDistantExteriorCoordinates(wx, wz);
            authority.HorizontalRetentionDistanceDF = WreckRetentionMetres * 40f;
            GameManager.Instance.RaiseOnEnemySpawnEvent(enemy);
            authority.PreserveInitialExteriorOwner(conn);
            NetworkServer.Spawn(enemy, conn);
            if (identity.netId == 0) throw new InvalidOperationException("Mirror did not assign a netId");
            world.ResumeRetainedActorNetworking(); world.SetDistantExteriorCoordinates(wx, wz);
            authority.ResumeRetainedActorNetworking();
            marker.Enemy = enemy; marker.Entity = entity; marker.EverSpawned = true;
            marker.WasOutsideRetention = marker.AwaitingDeparture = false;
            WarmAshesMultiplayerCompatibility.Trace(Tag + "Activated wreck foe ship=" + ship.Record.id + " slot=" + index + " type=" + (MobileTypes)point.enemyType +
                " net=" + identity.netId + " DF=" + wx + "/" + wz + " pose=" + pose + " retention=" + WreckRetentionMetres + "m");
        }
        catch (Exception ex)
        {
            if (enemy != null)
            {
                var identity = enemy.GetComponent<NetworkIdentity>();
                if (identity != null && identity.netId != 0) NetworkServer.Destroy(enemy); else Destroy(enemy);
            }
            Debug.LogWarning(Tag + "Wreck foe activation failed safely: " + ex.Message);
        }
    }
    bool PlayerWithinWreckRetention(int wx, int wz)
    {
        foreach (var conn in NetworkServer.connections.Values)
        {
            if (conn == null || !conn.isReady || conn.identity == null) continue;
            var p = conn.identity.GetComponent<PositionMultiplayer>();
            if (p == null || !p.EnemyInterestLocationKnown) continue;
            bool door = p.EnemyInterestState == PositionMultiplayer.PartyLocationState.BuildingInterior && p.EnemyInterestBuildingAnchorValid;
            if (Horizontal(wx, wz, door ? p.EnemyInterestBuildingAnchorX : p.x, door ? p.EnemyInterestBuildingAnchorZ : p.z) <= WreckRetentionMetres) return true;
        }
        return false;
    }
    void TickWreckServer()
    {
        if (!NetworkServer.active || Time.unscaledTime < nextWreckServerTick) return;
        nextWreckServerTick = Time.unscaledTime + 1f;
        foreach (var ship in server.Values)
        {
            if (ship.WreckFoes == null || ship.ReloadRetired || ship.Motion.removed) continue;
            foreach (var marker in ship.WreckFoes)
            {
                if (marker.Enemy != null)
                {
                    var behaviour = marker.Enemy.GetComponent<DaggerfallEntityBehaviour>();
                    var current = behaviour != null ? behaviour.Entity as EnemyEntity : null;
                    if (current != null) marker.Entity = current;
                }
                if (marker.Entity != null && marker.Entity.CurrentHealth <= 0) marker.Dead = true;
                if (marker.Dead || !marker.EverSpawned || (marker.Enemy == null && marker.Entity == null && !marker.AwaitingDeparture)) continue;
                var world = marker.Enemy != null ? marker.Enemy.GetComponent<EnemyWorldPosition>() : null;
                // Track the actual live enemy rather than the original marker
                // because a fighting creature may have moved before culling.
                if (world != null)
                    marker.WasOutsideRetention = !PlayerWithinWreckRetention(world.worldX, world.worldZ);
                else
                {
                    bool outside = !PlayerWithinWreckRetention(WreckWorldX(ship.Record, marker.Point), WreckWorldZ(ship.Record, marker.Point));
                    // A normal distance despawn makes the canonical point
                    // available again. An unexplained local delete while near
                    // players must first see departure, avoiding instant loops.
                    if (marker.Entity != null)
                    {
                        marker.AwaitingDeparture = !marker.WasOutsideRetention && !outside;
                        marker.Entity = null;
                        marker.NextSpawn = Time.unscaledTime + 2f;
                    }
                    else if (outside) marker.AwaitingDeparture = false;
                }
            }
        }
    }
    void RetireWreckFoes(ServerShip ship)
    {
        if (ship.WreckFoes == null) return;
        foreach (var marker in ship.WreckFoes)
        {
            // Leave dead bodies to ordinary corpse-loot handling. Retire only
            // living old-generation foes; never touch another ship or mod.
            if (marker.Enemy != null && WreckState(marker) != 2) NetworkServer.Destroy(marker.Enemy);
            marker.Enemy = null; marker.Dead = true;
        }
        WarmAshesMultiplayerCompatibility.Trace(Tag + "Retired wreck enemy batch ship=" + ship.Record.id);
    }
    void DiscardWreckStages()
    {
        foreach (var stage in wreckStages) foreach (var go in stage.Foes)
            if (go != null) { go.SetActive(false); Destroy(go); }
        wreckStages.Clear();
    }
    void OnWreckSaveLoadStarted(SaveData_v1 ignored)
    {
        // Unlike ordinary streaming changes, an explicit reload opens a new
        // source generation. Do not bind a pre-load offer to a reused hull ref.
        if (!NetworkClient.active || !NetworkClient.isConnected) return;
        DiscardWreckStages(); wreckOffers.Clear(); wreckOfferedNativeHulls.Clear();
        // Keep canonical foreign/distant generations. Server retirement will
        // invalidate the appropriate old owner IDs, not this entire map.
    }
    void ClearWreckLocal()
    {
        DiscardWreckStages(); wreckOffers.Clear(); wreckBatches.Clear(); wreckOfferedNativeHulls.Clear(); nextWreckServerTick = nextWreckClientTick = 0f;
    }

    // Mirror clears handlers on restart. Also refresh on ready/connection changes
    // and periodically as a fallback for a stop/start within one frame.
    void RefreshHandlers()
    {
        bool serverNow = NetworkServer.active, clientNow = NetworkClient.active;
        var connection = NetworkClient.connection;
        bool readyNow = Connected;
        if (wasActive && installedServer == serverNow && installedClient == clientNow &&
            installedReady == readyNow && ReferenceEquals(installedConnection, connection) &&
            Time.unscaledTime < handlerRefresh) return;
        if (serverNow)
        {
            NetworkServer.ReplaceHandler<WaShipOffer>(ReceiveOffer);
            NetworkServer.ReplaceHandler<WaShipInterest>(ReceiveInterest);
        }
        InstallRuntimeHandlers();
        if (clientNow) NetworkClient.ReplaceHandler<WaShipSnapshot>(ReceiveSnapshot);
        installedServer = serverNow;
        installedClient = clientNow;
        installedConnection = connection;
        installedReady = readyNow;
        handlerRefresh = Time.unscaledTime + 1f;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Install()
    {
        if (instance != null) return;
        var go = new GameObject("WarmAshesMultiplayerCompatibility");
        DontDestroyOnLoad(go);
        instance = go.AddComponent<WarmAshesMultiplayerCompatibility>();
        StreamingWorld.OnClearStreamingWorld += instance.OnStreamingWorldCleared;
        SaveLoadManager.OnStartLoad += instance.OnWreckSaveLoadStarted;
        Debug.Log(Tag + "Installed: 3000m discovery, 3300m retention; models 864098-864101.");
    }

    static bool Connected
    {
        get { return NetworkClient.active && NetworkClient.isConnected && NetworkClient.ready &&
            NetworkClient.connection != null && NetworkClient.connection.isAuthenticated; }
    }
    static bool Outside
    {
        get
        {
            var gm = GameManager.Instance;
            return gm != null && gm.PlayerObject != null && gm.PlayerGPS != null &&
                gm.StreamingWorld != null && gm.PlayerEnterExit != null && !gm.PlayerEnterExit.IsPlayerInside &&
                !(SaveLoadManager.HasInstance && SaveLoadManager.Instance.LoadInProgress);
        }
    }
    static bool ModelAllowed(uint model) { return model >= 864098 && model <= 864101; }
    static bool Finite(float f) { return !float.IsNaN(f) && !float.IsInfinity(f); }
    static bool Finite(Vector3 v) { return Finite(v.x) && Finite(v.y) && Finite(v.z); }
    static bool Finite(Quaternion q) { return Finite(q.x) && Finite(q.y) && Finite(q.z) && Finite(q.w); }

    void Update()
    {
        bool active = NetworkServer.active || NetworkClient.active;
        if (!active)
        {
            if (wasActive) ResetSession();
            wasActive = false;
            return;
        }
        TraceLoadState();
        RefreshHandlers();
        wasActive = true;
        TickInteractions();
        TickMerchantServer();
        TickMerchantClient();
        TickWreckServer();
        if (!Connected) return;
        if (!Outside) { UnloadLocal(); return; }
        if (GameManager.Instance.StreamingWorld.IsWorldUpdateRunning) return;
        // Wait for the authoritative server to accept the player's new exterior
        // position and retire prior generations BEFORE discovering new natives.
        if (reloadPending)
        {
            if (Time.unscaledTime >= nextReloadSend)
            {
                nextReloadSend = Time.unscaledTime + 1f;
                var gps = GameManager.Instance.PlayerGPS;
                NetworkClient.Send(new WaShipSourceReload { serial = reloadSerial, worldX = gps.WorldX, worldZ = gps.WorldZ });
            }
            return;
        }
        if (streamingRebuild)
        {
            RecoverStreamingWorld();
            if (streamingRebuild) return;
        }
        if (Time.unscaledTime >= nextScan)
        {
            nextScan = Time.unscaledTime + 1f;
            PruneMerchantGates();
            NetworkClient.Send(new WaShipAreaClaim());
            UnityEngine.Profiling.Profiler.BeginSample("WAShip.Discover");
            try { Discover(); }
            finally { activeRoots.Clear(); UnityEngine.Profiling.Profiler.EndSample(); }
            // Only share within this synchronous pass. New arrivals and delayed
            // loot are picked up at the original 1 Hz rate, even while stationary.
            sharingScan = true;
            try
            {
                UnityEngine.Profiling.Profiler.BeginSample("WAShip.Assemblies");
                try { ScanAssemblies(); }
                finally { UnityEngine.Profiling.Profiler.EndSample(); }
                UnityEngine.Profiling.Profiler.BeginSample("WAShip.Maintain");
                try { Maintain(); }
                finally { UnityEngine.Profiling.Profiler.EndSample(); }
            }
            finally
            {
                sharingScan = haveSnapshot = false;
                scanObjects.Clear();
            }
        }
        if (Time.unscaledTime >= nextWreckClientTick)
        {
            nextWreckClientTick = Time.unscaledTime + .5f;
            wreckOfferedNativeHulls.RemoveWhere(go => go == null);
            SendWreckOffers();
            ActivateNearbyWreckFoes();
        }
        if (Time.unscaledTime >= nextInterest)
        {
            nextInterest = Time.unscaledTime + 2f;
            var loaded = new List<uint>();
            var revisions = new List<uint>();
            foreach (var pair in local)
                if ((HullReady(pair.Key) || pair.Value.Motion.removed) && loaded.Count < MaxLoaded)
                { loaded.Add(pair.Key); revisions.Add(pair.Value.DetailsRevision); }
            NetworkClient.Send(new WaShipInterest { loaded = loaded.ToArray(), revisions = revisions.ToArray() });
        }
    }

    void LateUpdate()
    {
        CaptureWreckStages();
        if (!Connected || !Outside || reloadPending || streamingRebuild || GameManager.Instance.StreamingWorld.IsWorldUpdateRunning) return;
        ObserveNativeMotion();
        AnimateReplicas();
    }

    static bool ReadModel(string name, out uint model)
    {
        model = 0;
        if (string.IsNullOrEmpty(name) || !name.StartsWith("WA_Model [", StringComparison.Ordinal)) return false;
        int end = name.IndexOf(']', 10);
        return end > 10 && uint.TryParse(name.Substring(10, end - 10), out model) && ModelAllowed(model);
    }

    void Discover()
    {
        Transform root = GameManager.Instance.StreamingWorld.StreamingTarget;
        // WA's roots live under StreamingTarget. Never search retained dungeons,
        // assets, prefabs or inactive terrain trees using Resources.FindObjectsOfTypeAll.
        root.GetComponentsInChildren<Transform>(false, activeRoots);
        foreach (Transform t in activeRoots)
        {
            uint model;
            if (!ReadModel(t.name, out model) || t.GetComponent<WaShipReplica>() != null) continue;
            if (t.GetComponentInParent<DaggerfallDungeon>() != null ||
                t.GetComponentInParent<DaggerfallInterior>() != null) continue;
            NativeShip n;
            int token = t.gameObject.GetInstanceID();
            if (native.TryGetValue(token, out n) && n.Object != t.gameObject)
            {
                DestroyAnchor(n.Anchor);
                native.Remove(token);
                n = null;
            }
            if (n == null)
            {
                var r = Capture(t, model);
                if (!Valid(r))
                {
                    if (warnedModels.Add(model))
                        Debug.LogWarning(Tag + "Cannot describe native " + t.name +
                            ": missing mesh bounds or unsupported transform. Associated loot waits for a valid hull.");
                    continue;
                }
                if (DistanceToLocal(r) > DiscoveryMetres) continue;
                if (native.Count >= MaxShips) break;
                n = new NativeShip { Object = t.gameObject, Offer = r, WasActive = t.gameObject.activeSelf,
                    Anchor = CreateAnchor(r, "Source") };
                native.Add(token, n);
            }
            // Re-adopt on return from an interior/streaming unload. Otherwise a
            // retained native hull and a newly made replica could overlap.
            if (n.Rejected || n.Suppressed) continue;
            if (n.Id != 0)
            {
                LocalShip known;
                if (local.TryGetValue(n.Id, out known)) AdoptNative(known, n);
                continue;
            }
            if (n.Suppressed || Time.unscaledTime - n.SentAt < 3f) continue;
            n.SentAt = Time.unscaledTime;
            NetworkClient.Send(new WaShipOffer { ship = n.Offer, token = token });
        }
        foreach (var pair in new List<KeyValuePair<int, NativeShip>>(native))
            if (pair.Value.Object == null && pair.Value.Id == 0)
            { DestroyAnchor(pair.Value.Anchor); native.Remove(pair.Key); }
    }

    static WaShipRecord Capture(Transform t, uint model)
    {
        var gm = GameManager.Instance;
        int wx, wz;
        SceneToWorld(t.position, out wx, out wz);
        var r = new WaShipRecord { model = model,
            worldX = wx,
            worldZ = wz,
            height = t.position.y - gm.StreamingWorld.WorldCompensation.y,
            rotation = t.rotation, scale = t.lossyScale };
        var boarding = new WaShipPart();
        CaptureSettings(t, ref boarding, true);
        if (boarding.talkData == null || boarding.talkData.Length <= 8192)
        { r.boardingType = boarding.talkType; r.boardingData = boarding.talkData; }
        // Store bounds in the unscaled hull's local frame. This also works for
        // tilted wrecks and loot below sea level. Exclude particles/billboards.
        bool any = false;
        Bounds bounds = new Bounds(Vector3.zero, Vector3.zero);
        foreach (MeshFilter mesh in t.GetComponentsInChildren<MeshFilter>())
        {
            if (mesh.sharedMesh == null || mesh.GetComponentInParent<DaggerfallBillboard>() != null ||
                IsWaAssemblyObject(mesh.transform, t) ||
                mesh.GetComponentInParent<DaggerfallLoot>() != null ||
                mesh.GetComponentInParent<DaggerfallWorkshop.Game.Entity.DaggerfallEntityBehaviour>() != null) continue;
            Bounds b = mesh.sharedMesh.bounds;
            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = b.center + Vector3.Scale(b.extents,
                    new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                Vector3 p = t.InverseTransformPoint(mesh.transform.TransformPoint(corner));
                if (!any) { bounds = new Bounds(p, Vector3.zero); any = true; }
                else bounds.Encapsulate(p);
            }
        }
        r.boundsCenter = bounds.center;
        r.boundsSize = bounds.size;
        return r;
    }

    static bool Valid(WaShipRecord r)
    {
        float norm = r.rotation.x * r.rotation.x + r.rotation.y * r.rotation.y +
            r.rotation.z * r.rotation.z + r.rotation.w * r.rotation.w;
        return (r.boardingType == null || r.boardingType.Length <= 256) &&
            (r.boardingData == null || r.boardingData.Length <= 8192) && ModelAllowed(r.model) && r.worldX >= 0 && r.worldZ >= 0 &&
            r.worldX <= 100000000 && r.worldZ <= 100000000 && Finite(r.height) && Mathf.Abs(r.height) <= 200000 &&
            Finite(r.rotation) && norm > 0.9f && norm < 1.1f && Finite(r.scale) &&
            r.scale.x >= 0.01f && r.scale.y >= 0.01f && r.scale.z >= 0.01f &&
            r.scale.x <= 100f && r.scale.y <= 100f && r.scale.z <= 100f &&
            Finite(r.boundsCenter) && Finite(r.boundsSize) && r.boundsCenter.magnitude <= 10000f &&
            r.boundsSize.sqrMagnitude > 0.01f && r.boundsSize.x >= 0 && r.boundsSize.y >= 0 && r.boundsSize.z >= 0 &&
            Vector3.Scale(r.boundsSize, r.scale).magnitude <= 500f;
    }

    static double Horizontal(int ax, int az, int bx, int bz)
    {
        double dx = ((double)ax - bx) / 40.0, dz = ((double)az - bz) / 40.0;
        return Math.Sqrt(dx * dx + dz * dz);
    }
    static double DistanceToLocal(WaShipRecord r)
    {
        var gps = GameManager.Instance.PlayerGPS;
        return Horizontal(r.worldX, r.worldZ, gps.WorldX, gps.WorldZ);
    }
    static PositionMultiplayer Player(NetworkConnection conn)
    {
        if (conn == null || !conn.isReady || !conn.isAuthenticated || conn.identity == null) return null;
        var p = conn.identity.GetComponent<PositionMultiplayer>();
        if (p == null || p.PartyCurrentLocationState == PositionMultiplayer.PartyLocationState.BuildingInterior ||
            p.PartyCurrentLocationState == PositionMultiplayer.PartyLocationState.DungeonInterior) return null;
        return p;
    }
    bool WithinBudget(NetworkConnection conn)
    {
        Budget b;
        if (!budgets.TryGetValue(conn, out b)) budgets[conn] = b = new Budget();
        if (Time.unscaledTime - b.Start >= 10f) { b.Start = Time.unscaledTime; b.Count = 0; }
        return ++b.Count <= 80;
    }

    void ReceiveOffer(NetworkConnection conn, WaShipOffer m)
    {
        var p = Player(conn);
        if (p == null || !WithinBudget(conn) || !Valid(m.ship) ||
            Horizontal(m.ship.worldX, m.ship.worldZ, p.x, p.z) > RetainMetres) return;
        ServerShip match = null;
        foreach (var s in server.Values)
        {
            // Explicitly retired generations are tombstones for old replica/loot
            // IDs, not matching candidates for newly generated WA hulls.
            if (s.ReloadRetired || Horizontal(m.ship.worldX, m.ship.worldZ, s.Record.worldX, s.Record.worldZ) > MatchMetres ||
                (m.ship.model == s.Record.model && Mathf.Abs(m.ship.height - s.Record.height) > 3f)) continue;
            // Same physical origin but differing locally random variant: first wins.
            if (match != null) return; // Ambiguous: do not merge two real objects.
            match = s;
        }
        if (match == null)
        {
            if (!AcceptPopulation(conn, m.ship))
            {
                conn.Send(new WaShipRejected { token = m.token });
                string key = "rejectHull:" + conn.identity.netId + ":" + m.ship.worldX + ":" + m.ship.worldZ;
                if (diagnostics.Count < 160 && diagnostics.Add(key))
                    WarmAshesMultiplayerCompatibility.Trace(Tag + "Rejected non-owner hull model=" + m.ship.model + " player=" + conn.identity.netId +
                        " DF=" + m.ship.worldX + "/" + m.ship.worldZ);
                return;
            }
            if (server.Count >= MaxShips) return;
            var r = m.ship;
            r.id = ++nextId;
            r.source = conn.identity.netId;
            match = new ServerShip { Record = r, Source = r.source,
                Motion = new WaShipMotion { id = r.id, rotation = r.rotation, scale = r.scale } };
            server.Add(r.id, match);
            WarmAshesMultiplayerCompatibility.Trace(Tag + "Registered hull id=" + r.id + " model=" + r.model + " owner=" + r.source + " DF=" + r.worldX + "/" + r.worldZ);
        }
        // Log only mismatched native variant offers; the server's registered
        // physical generation stays authoritative for everyone else.
        if (match.Record.model != m.ship.model || Mathf.Abs(match.Record.height - m.ship.height) > .25f)
        {
            string key = "variant:" + match.Record.id + ":" + conn.identity.netId + ":" + m.ship.model;
            if (diagnostics.Count < 160 && diagnostics.Add(key))
                WarmAshesMultiplayerCompatibility.Trace(Tag + "Matched ship=" + match.Record.id + " registeredModel=" + match.Record.model +
                    " nativeModel=" + m.ship.model + " player=" + conn.identity.netId +
                    " owner=" + match.Source + " height=" + match.Record.height + "/" + m.ship.height);
        }
        conn.Send(Snapshot(match, m.token));
    }

    void ReceiveInterest(NetworkConnection conn, WaShipInterest m)
    {
        var p = Player(conn);
        if (p == null || m.loaded == null || m.loaded.Length > MaxLoaded || !WithinBudget(conn)) return;
        SendNearbyWreckBatches(conn, p);
        var loaded = new Dictionary<uint, uint>();
        if (m.revisions == null || m.revisions.Length != m.loaded.Length) return;
        for (int i = 0; i < m.loaded.Length; i++) loaded[m.loaded[i]] = m.revisions[i];
        int sent = 0;
        foreach (var s in server.Values)
        {
            if (Horizontal(s.Record.worldX, s.Record.worldZ, p.x, p.z) > DiscoveryMetres) continue;
            uint revision;
            if (loaded.TryGetValue(s.Record.id, out revision) && revision == s.DetailsRevision) continue;
            conn.Send(Snapshot(s, 0));
            if (++sent >= 64) break;
        }
        foreach (var c in new List<NetworkConnection>(budgets.Keys))
            if (c == null || !c.isReady) budgets.Remove(c);
    }

    void ReceiveSnapshot(WaShipSnapshot m)
    {
        if (!Connected || !Outside || m.ship.id == 0 || !Valid(m.ship) || DistanceToLocal(m.ship) > RetainMetres ||
            !ValidMotion(m.motion) || m.motion.id != m.ship.id || !ValidParts(m.parts)) return;
        try
        {
            LocalShip s;
            if (!local.TryGetValue(m.ship.id, out s))
            {
                if (local.Count >= MaxShips) return;
                local[m.ship.id] = s = new LocalShip { Record = m.ship };
            }
            if (m.motion.revision >= s.Motion.revision) SetMotion(s, m.motion);
            if (m.detailsRevision >= s.DetailsRevision)
            { s.Parts = m.parts; s.DetailsRevision = m.detailsRevision; }
            NativeShip n;
            if (!streamingRebuild && !reloadPending && !GameManager.Instance.StreamingWorld.IsWorldUpdateRunning &&
                m.token != 0 && native.TryGetValue(m.token, out n) && n.Object != null)
            {
                AdoptNative(s, n);
            }
            if (s.Motion.removed) { wreckBatches.Remove(s.Record.id); RemoveReplica(s); }
            else if (!streamingRebuild && !reloadPending && !GameManager.Instance.StreamingWorld.IsWorldUpdateRunning)
            { EnsureHull(s); ApplyParts(s); }
        }
        catch (Exception ex) { Debug.LogWarning(Tag + "Snapshot deferred safely: " + ex.Message); }
    }

    void AdoptNative(LocalShip s, NativeShip n)
    {
        n.Id = s.Record.id;
        if (IsLocalSource(s.Record) && !s.Motion.removed && !n.Suppressed &&
            (s.Object == null || !s.Object.activeInHierarchy || s.Replica))
        {
            // A normal WA streaming reroll is NOT an explicit save reload.
            // Never make an incompatible native wreck the source of the
            // existing live ship's motion, details or merchant assembly.
            if (n.Offer.model != s.Record.model)
            {
                s.HadNative = true;
                Debug.LogWarning(Tag + "Suppressed source reroll ship=" + s.Record.id +
                    " native=" + n.Offer.model + " registered=" + s.Record.model + "; using registered hull.");
                SuppressNative(n);
                return;
            }
            RemoveReplica(s);
            s.Object = n.Object;
            s.Replica = false;
            s.HadNative = true;
            if (n.Anchor == null) n.Anchor = CreateAnchor(s.Record, "Source");
            RefreshAnchor(n.Anchor, s.Record, "source");
            LogHullPose(s, "native-adopt");
            // Routine streaming re-adoption uses the existing record. Seed
            // the new native object's revisions from the authoritative record,
            // not zero; otherwise a fresh assembly revision 1 is discarded.
            n.DetailsRevision = Math.Max(n.DetailsRevision, s.DetailsRevision);
            n.DetailSignature = null;
            n.LastMotion = s.Motion;
            // Never write WA's native Transform: WA owns sinking and cleanup.
        }
        else if (s.Object != n.Object) SuppressNative(n);
    }

    void Maintain()
    {
        foreach (var s in local.Values)
        {
            if (s.Motion.removed || DistanceToLocal(s.Record) > RetainMetres)
            { RemoveReplica(s); continue; }
            if (DistanceToLocal(s.Record) <= DiscoveryMetres || s.Object != null)
            { EnsureHull(s); ApplyParts(s); }
            if (s.Replica && s.Object != null) RepairBoardingAdapters(s);
        }
        foreach (var n in native.Values)
            if (n.Suppressed) EnforceSuppression(n);
    }

    void EnsureHull(LocalShip s)
    {
        if (s.Motion.removed || (s.Object != null && s.Object.activeInHierarchy)) return;
        // An owner initially waits for WA's real source. After that source has
        // vanished during ordinary streaming, its already-registered snapshot
        // is usable even on the owner. Never reroll stock or start a new event.
        if (IsLocalSource(s.Record))
        {
            if (!s.HadNative || s.DetailsRevision == 0) return;
            foreach (var n in native.Values)
                if (n.Id == s.Record.id && !n.Suppressed && n.Anchor != null &&
                    (n.ObservedSinking || Time.unscaledTime < n.NearQuestUntil) &&
                    DistanceToLocal(s.Record) <= 250) return;
        }
        if (Time.unscaledTime < s.RetryAt) return;
        s.RetryAt = Time.unscaledTime + 5f;
        // WA may have streamed its native root out. The shared record survives;
        // a separate replica is independent of the discovering player's cleanup.
        GameObject go = null;
        try
        {
            if (s.Anchor == null) s.Anchor = CreateAnchor(s.Record, "Replica");
            Transform parent = s.Anchor;
            go = MeshReplacement.ImportCustomGameobject(s.Record.model, parent, Matrix4x4.identity);
            if (go == null)
                go = GameObjectHelper.CreateDaggerfallMeshGameObject(s.Record.model, parent);
            if (go == null) return;
            // Preserve WA's model identity for its installed activation code.
            // WaShipReplica, not the display name, excludes this from discovery.
            go.name = "WA_Model [" + s.Record.model + "]";
            go.AddComponent<WaShipReplica>();
            go.transform.localPosition = s.Motion.offset;
            go.transform.localRotation = s.Motion.rotation;
            go.transform.localScale = s.Motion.scale;
            // A missing model must not count as a hull. Do not reveal treasure
            // beside an empty placeholder. Custom prefab colliders are preserved.
            bool mesh = false, solid = false;
            foreach (MeshFilter f in go.GetComponentsInChildren<MeshFilter>())
                if (f.sharedMesh != null && f.sharedMesh.vertexCount > 0) mesh = true;
            foreach (Collider c in go.GetComponentsInChildren<Collider>())
                if (c.enabled && !c.isTrigger && (!(c is MeshCollider) || ((MeshCollider)c).sharedMesh != null)) solid = true;
            if (!mesh || !solid) throw new InvalidOperationException("model has no usable mesh/solid collider");
            // Do not allow a replacement prefab's incidental treasure/enemies to
            // become a second encounter. Only the hull asset is reproduced here.
            foreach (DaggerfallLoot loot in go.GetComponentsInChildren<DaggerfallLoot>(true))
                loot.gameObject.SetActive(false);
            foreach (DaggerfallWorkshop.Game.Entity.DaggerfallEntityBehaviour entity in
                go.GetComponentsInChildren<DaggerfallWorkshop.Game.Entity.DaggerfallEntityBehaviour>(true))
                entity.gameObject.SetActive(false);
            // A same-ID fallback can still be the wrong variant if WA changed
            // its prefab or assembled extra pieces. Fail closed instead of
            // unlocking loot next to visibly different collision geometry.
            WaShipRecord rebuilt = Capture(go.transform, s.Record.model);
            Vector3 expectedSize = Vector3.Scale(s.Record.boundsSize, s.Record.scale);
            Vector3 actualSize = Vector3.Scale(rebuilt.boundsSize, rebuilt.scale);
            Vector3 expectedCenter = Vector3.Scale(s.Record.boundsCenter, s.Record.scale);
            Vector3 actualCenter = Vector3.Scale(rebuilt.boundsCenter, rebuilt.scale);
            float tolerance = 2f + expectedSize.magnitude * 0.05f;
            if (Vector3.Distance(expectedSize, actualSize) > tolerance ||
                Vector3.Distance(expectedCenter, actualCenter) > tolerance)
                throw new InvalidOperationException("reconstructed bounds differ from WA's discovered hull");
            // Billboard children are described by the assembly snapshot, including
            // removals. Hide prefab copies so they cannot survive a raid transition.
            foreach (var billboard in go.GetComponentsInChildren<DaggerfallBillboard>(true))
                if (billboard.gameObject != go) billboard.gameObject.SetActive(false);
            s.Object = go;
            s.Replica = true;
            if (!string.IsNullOrEmpty(s.Record.boardingType))
            {
                try
                {
                    // Install the forwarding component first: PlayerActivate checks only
                    // the hit object's first IPlayerActivable, not its parents.
                    var boarding = go.AddComponent<WaShipBoardingActivation>();
                    boarding.Ship = s.Record.id;
                    bool restored = RestoreSettings(new WaShipPart { talkType = s.Record.boardingType, talkData = s.Record.boardingData }, go, true);
                    foreach (var component in go.GetComponents<Component>())
                        if (component != null && BoardingType(component.GetType())) boarding.Target = component as IPlayerActivable;
                    foreach (var collider in go.GetComponentsInChildren<Collider>(true))
                    {
                        if (collider.gameObject == go || collider.isTrigger || !collider.enabled ||
                            collider.GetComponent<IPlayerActivable>() != null) continue;
                        var forward = collider.gameObject.AddComponent<WaShipBoardingActivation>();
                        forward.Ship = s.Record.id; forward.Target = boarding.Target;
                    }
                    WarmAshesMultiplayerCompatibility.Trace(Tag + "Replica boarding hull=" + s.Record.id + " component=" + s.Record.boardingType + " restored=" + restored);
                }
                catch (Exception ex) { Debug.LogWarning(Tag + "Boarding component unavailable: " + ex.Message); }
            }
            WarmAshesMultiplayerCompatibility.Trace(Tag + "Loaded hull id=" + s.Record.id + " model=" + s.Record.model +
                " ownerFallback=" + IsLocalSource(s.Record));
            LogHullPose(s, "replica-create");
        }
        catch (Exception ex)
        {
            if (go != null) Destroy(go);
            if (warnedModels.Add(s.Record.model))
                Debug.LogWarning(Tag + "Cannot reconstruct model " + s.Record.model + ": " + ex.Message +
                    ". Associated loot stays hidden. Check matching WA assets on this peer.");
        }
    }

    // Use a real streamed terrain tile as a reference, rather than a GPS
    // sample and player Transform which can belong to adjacent frames after
    // boarding, fast travel or a floating-origin change.
    static bool TryTerrainFrame(out Vector3 origin, out int wx, out int wz)
    {
        origin = Vector3.zero; wx = wz = 0;
        var world = GameManager.Instance.StreamingWorld;
        if (world == null || world.IsWorldUpdateRunning) return false;
        var tile = world.GetTerrainTransform(world.MapPixelX, world.MapPixelY);
        if (tile == null || !tile.gameObject.activeInHierarchy) return false;
        var coord = MapsFile.MapPixelToWorldCoord(world.MapPixelX, world.MapPixelY);
        origin = tile.position; wx = coord.X; wz = coord.Y;
        return Finite(origin);
    }
    static void SceneToWorld(Vector3 position, out int wx, out int wz)
    {
        Vector3 origin;
        if (!TryTerrainFrame(out origin, out wx, out wz))
        {
            var gm = GameManager.Instance;
            origin = gm.PlayerObject.transform.position;
            wx = gm.PlayerGPS.WorldX; wz = gm.PlayerGPS.WorldZ;
        }
        wx = (int)Math.Round(wx + (position.x - (double)origin.x) * StreamingWorld.SceneMapRatio);
        wz = (int)Math.Round(wz + (position.z - (double)origin.z) * StreamingWorld.SceneMapRatio);
    }
    static Vector3 RecordPosition(WaShipRecord r)
    {
        var gm = GameManager.Instance;
        Vector3 origin; int wx, wz;
        if (!TryTerrainFrame(out origin, out wx, out wz))
        {
            origin = gm.PlayerObject.transform.position;
            wx = gm.PlayerGPS.WorldX; wz = gm.PlayerGPS.WorldZ;
        }
        origin.x += (float)((r.worldX - (double)wx) / StreamingWorld.SceneMapRatio);
        origin.z += (float)((r.worldZ - (double)wz) / StreamingWorld.SceneMapRatio);
        origin.y = r.height + gm.StreamingWorld.WorldCompensation.y;
        return origin;
    }
    static void Place(Transform t, WaShipRecord r)
    {
        t.SetPositionAndRotation(RecordPosition(r), r.rotation);
        Vector3 parent = t.parent != null ? t.parent.lossyScale : Vector3.one;
        t.localScale = new Vector3(r.scale.x / parent.x, r.scale.y / parent.y, r.scale.z / parent.z);
    }
    void RefreshAnchor(Transform anchor, WaShipRecord record, string role)
    {
        if (anchor == null) return;
        Vector3 origin; int wx, wz;
        if (!TryTerrainFrame(out origin, out wx, out wz)) return;
        var expected = new Vector3(
            origin.x + (float)((record.worldX - (double)wx) / StreamingWorld.SceneMapRatio),
            record.height + GameManager.Instance.StreamingWorld.WorldCompensation.y,
            origin.z + (float)((record.worldZ - (double)wz) / StreamingWorld.SceneMapRatio));
        float drift = Vector3.Distance(anchor.position, expected);
        if (drift < .025f) return;
        anchor.position = expected;
        if (drift > .25f && diagnostics.Count < 160 && diagnostics.Add("anchor:" + role + ":" + record.id))
            WarmAshesMultiplayerCompatibility.Trace(Tag + "Rebased " + role + " anchor ship=" + record.id + " displacement=" + drift.ToString("F3", CultureInfo.InvariantCulture));
    }
    [System.Diagnostics.Conditional("UNITY_EDITOR"), System.Diagnostics.Conditional("DEVELOPMENT_BUILD")]
    void LogHullPose(LocalShip s, string reason)
    {
        if (s.Object == null || diagnostics.Count >= 160 || !diagnostics.Add("hullPose:" + reason + ":" + s.Record.id)) return;
        int wx, wz, px, pz;
        SceneToWorld(s.Object.transform.position, out wx, out wz);
        var gm = GameManager.Instance;
        SceneToWorld(gm.PlayerObject.transform.position, out px, out pz);
        WarmAshesMultiplayerCompatibility.Trace(Tag + "Hull pose " + reason + " ship=" + s.Record.id + " model=" + s.Record.model +
            " owner=" + s.Record.source + " peer=" + LocalPeerId() + " expectedDF=" + s.Record.worldX + "/" + s.Record.worldZ +
            " actualDF=" + wx + "/" + wz + " playerDF=" + gm.PlayerGPS.WorldX + "/" + gm.PlayerGPS.WorldZ +
            " terrainPlayerDF=" + px + "/" + pz + " motion=" + s.Motion.offset);
    }

    public static bool HullReady(uint id)
    {
        LocalShip s;
        return id != 0 && instance != null && Connected && Outside && instance.local.TryGetValue(id, out s) &&
            !s.Motion.removed && s.Object != null && s.Object.activeInHierarchy && DistanceToLocal(s.Record) <= RetainMetres;
    }

    public static bool IsWaLoot(DaggerfallLoot loot)
    {
        if (loot == null) return false;
        if (loot.GetComponent<WaShipLootGate>() != null) return true;
        for (Transform t = loot.transform; t != null; t = t.parent)
            if (t.name == "WA_Loot" || t.name.StartsWith("WA_Loot ", StringComparison.Ordinal) ||
                t.name.StartsWith("WA_Loot(", StringComparison.Ordinal)) return true;
        return false;
    }

    static float BoundsDistance(WaShipRecord r, int wx, int wz, float height)
    {
        Vector3 delta = new Vector3((float)((wx - (double)r.worldX) / 40.0), height - r.height,
            (float)((wz - (double)r.worldZ) / 40.0));
        Vector3 rotated = Quaternion.Inverse(r.rotation) * delta;
        Vector3 center = Vector3.Scale(r.boundsCenter, r.scale);
        Vector3 size = Vector3.Scale(r.boundsSize, r.scale);
        return Vector3.Distance(rotated, new Bounds(center, size).ClosestPoint(rotated));
    }

    public static bool TryLootShip(DaggerfallLoot loot, out uint id)
    {
        id = 0;
        if (!IsWaLoot(loot)) return true; // Ordinary exterior treasure is unchanged.
        var gate = loot.GetComponent<WaShipLootGate>();
        if (gate == null) gate = loot.gameObject.AddComponent<WaShipLootGate>();
        if (instance == null || !Outside || instance.BelongsToRejectedShip(loot)) return false;
        if (gate.ShipId != 0) { id = gate.ShipId; return HullReady(id); }
        var gm = GameManager.Instance;
        Vector3 p = loot.transform.position;
        int wx, wz;
        SceneToWorld(p, out wx, out wz);
        float height = p.y - gm.StreamingWorld.WorldCompensation.y;
        float best = float.MaxValue;
        bool ambiguous = false;
        foreach (var s in instance.local.Values)
        {
            if (!HullReady(s.Record.id) || Horizontal(wx, wz, s.Record.worldX, s.Record.worldZ) > LootOriginLimit) continue;
            float distance = BoundsDistance(s.Record, wx, wz, height);
            if (distance > LootBoundsMargin) continue;
            if (Mathf.Abs(distance - best) < 2f) ambiguous = true;
            else if (distance < best) { best = distance; id = s.Record.id; ambiguous = false; }
        }
        if (ambiguous || id == 0) { id = 0; return false; }
        gate.ShipId = id;
        return true;
    }

    public static void BindLoot(DaggerfallLoot loot, uint id)
    {
        if (loot == null || id == 0) return;
        var gate = loot.GetComponent<WaShipLootGate>();
        if (gate == null) gate = loot.gameObject.AddComponent<WaShipLootGate>();
        gate.ShipId = id;
    }

    public static bool ValidateLoot(NetworkConnection conn, uint id, int wx, int wz, float height, bool creating)
    {
        ServerShip s;
        var p = Player(conn);
        return id != 0 && instance != null && p != null && instance.server.TryGetValue(id, out s) && !s.Motion.removed &&
            (!creating || s.Source == conn.identity.netId) &&
            Horizontal(wx, wz, p.x, p.z) <= RetainMetres &&
            Horizontal(wx, wz, s.Record.worldX, s.Record.worldZ) <= LootOriginLimit &&
            BoundsDistance(s.Record, wx, wz, height) <= LootBoundsMargin + 2f;
    }

    public static Transform LootParent(uint id)
    {
        return HullReady(id) ? GameManager.Instance.StreamingWorld.StreamingTarget : null;
    }
    public static void AddInterestAreas(List<string> areas, int maximum)
    {
        if (instance == null || !Outside) return;
        // Include hull and nearby loot pixels even beyond local terrain distance.
        foreach (var s in instance.local.Values)
        {
            if (!HullReady(s.Record.id)) continue;
            for (int dx = -1; dx <= 1; dx++)
                for (int dz = -1; dz <= 1; dz++)
                {
                    var pixel = MapsFile.WorldCoordToMapPixel(s.Record.worldX + dx * 10000, s.Record.worldZ + dz * 10000);
                    string area = "e:" + pixel.X + ":" + pixel.Y;
                    if (areas.Count < maximum && !areas.Contains(area)) areas.Add(area);
                }
        }
    }

    void OnStreamingWorldCleared()
    {
        if (!NetworkClient.active || !NetworkClient.isConnected) return;
        streamingRebuild = true;
        DiscardWreckStages(); // unfinished callbacks still in the old terrain frame
        WarmAshesMultiplayerCompatibility.Trace(Tag + "Streaming world cleared peer=" + LocalPeerId() +
            " saveLoad=" + (SaveLoadManager.HasInstance && SaveLoadManager.Instance.LoadInProgress));
    }
    void RecoverStreamingWorld()
    {
        Vector3 origin; int wx, wz;
        if (!TryTerrainFrame(out origin, out wx, out wz)) return;
        streamingRebuild = false;
        foreach (var pair in new List<KeyValuePair<int, NativeShip>>(native))
        {
            var n = pair.Value;
            if (n.Id != 0 || n.Suppressed) continue;
            DestroyAnchor(n.Anchor);
            native.Remove(pair.Key);
        }
        // A terrain reset is not an encounter retirement. Keep the server
        // snapshot and merchant keys; reconcile local transforms in the new frame.
        foreach (var s in local.Values)
        {
            if (s.Motion.removed) continue;
            if (s.Replica && s.Object != null)
            {
                RefreshAnchor(s.Anchor, s.Record, "replica");
                continue;
            }
            if (!IsLocalSource(s.Record) || !s.HadNative) continue;
            foreach (var n in native.Values)
            {
                if (n.Id != s.Record.id || n.Suppressed) continue;
                if (n.Object != null && n.Object.activeInHierarchy)
                {
                    Vector3 expected = RecordPosition(s.Record) + s.Motion.offset;
                    // If the original object survived in the new coordinate
                    // frame, keep WA in control. Otherwise it is a stale local
                    // object, not movement of the authoritative ship.
                    Vector3 error = n.Object.transform.position - expected;
                    if (n.Offer.model == s.Record.model && new Vector2(error.x, error.z).magnitude <= 4f && Mathf.Abs(error.y) <= 4f)
                    {
                        if (n.Anchor == null) n.Anchor = CreateAnchor(s.Record, "Source");
                        RefreshAnchor(n.Anchor, s.Record, "source");
                        n.LastMotion = s.Motion;
                        continue;
                    }
                    SuppressNative(n);
                    Debug.LogWarning(Tag + "Discarded stale native pose ship=" + s.Record.id + " offset=" + error);
                }
                // Do not infer sinking from a world teardown.
                DestroyAnchor(n.Anchor); n.Anchor = null;
                if (s.Object == n.Object) s.Object = null;
            }
        }
        nextScan = nextInterest = 0f;
        WarmAshesMultiplayerCompatibility.Trace(Tag + "Streaming world recovered peer=" + LocalPeerId() + " DF=" + wx + "/" + wz +
            "; retained registered hulls=" + local.Count);
    }
    void UnloadLocal()
    {
        foreach (var s in local.Values)
        {
            RemoveReplica(s);
        }
    }
    void ResetSession()
    {
        ClearWreckLocal();
        ClearMerchants();
        UnloadLocal();
        foreach (var n in native.Values)
        {
            DestroyAnchor(n.Anchor);
            foreach (var piece in n.HiddenPieces) if (piece.Key != null) piece.Key.SetActive(piece.Value);
            if (n.Object != null && n.Suppressed) n.Object.SetActive(n.WasActive);
        }
        WaShipLootGate.ReleaseAll();
        server.Clear(); local.Clear(); native.Clear(); budgets.Clear(); warnedModels.Clear();
        population.Clear(); claimTimes.Clear(); diagnostics.Clear();
        acceptedReloads.Clear(); reloadArmed = reloadPending = lastLoadBusy = streamingRebuild = false;
        reloadSerial = 0; nextReloadSend = 0f;
        ClearInteractions();
        installedConnection = null;
        nextId = 0; nextScan = nextInterest = 0;
    }
    const int CellUnits = 10240; // 256 metres. Claim a player-centred disk, not a disk per hull.
    const int MaxParts = 96;
    readonly Dictionary<long, uint> population = new Dictionary<long, uint>();
    readonly Dictionary<NetworkConnection, float> claimTimes = new Dictionary<NetworkConnection, float>();
    readonly HashSet<string> diagnostics = new HashSet<string>();
    bool questHook;

    void InstallRuntimeHandlers()
    {
        InstallInteractionHandlers();
        InstallMerchantHandlers();
        if (!questHook) { QuestMachine.OnQuestEnded += QuestEnded; QuestMachine.OnQuestStarted += QuestStarted; questHook = true; }
        if (NetworkServer.active)
        {
            NetworkServer.ReplaceHandler<WaShipAreaClaim>(ReceiveClaim);
            NetworkServer.ReplaceHandler<WaShipSourceReload>(ReceiveSourceReload);
            NetworkServer.ReplaceHandler<WaShipMotion>(ReceiveMotion);
            NetworkServer.ReplaceHandler<WaShipDetails>(ReceiveDetails);
            NetworkServer.ReplaceHandler<WaWreckFoeOffer>(ReceiveWreckOffer);
            NetworkServer.ReplaceHandler<WaWreckFoeActivate>(ReceiveWreckActivation);
        }
        if (NetworkClient.active)
        {
            NetworkClient.ReplaceHandler<WaShipRejected>(ReceiveRejected);
            NetworkClient.ReplaceHandler<WaShipReloadAck>(ReceiveReloadAck);
            NetworkClient.ReplaceHandler<WaShipMotion>(ApplyMotion);
            NetworkClient.ReplaceHandler<WaShipDetails>(ApplyDetails);
            NetworkClient.ReplaceHandler<WaWreckFoeSnapshot>(ReceiveWreckSnapshot);
        }
    }
    void OnDestroy() { StreamingWorld.OnClearStreamingWorld -= OnStreamingWorldCleared; SaveLoadManager.OnStartLoad -= OnWreckSaveLoadStarted; DiscardWreckStages(); if (questHook) { QuestMachine.OnQuestEnded -= QuestEnded; QuestMachine.OnQuestStarted -= QuestStarted; } }
    static long CellKey(int x, int z) { return ((long)x << 32) | (uint)z; }
    void ReceiveClaim(NetworkConnection conn, WaShipAreaClaim message)
    {
        var p = Player(conn);
        if (p == null || p.x <= 0 || p.z <= 0) return;
        float last;
        if (claimTimes.TryGetValue(conn, out last) && Time.unscaledTime - last < .8f) return;
        claimTimes[conn] = Time.unscaledTime;
        int cx = p.x / CellUnits, cz = p.z / CellUnits;
        for (int x = cx - 12; x <= cx + 12; x++)
            for (int z = cz - 12; z <= cz + 12; z++)
            {
                if (x < 0 || z < 0 || Horizontal(x * CellUnits + CellUnits / 2,
                    z * CellUnits + CellUnits / 2, p.x, p.z) > DiscoveryMetres + 181f) continue;
                long key = CellKey(x, z);
                if (!population.ContainsKey(key) && population.Count < 65536)
                    population.Add(key, conn.identity.netId);
            }
    }
    void ReceiveSourceReload(NetworkConnection conn, WaShipSourceReload m)
    {
        if (conn == null || !conn.isAuthenticated || !conn.isReady || conn.identity == null || m.serial == 0) return;
        WaShipReloadAck previous;
        if (acceptedReloads.TryGetValue(conn, out previous) && m.serial <= previous.serial)
        {
            if (m.serial == previous.serial) conn.Send(previous);
            return;
        }
        var p = Player(conn);
        // A save load can finish before the server sees the newly synchronized
        // coordinates. Refuse the early message; the client retries reliably.
        if (p == null || m.worldX <= 0 || m.worldZ <= 0 || m.worldX > 100000000 || m.worldZ > 100000000 ||
            Horizontal(m.worldX, m.worldZ, p.x, p.z) > 40f || !WithinBudget(conn)) return;
        uint owner = conn.identity.netId;
        int retired = 0;
        foreach (var ship in server.Values)
        {
            // A non-owner loading the very same save cannot replace someone
            // else's encounter. Do not clear the first-owner population map or
            // ships in other regions.
            if (ship.ReloadRetired || ship.Source != owner ||
                Horizontal(ship.Record.worldX, ship.Record.worldZ, m.worldX, m.worldZ) > DiscoveryMetres) continue;
            RetireReloadGeneration(ship);
            retired++;
        }
        var ack = new WaShipReloadAck { serial = m.serial, worldX = m.worldX, worldZ = m.worldZ, retired = retired };
        acceptedReloads[conn] = ack;
        conn.Send(ack);
        // Preserve the last accepted serial during temporary ready changes.
        // Remove only connections no longer in the server's connection table.
        foreach (var c in new List<NetworkConnection>(acceptedReloads.Keys))
        {
            bool stillConnected = false;
            foreach (var connected in NetworkServer.connections.Values)
                if (ReferenceEquals(c, connected)) { stillConnected = true; break; }
            if (!stillConnected) acceptedReloads.Remove(c);
        }
        WarmAshesMultiplayerCompatibility.Trace(Tag + "Source save reload accepted peer=" + owner + " serial=" + m.serial +
            " DF=" + m.worldX + "/" + m.worldZ + " retired=" + retired + "; first-owner population preserved.");
    }
    void RetireReloadGeneration(ServerShip ship)
    {
        uint id = ship.Record.id;
        // Leave an immutable old-ID tombstone; late motion, details and
        // merchant traffic must not mutate the replacement generation.
        ship.ReloadRetired = true;
        RetireWreckFoes(ship);
        var motion = ship.Motion;
        motion.removed = true;
        motion.revision++;
        ship.Motion = motion;
        ship.Parts = new WaShipPart[0];
        ship.DetailsRevision++; // also force interest snapshots to see retirement
        // Old world-container keys are positional. Forget only this WA
        // encounter's registrations so fresh native piles can register.
        WorldContainerSync.ServerRetireWaShip(id);
        foreach (var lease in new List<MerchantLease>(merchantLeases.Values))
        {
            if (lease.Ship != ship) continue;
            ReleaseMerchant(lease, "owner reloaded encounter");
            if (lease.Connection != null && lease.Connection.isReady)
                lease.Connection.Send(new WaMerchantNotice { ship = id, part = lease.Part, token = lease.Token,
                    error = "The ship encounter was reloaded. Trade again on the new ship." });
        }
        ship.Merchants.Clear();
        foreach (var pair in new List<KeyValuePair<uint, InteractionRoute>>(interactionRoutes))
        {
            var route = pair.Value;
            if (route.ship != id) continue;
            interactionRoutes.Remove(pair.Key);
            var requester = Connection(route.requester);
            if (requester != null && requester.isReady)
                requester.Send(new WaShipPrompt { token = route.token, text = "The ship encounter was reloaded." });
        }
        // Broadcast the full removed snapshot (revision and motion) even if
        // the earlier generation had already sunk. Distant players converge
        // later via the existing interest protocol.
        Broadcast(ship, Snapshot(ship, 0));
        WarmAshesMultiplayerCompatibility.Trace(Tag + "Retired reload generation ship=" + id + " model=" + ship.Record.model +
            " owner=" + ship.Source + " DF=" + ship.Record.worldX + "/" + ship.Record.worldZ);
    }
    void ReceiveReloadAck(WaShipReloadAck ack)
    {
        if (!Connected || !reloadPending || ack.serial != reloadSerial) return;
        uint owner = LocalPeerId();
        var retired = new HashSet<uint>();
        foreach (var s in local.Values)
            if (s.Record.source == owner && s.Motion.removed &&
                Horizontal(s.Record.worldX, s.Record.worldZ, ack.worldX, ack.worldZ) <= DiscoveryMetres)
                retired.Add(s.Record.id);
        foreach (uint id in retired) wreckBatches.Remove(id);
        // The hull bridge must not retain old GameObject tokens or gates after
        // a real save load. WA owns its native objects; never destroy or move
        // a surviving native hull here. Discover it again as a new generation.
        foreach (var pair in new List<KeyValuePair<int, NativeShip>>(native))
        {
            var n = pair.Value;
            if (n.Object != null && (!retired.Contains(n.Id) || n.Suppressed)) continue;
            // Keep suppressed survivors until normal session cleanup can
            // restore their remembered states if the player disconnects.
            bool hiddenSurvivor = false;
            foreach (var piece in n.HiddenPieces.Keys)
                if (piece != null) { hiddenSurvivor = true; break; }
            if (hiddenSurvivor) continue;
            DestroyAnchor(n.Anchor);
            native.Remove(pair.Key);
        }
        foreach (var gate in new List<WaShipMerchantGate>(merchantGates))
        {
            if (gate != null && retired.Contains(gate.Ship))
            { gate.RestoreAndRemove(); merchantGates.Remove(gate); }
            else if (gate == null) merchantGates.Remove(gate);
        }
        foreach (var pair in new List<KeyValuePair<ulong, uint>>(questShipLinks))
            if (retired.Contains(pair.Value)) questShipLinks.Remove(pair.Key);
        reloadPending = false;
        nextScan = nextInterest = 0f;
        WarmAshesMultiplayerCompatibility.Trace(Tag + "Source save reload acknowledged peer=" + owner + " serial=" + ack.serial +
            " retired=" + ack.retired + "; discovering fresh native hulls.");
    }
    bool AcceptPopulation(NetworkConnection conn, WaShipRecord record)
    {
        uint owner;
        return population.TryGetValue(CellKey(record.worldX / CellUnits, record.worldZ / CellUnits), out owner)
            && owner == conn.identity.netId;
    }
    static bool IsLocalSource(WaShipRecord record)
    {
        return NetworkClient.connection != null && NetworkClient.connection.identity != null &&
            record.source == NetworkClient.connection.identity.netId;
    }
    static WaShipSnapshot Snapshot(ServerShip s, int token)
    {
        return new WaShipSnapshot { ship = s.Record, token = token, motion = s.Motion,
            parts = s.Parts, detailsRevision = s.DetailsRevision };
    }
    void Broadcast<T>(ServerShip ship, T message) where T : struct, NetworkMessage
    {
        foreach (var conn in NetworkServer.connections.Values)
        {
            var p = Player(conn);
            if (p != null && Horizontal(ship.Record.worldX, ship.Record.worldZ, p.x, p.z) <= RetainMetres)
                conn.Send(message);
        }
    }
    static bool UnitQuaternion(Quaternion q)
    {
        float n = q.x*q.x + q.y*q.y + q.z*q.z + q.w*q.w;
        return Finite(q) && n > .9f && n < 1.1f;
    }
    static bool ValidMotion(WaShipMotion m)
    {
        return m.id != 0 && Finite(m.offset) && m.offset.magnitude < 2000f && UnitQuaternion(m.rotation) &&
            Finite(m.scale) && m.scale.x > 0 && m.scale.y > 0 && m.scale.z > 0 &&
            m.scale.x <= 100 && m.scale.y <= 100 && m.scale.z <= 100;
    }
    // DFU material keys use a signed-short archive and byte record. Mod archives
    // (WA uses 3101/3102 and 10011+) are not limited to three digits.
    static bool ValidParts(WaShipPart[] parts)
    {
        if (parts == null || parts.Length > MaxParts) return false;
        var keys = new HashSet<int>();
        foreach (var p in parts)
            if ((p.sourceName != null && p.sourceName.Length > 256) || !keys.Add(p.key) || !Finite(p.position) || p.position.magnitude > 500 ||
                !Finite(p.scale) || p.scale.magnitude > 200 || !UnitQuaternion(p.rotation) ||
                (p.billboard ? p.archive < 0 || p.archive > short.MaxValue || p.record < 0 || p.record > byte.MaxValue : p.model > 999999 || ModelAllowed(p.model)) ||
                (p.talkData != null && p.talkData.Length > 8192) || (p.talkType != null && p.talkType.Length > 256)) return false;
        return true;
    }
    void ReceiveMotion(NetworkConnection conn, WaShipMotion m)
    {
        ServerShip s;
        if (Player(conn) == null || !ValidMotion(m) || !server.TryGetValue(m.id, out s) ||
            s.Source != conn.identity.netId || m.revision <= s.Motion.revision || s.Motion.removed) return;
        s.Motion = m;
        if (m.removed) RetireWreckFoes(s);
        Broadcast(s, m);
    }
    void ReceiveDetails(NetworkConnection conn, WaShipDetails m)
    {
        ServerShip s;
        if (Player(conn) == null || !ValidParts(m.parts) || !server.TryGetValue(m.id, out s) ||
            s.Source != conn.identity.netId || m.revision <= s.DetailsRevision || s.Motion.removed || !WithinBudget(conn)) return;
        MergeMerchantDetails(s, m.parts);
        s.Parts = m.parts; s.DetailsRevision = m.revision;
        Broadcast(s, m);
    }
    void ApplyMotion(WaShipMotion m)
    {
        LocalShip s;
        if (!ValidMotion(m) || !local.TryGetValue(m.id, out s) || m.revision < s.Motion.revision) return;
        SetMotion(s, m);
        if (m.removed) { wreckBatches.Remove(m.id); RemoveReplica(s); }
    }
    void ApplyDetails(WaShipDetails m)
    {
        LocalShip s;
        if (!ValidParts(m.parts) || !local.TryGetValue(m.id, out s) || m.revision <= s.DetailsRevision) return;
        s.Parts = m.parts; s.DetailsRevision = m.revision;
        if (Outside && !streamingRebuild && !reloadPending && !GameManager.Instance.StreamingWorld.IsWorldUpdateRunning) ApplyParts(s);
    }
    static Transform CreateAnchor(WaShipRecord r, string kind)
    {
        var t = new GameObject("MP_WA_" + kind + "Anchor").transform;
        t.parent = GameManager.Instance.StreamingWorld.StreamingTarget;
        Place(t, r);
        t.rotation = Quaternion.identity;
        t.localScale = Vector3.one;
        return t;
    }
    static void DestroyAnchor(Transform anchor) { if (anchor != null) Destroy(anchor.gameObject); }
    void RemoveReplica(LocalShip s)
    {
        foreach (var go in s.Visuals.Values) if (go != null) Destroy(go);
        s.Visuals.Clear(); s.VisualRecipes.Clear();
        if (s.Replica && s.Object != null) Destroy(s.Object);
        s.Object = null;
        DestroyAnchor(s.Anchor); s.Anchor = null;
    }
    void SetMotion(LocalShip s, WaShipMotion m)
    {
        if (s.Samples.Count == 0 || m.revision > s.Motion.revision)
        {
            s.Samples.Add(new MotionSample { Time = Time.unscaledTime, Motion = m });
            if (s.Samples.Count > 16) s.Samples.RemoveAt(0);
        }
        s.Motion = m;
    }
    void AnimateReplicas()
    {
        float renderTime = Time.unscaledTime - .2f;
        foreach (var s in local.Values)
        {
            if (!s.Replica || s.Object == null || s.Motion.removed) continue;
            RefreshAnchor(s.Anchor, s.Record, "replica");
            while (s.Samples.Count > 2 && s.Samples[1].Time <= renderTime) s.Samples.RemoveAt(0);
            var pose = s.Motion;
            if (s.Samples.Count > 0)
            {
                pose = s.Samples[0].Motion;
                for (int i = 1; i < s.Samples.Count; i++)
                {
                    var a = s.Samples[i-1]; var b = s.Samples[i];
                    float f = Mathf.Clamp01((renderTime - a.Time) / Mathf.Max(.001f, b.Time - a.Time));
                    pose.offset = Vector3.Lerp(a.Motion.offset, b.Motion.offset, f);
                    pose.rotation = Quaternion.Slerp(a.Motion.rotation, b.Motion.rotation, f);
                    pose.scale = Vector3.Lerp(a.Motion.scale, b.Motion.scale, f);
                    if (renderTime <= b.Time) break;
                }
            }
            var t = s.Object.transform;
            t.localPosition = pose.offset;
            t.localRotation = pose.rotation;
            t.localScale = pose.scale;
        }
    }
    bool lastLoadBusy;
    void TraceLoadState()
    {
        bool busy = SaveLoadManager.HasInstance && SaveLoadManager.Instance.LoadInProgress;
        if (busy == lastLoadBusy) return;
        lastLoadBusy = busy;
        if (busy)
        {
            // Only a load which began in the connected session can replace
            // that player's old server-owned exterior encounters.
            reloadArmed = NetworkClient.active && NetworkClient.isConnected &&
                NetworkClient.connection != null && NetworkClient.connection.isAuthenticated;
            reloadPending = false;
        }
        else
        {
            if (reloadArmed && Outside)
            {
                if (++reloadSerial == 0) ++reloadSerial;
                reloadPending = true;
                nextReloadSend = 0f;
            }
            reloadArmed = false;
        }
        WarmAshesMultiplayerCompatibility.Trace(Tag + "Save load " + (busy ? "started" : "finished") + " peer=" + LocalPeerId() +
            " serverShips=" + server.Count + " localShips=" + local.Count + " nativeShips=" + native.Count + " areaClaims=" + population.Count);
    }
    static string ObjectPath(Transform t)
    {
        string path = ""; int depth = 0;
        while (t != null && depth++ < 7) { path = t.name + (path.Length == 0 ? "" : "/" + path); t = t.parent; }
        return path;
    }
    void RepairBoardingAdapters(LocalShip ship)
    {
        IPlayerActivable target = null;
        foreach (var c in ship.Object.GetComponents<Component>())
            if (c != null && BoardingType(c.GetType())) { target = c as IPlayerActivable; break; }
        if (target == null) return;
        foreach (var collider in ship.Object.GetComponentsInChildren<Collider>(true))
        {
            if (!collider.enabled || collider.isTrigger) continue;
            var adapter = collider.GetComponent<WaShipBoardingActivation>();
            if (adapter == null)
            {
                // Preserve other interactions; only fill empty collider activation routes.
                if (collider.GetComponent<IPlayerActivable>() != null) continue;
                adapter = collider.gameObject.AddComponent<WaShipBoardingActivation>();
                WarmAshesMultiplayerCompatibility.Trace(Tag + "Repaired boarding collider ship=" + ship.Record.id + " object=" + ObjectPath(collider.transform));
            }
            adapter.Ship = ship.Record.id; adapter.Target = target;
        }
    }

    readonly Dictionary<ulong, uint> questShipLinks = new Dictionary<ulong, uint>();
    static uint LocalPeerId()
    {
        return NetworkClient.connection != null && NetworkClient.connection.identity != null ? NetworkClient.connection.identity.netId : 0;
    }
    static bool ShipQuest(Quest q) { return q != null && !string.IsNullOrEmpty(q.QuestName) && q.QuestName.StartsWith("WAQ_SHIP", StringComparison.OrdinalIgnoreCase); }
    void QuestStarted(Quest q)
    {
        if (!Connected || !ShipQuest(q)) return;
        // Exact association only when WA starts this quest inside our captain relay.
        if (ownerInteraction.ship != 0 && questShipLinks.Count < MaxShips) questShipLinks[q.UID] = ownerInteraction.ship;
    }
    void CompleteLinkedSinking(Quest quest)
    {
        // Only an exact captain-relay link can select a hull. Never guess by proximity.
        uint id; LocalShip ship;
        if (!ShipQuest(quest) || !questShipLinks.TryGetValue(quest.UID, out id) ||
            !local.TryGetValue(id, out ship) || ship.Replica || ship.Record.source != LocalPeerId() ||
            ship.Object == null || ship.Motion.removed) return;
        try
        {
            object sink = null;
            foreach (var state in quest.GetTaskStates())
            {
                if (!state.set) continue;
                var task = quest.GetTask(state.symbol);
                if (task == null) continue;
                foreach (var action in task.Actions)
                    if (action != null && action.GetType().FullName == "DaggerfallWorkshop.Game.Questing.Actions.SinkShip")
                        sink = action;
            }
            if (sink == null) return; // Refusal and unrelated endings cannot sink a ship.
            Type sunkType = null;
            foreach (var type in sink.GetType().Assembly.GetTypes())
                if (type.Name == "SunkShip" && typeof(MonoBehaviour).IsAssignableFrom(type))
                {
                    if (sunkType != null) throw new InvalidOperationException("Ambiguous SunkShip type");
                    sunkType = type;
                }
            if (sunkType == null) { Debug.LogWarning(Tag + "Linked sinking unavailable ship=" + id + " SunkShip missing"); return; }
            if (ship.Object.GetComponent(sunkType) == null)
            {
                ship.Object.AddComponent(sunkType);
                WarmAshesMultiplayerCompatibility.Trace(Tag + "Linked sinking started ship=" + id + " quest=" + quest.UID + " type=" + sunkType.FullName);
            }
            else WarmAshesMultiplayerCompatibility.Trace(Tag + "Linked sinking already active ship=" + id + " quest=" + quest.UID);
        }
        catch (Exception ex) { Debug.LogWarning(Tag + "Linked sinking failed ship=" + id + " " + ex.Message); }
    }
    void QuestEnded(Quest quest)
    {
        if (!Connected || !Outside || quest == null || string.IsNullOrEmpty(quest.QuestName) ||
            !quest.QuestName.StartsWith("WAQ_SHIP", StringComparison.OrdinalIgnoreCase)) return;
        CompleteLinkedSinking(quest);
        NativeShip closest = null; double best = 250;
        foreach (var n in native.Values)
        {
            if (n.Id == 0 || n.Suppressed) continue;
            double distance = DistanceToLocal(n.Offer);
            if (distance < best) { best = distance; closest = n; }
        }
        if (closest != null) closest.NearQuestUntil = Time.unscaledTime + 30f;
        WarmAshesMultiplayerCompatibility.Trace(Tag + "Ship quest ended: " + quest.QuestName + " nearbyNative=" + (closest == null ? 0 : closest.Id));
    }
    void ObserveNativeMotion()
    {
        foreach (var n in native.Values)
        {
            LocalShip s;
            if (n.Id == 0 || n.Suppressed || n.Anchor == null || !local.TryGetValue(n.Id, out s) ||
                !IsLocalSource(s.Record) || s.Motion.removed || s.Replica ||
                (s.Object != null && s.Object != n.Object) || Time.unscaledTime - n.LastMotionAt < .1f) continue;
            RefreshAnchor(n.Anchor, s.Record, "source");
            n.LastMotionAt = Time.unscaledTime;
            var m = s.Motion;
            bool exists = n.Object != null && n.Object.activeInHierarchy;
            if (!exists)
            {
                // Streaming alone must not delete the shared encounter. Require a nearby
                // source and observed sinking or a recently completed WA ship quest.
                if (DistanceToLocal(n.Offer) > 250 || (!n.ObservedSinking && Time.unscaledTime > n.NearQuestUntil)) continue;
                m.removed = true;
            }
            else
            {
                m.offset = n.Object.transform.position - n.Anchor.position;
                m.rotation = n.Object.transform.rotation;
                m.scale = n.Object.transform.lossyScale;
                if (m.offset.y < -.5f) n.ObservedSinking = true;
            }
            if (!ValidMotion(m) || (m.removed == n.LastMotion.removed &&
                Vector3.Distance(m.offset, n.LastMotion.offset) < .01f &&
                Quaternion.Angle(m.rotation, n.LastMotion.rotation) < .05f &&
                Vector3.Distance(m.scale, n.LastMotion.scale) < .001f)) continue;
            m.revision = Math.Max(s.Motion.revision, n.LastMotion.revision) + 1;
            n.LastMotion = m;
            s.Motion = m;
            NetworkClient.Send(m);
            if (m.removed) WarmAshesMultiplayerCompatibility.Trace(Tag + "Source removed hull id=" + n.Id + "; tombstone sent.");
        }
    }
    void ReceiveRejected(WaShipRejected m)
    {
        NativeShip n;
        if (!native.TryGetValue(m.token, out n)) return;
        n.Rejected = true;
        SuppressNative(n);
        WarmAshesMultiplayerCompatibility.Trace(Tag + "Suppressed foreign population token=" + m.token + " model=" + n.Offer.model);
    }
    static bool Excluded(Transform t)
    {
        return t.GetComponentInParent<WaShipReplica>() != null ||
            t.GetComponentInParent<DaggerfallEntityBehaviour>() != null ||
            t.GetComponentInParent<NetworkIdentity>() != null;
    }
    bool NearNative(NativeShip n, Transform t, float margin)
    {
        if (n.Object == null || t == n.Object.transform || Excluded(t)) return false;
        Vector3 p = n.Object.transform.InverseTransformPoint(t.position);
        return Vector3.Distance(p, new Bounds(n.Offer.boundsCenter, n.Offer.boundsSize).ClosestPoint(p)) <= margin;
    }
    IEnumerable<Transform> Candidates(NativeShip n)
    {
        if (n.Object == null) yield break;
        // Keep WA siblings and inactive pieces. Requests outside the periodic
        // pass (including immediate rejection and interaction) get a fresh view.
        var objects = sharingScan ? scanObjects : new List<Transform>();
        if (!sharingScan || !haveSnapshot)
        {
            GameManager.Instance.StreamingWorld.StreamingTarget.GetComponentsInChildren<Transform>(true, objects);
            if (sharingScan) haveSnapshot = true;
        }
        Transform hull = n.Object.transform;
        var bounds = new Bounds(n.Offer.boundsCenter, n.Offer.boundsSize);
        foreach (var t in objects)
        {
            if (t == null || t == hull) continue;
            bool child = t.IsChildOf(hull);
            // Same hull-local distance as NearNative. Always keep descendants,
            // even ones outside the hull bounds. Avoid hierarchy component
            // lookups and managed name strings for distant siblings.
            if (!child)
            {
                Vector3 p = hull.InverseTransformPoint(t.position);
                if (Vector3.Distance(p, bounds.ClosestPoint(p)) > 12f) continue;
            }
            uint model;
            string objectName = t.name;
            if (objectName == "MP_WA_MerchantClick") continue;
            if (ReadModel(objectName, out model)) continue;
            if (child)
            {
                if (t.GetComponentInParent<WaShipReplica>() != null ||
                    t.GetComponentInParent<DaggerfallEntityBehaviour>() != null) continue;
            }
            else if (Excluded(t)) continue;
            if (child || objectName.StartsWith("WA_", StringComparison.Ordinal) ||
                t.GetComponent<DaggerfallBillboard>() != null || t.GetComponent<DaggerfallMesh>() != null)
                yield return t;
        }
    }
    void SuppressNative(NativeShip n)
    {
        if (n.Object == null) return;
        n.Suppressed = true;
        EnforceSuppression(n);
    }
    void EnforceSuppression(NativeShip n)
    {
        // Record initial states once, before disabling anything. Repeat the
        // search on subsequent ticks to catch delayed NPC and loot creation.
        if (n.Object != null)
            foreach (var t in Candidates(n))
                if ((t.GetComponent<DaggerfallBillboard>() != null || t.GetComponent<DaggerfallMesh>() != null ||
                    t.GetComponent<DaggerfallLoot>() != null || t.name.StartsWith("WA_Loot", StringComparison.Ordinal)) &&
                    !n.HiddenPieces.ContainsKey(t.gameObject)) n.HiddenPieces.Add(t.gameObject, t.gameObject.activeSelf);
        foreach (var p in n.HiddenPieces)
            if (p.Key != null && p.Key.activeSelf) p.Key.SetActive(false);
        if (n.Object != null && n.Object.activeSelf) n.Object.SetActive(false);
    }
    bool BelongsToRejectedShip(DaggerfallLoot loot)
    {
        foreach (var n in native.Values)
            if (n.Suppressed && (n.HiddenPieces.ContainsKey(loot.gameObject) || NearNative(n, loot.transform, LootBoundsMargin))) return true;
        return false;
    }
    static bool PartModel(Transform t, out uint model)
    {
        model = 0;
        string name = t.name;
        int start = name.IndexOf("[ID=", StringComparison.Ordinal);
        int count = 4;
        if (start < 0 && name.StartsWith("WA_Model [", StringComparison.Ordinal)) { start = 9; count = 1; }
        if (start < 0)
        {
            var mesh = t.GetComponent<MeshFilter>();
            return mesh != null && mesh.sharedMesh != null && uint.TryParse(mesh.sharedMesh.name, out model) &&
                model > 0 && model <= 999999 && !ModelAllowed(model);
        }
        int end = name.IndexOf(']', start + count);
        return end > start + count && uint.TryParse(name.Substring(start + count, end - start - count), out model) && !ModelAllowed(model);
    }
    void ScanAssemblies()
    {
        foreach (var n in native.Values)
        {
            LocalShip s;
            if (n.Id == 0 || n.Suppressed || n.Object == null || !n.Object.activeInHierarchy ||
                !local.TryGetValue(n.Id, out s) || !IsLocalSource(s.Record) || s.Motion.removed ||
                s.Replica || s.Object != n.Object) continue;
            if (diagnostics.Add("shipCallbacks:" + n.Id)) LogUnknown(n.Object.transform);
            var parts = new List<WaShipPart>();
            foreach (var t in Candidates(n))
            {
                if (t.GetComponentInParent<DaggerfallLoot>() != null || !t.gameObject.activeInHierarchy) continue;
                var billboard = t.GetComponent<DaggerfallBillboard>();
                uint model = 0;
                bool hasModel = PartModel(t, out model);
                // Meshes already embedded in the hull asset are instantiated with that asset.
                if (billboard == null && (!hasModel || (t.IsChildOf(n.Object.transform) && !IsWaAssemblyObject(t, n.Object.transform))))
                {
                    if (!hasModel) LogUnknown(t);
                    continue;
                }
                var p = new WaShipPart { key = t.gameObject.GetInstanceID(), model = model, sourceName = t.name,
                    billboard = billboard != null, position = n.Object.transform.InverseTransformPoint(t.position),
                    rotation = Quaternion.Inverse(n.Object.transform.rotation) * t.rotation,
                    scale = Divide(t.lossyScale, n.Object.transform.lossyScale) };
                if (billboard != null) { p.archive = billboard.Summary.Archive; p.record = billboard.Summary.Record; p.faceY = billboard.FaceY; }
                p.interactive = HasInteraction(n, t);
                try { CaptureTalk(t, ref p); }
                catch (Exception ex)
                {
                    if (diagnostics.Add("talk:" + t.name)) Debug.LogWarning(Tag + "Talk metadata unavailable: " + ex.Message);
                    p.talkType = p.talkData = null;
                }
                if (MerchantTypeName(p.talkType) || t.name.StartsWith("WA_ShipMerchant", StringComparison.Ordinal))
                {
                    var gate = AttachMerchantGate(n.Id, p.key, t.gameObject);
                    // Do not publish the same native merchant under two hulls.
                    if (gate != null && gate.Ship != n.Id) continue;
                }
                if (t.name.StartsWith("WA_ShipNPC", StringComparison.Ordinal) && string.IsNullOrEmpty(p.talkType)) LogUnknown(t);
                if (p.talkData != null && p.talkData.Length > 8192) p.talkType = p.talkData = null;
                if (!ValidParts(new[] { p }))
                {
                    if (diagnostics.Add("invalid:" + t.name + ":" + p.archive + ":" + p.record))
                        Debug.LogWarning(Tag + "Skipped invalid part " + t.name + " archive=" + p.archive + " record=" + p.record + " model=" + p.model);
                    continue;
                }
                parts.Add(p);
                if (parts.Count == MaxParts) break;
            }
            parts.Sort((a,b) => a.key.CompareTo(b.key));
            var values = parts.ToArray();
            if (!ValidParts(values)) continue;
            string signature = Signature(values);
            if (signature != n.DetailSignature)
            { n.DetailSignature = signature; n.DetailsRevision++; }
            else if (s.DetailsRevision >= n.DetailsRevision) continue;
            NetworkClient.Send(new WaShipDetails { id = n.Id, revision = n.DetailsRevision, parts = values });
            WarmAshesMultiplayerCompatibility.Trace(Tag + "Assembly id=" + n.Id + " revision=" + n.DetailsRevision + " parts=" + parts.Count);
        }
    }
    [System.Diagnostics.Conditional("UNITY_EDITOR"), System.Diagnostics.Conditional("DEVELOPMENT_BUILD")]
    void LogUnknown(Transform t)
    {
        var names = new List<string>();
        foreach (var c in t.GetComponents<Component>()) if (c != null) names.Add(c.GetType().FullName);
        var mesh = t.GetComponent<MeshFilter>();
        string description = t.name + " mesh=" + (mesh != null && mesh.sharedMesh != null ? mesh.sharedMesh.name : "none") +
            " components=" + string.Join(",", names.ToArray());
        foreach (var c in t.GetComponents<Component>())
            if (IsWa(c))
                foreach (var method in c.GetType().GetMethods(ReflectInstance | BindingFlags.DeclaredOnly))
                    if (method.Name.IndexOf("Activ", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        method.Name.IndexOf("Click", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        method.Name.IndexOf("Enter", StringComparison.OrdinalIgnoreCase) >= 0)
                        description += " callback=" + method.ToString();
        if (diagnostics.Count < 80 && diagnostics.Add(description)) WarmAshesMultiplayerCompatibility.Trace(Tag + "Unmapped ship object: " + description);
    }
    static Vector3 Divide(Vector3 a, Vector3 b) { return new Vector3(a.x/b.x, a.y/b.y, a.z/b.z); }
    static string Signature(WaShipPart[] parts)
    {
        var text = new StringBuilder();
        foreach (var p in parts)
        {
            text.Append(p.sourceName).Append(p.interactive).Append(p.talkType).Append(p.talkData).Append(p.key).Append(':').Append(p.model).Append(':').Append(p.archive).Append(':').Append(p.record).Append(':').Append(p.faceY);
            // Billboards turn to face the camera; this is not an authoritative NPC state change.
            foreach (float f in new[] { p.position.x,p.position.y,p.position.z,p.scale.x,p.scale.y,p.scale.z,
                p.billboard ? 0 : p.rotation.x,p.billboard ? 0 : p.rotation.y,p.billboard ? 0 : p.rotation.z,p.billboard ? 1 : p.rotation.w })
                text.Append(':').Append(Math.Round(f, 2).ToString(CultureInfo.InvariantCulture));
            text.Append(';');
        }
        return text.ToString();
    }
    void ApplyParts(LocalShip s)
    {
        if (!s.Replica || s.Object == null || s.Motion.removed) return;
        var live = new HashSet<int>();
        foreach (var p in s.Parts)
        {
            live.Add(p.key);
            GameObject go;
            string recipe = p.sourceName + ":" + p.billboard + ":" + p.model + ":" + p.archive + ":" + p.record + ":" + p.interactive + ":" + p.talkType + ":" + (MerchantTypeName(p.talkType) ? "" : p.talkData);
            string previous;
            if (s.VisualRecipes.TryGetValue(p.key, out previous) && previous != recipe &&
                s.Visuals.TryGetValue(p.key, out go) && go != null) Destroy(go);
            if (!s.Visuals.TryGetValue(p.key, out go) || go == null)
            {
                try
                {
                    go = p.billboard ? GameObjectHelper.CreateDaggerfallBillboardGameObject(p.archive, p.record, s.Object.transform) :
                        MeshReplacement.ImportCustomGameobject(p.model, s.Object.transform, Matrix4x4.identity);
                    if (go == null && !p.billboard) go = GameObjectHelper.CreateDaggerfallMeshGameObject(p.model, s.Object.transform);
                    if (go == null) continue;
                    go.name = string.IsNullOrEmpty(p.sourceName) ? "MP_WA_Detail_" + p.key : p.sourceName;
                    go.AddComponent<WaShipReplica>();
                    // Visual replicas must not start a second local WA event.
                    foreach (var c in go.GetComponentsInChildren<Collider>(true)) c.enabled = false;
                    foreach (var e in go.GetComponentsInChildren<DaggerfallEntityBehaviour>(true)) e.gameObject.SetActive(false);
                    foreach (var l in go.GetComponentsInChildren<DaggerfallLoot>(true)) l.gameObject.SetActive(false);
                    s.Visuals[p.key] = go; s.VisualRecipes[p.key] = recipe;
                    ConfigureInteraction(s, p, go);
                }
                catch (Exception ex) { if (diagnostics.Add("part:" + p.model + ":" + p.archive + ":" + p.record)) Debug.LogWarning(Tag + "Part unavailable: " + ex.Message); continue; }
            }
            go.transform.localPosition = p.position;
            if (!p.billboard) go.transform.localRotation = p.rotation;
            go.transform.localScale = p.scale;
            var b = go.GetComponent<DaggerfallBillboard>();
            if (b != null) b.FaceY = p.faceY;
        }
        foreach (var pair in new List<KeyValuePair<int, GameObject>>(s.Visuals))
            if (!live.Contains(pair.Key)) { if (pair.Value != null) Destroy(pair.Value); s.Visuals.Remove(pair.Key); s.VisualRecipes.Remove(pair.Key); }
    }

    // WA's renamed child objects are separate event pieces, not the base hull asset.
    static bool IsWaAssemblyObject(Transform t, Transform hull)
    {
        for (; t != null && t != hull; t = t.parent)
            if (t.name.StartsWith("WA_ShipDetail", StringComparison.Ordinal) ||
                t.name.StartsWith("WA_ShipNPC", StringComparison.Ordinal) ||
                t.name.StartsWith("WA_ShipMerchant", StringComparison.Ordinal)) return true;
        return false;
    }
    static readonly BindingFlags ReflectInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    static bool MerchantTypeName(string name)
    {
        return !string.IsNullOrEmpty(name) && (name == "WAShipMerchant" || name == "WA_ShipMerchant" ||
            (name.StartsWith("WarmAshes.", StringComparison.Ordinal) &&
             name.Substring(name.LastIndexOf('.') + 1).Replace("_", "") == "WAShipMerchant"));
    }
    static bool IsMerchantPart(WaShipPart p)
    { return MerchantTypeName(p.talkType) || (!string.IsNullOrEmpty(p.sourceName) && p.sourceName.StartsWith("WA_ShipMerchant", StringComparison.Ordinal)); }
    static bool MerchantType(Type type)
    {
        return type != null && MerchantTypeName(type.FullName) && typeof(IPlayerActivable).IsAssignableFrom(type);
    }
    static bool MerchantKeys(Type owner, FieldInfo field)
    {
        return MerchantType(owner) && field.FieldType == typeof(List<string>) &&
            field.Name.Equals("remainingItemKeys", StringComparison.OrdinalIgnoreCase);
    }
    static bool TalkType(Type type)
    {
        return type != null && (string.IsNullOrEmpty(type.Namespace) || type.Namespace.StartsWith("WarmAshes", StringComparison.Ordinal)) &&
            (type.Name.Replace("_", "").Equals("WATalkNPC", StringComparison.OrdinalIgnoreCase) || MerchantType(type));
    }
    static bool BoardingType(Type type)
    {
        return type != null && (string.IsNullOrEmpty(type.Namespace) || type.Namespace.StartsWith("WarmAshes", StringComparison.Ordinal)) &&
            type.Name.Replace("_", "").Equals("WAEnterShip", StringComparison.Ordinal) && typeof(IPlayerActivable).IsAssignableFrom(type);
    }
    static bool Scalar(Type type) { return type == typeof(string) || type.IsEnum || type == typeof(bool) || type == typeof(int) || type == typeof(float); }
    static void CaptureTalk(Transform t, ref WaShipPart part) { CaptureSettings(t, ref part, false); }
    static void CaptureSettings(Transform t, ref WaShipPart part, bool boarding)
    {
        var components = t.GetComponents<Component>();
        Component merchantComponent = null;
        if (!boarding) foreach (var c in components) if (c != null && MerchantType(c.GetType())) { merchantComponent = c; break; }
        foreach (var component in components)
        {
            if (component == null || (merchantComponent != null && component != merchantComponent) ||
                !(boarding ? BoardingType(component.GetType()) : TalkType(component.GetType()))) continue;
            var fields = new List<WaTalkField>();
            foreach (var field in component.GetType().GetFields(ReflectInstance))
            {
                bool merchantStock = MerchantKeys(component.GetType(), field);
                if (field.IsStatic || field.IsInitOnly || (!merchantStock && (field.IsNotSerialized || !Scalar(field.FieldType) ||
                    (!field.IsPublic && !Attribute.IsDefined(field, typeof(SerializeField)))))) continue;
                object value = field.GetValue(component);
                if (MerchantKeys(component.GetType(), field))
                {
                    var keys = value as List<string>;
                    if (keys != null && (keys.Count > 256 || keys.Exists(k => k != null && k.Length > 512)))
                        throw new InvalidOperationException("Merchant stock exceeds supported size");
                    fields.Add(new WaTalkField { name = field.Name, value = JsonUtility.ToJson(new WaMerchantKeys { isNull = keys == null, keys = keys == null ? new string[0] : keys.ToArray() }) });
                }
                else fields.Add(new WaTalkField { name = field.Name, value = value == null ? "" : Convert.ToString(value, CultureInfo.InvariantCulture) });
            }
            var stockField = MerchantStockField(component.GetType());
            if (stockField != null && !fields.Exists(f => string.Equals(f.name, stockField.Name, StringComparison.OrdinalIgnoreCase)))
            {
                var keys = stockField.GetValue(component) as List<string>;
                string[] snapshot = keys == null ? new string[0] : keys.ToArray();
                if (!ValidMerchantKeys(snapshot)) throw new InvalidOperationException("Merchant stock exceeds supported size");
                fields.Add(new WaTalkField { name = stockField.Name, value = JsonUtility.ToJson(new WaMerchantKeys { isNull = keys == null, keys = snapshot }) });
            }
            part.talkType = component.GetType().FullName;
            part.talkData = JsonUtility.ToJson(new WaTalkFields { fields = fields.ToArray() });
            return;
        }
    }
    bool RestoreTalk(WaShipPart part, GameObject go) { return RestoreSettings(part, go, false); }
    bool RestoreSettings(WaShipPart part, GameObject go, bool boarding)
    {
        if (string.IsNullOrEmpty(part.talkType)) return false;
        Type type = null;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        { type = assembly.GetType(part.talkType, false); if (type != null) break; }
        if (!(boarding ? BoardingType(type) : TalkType(type)) || !typeof(MonoBehaviour).IsAssignableFrom(type))
        {
            if (diagnostics.Add("missingTalk:" + part.talkType)) Debug.LogWarning(Tag + "Installed talk component not found: " + part.talkType);
            return false;
        }
        var data = JsonUtility.FromJson<WaTalkFields>(part.talkData);
        if (data == null || data.fields == null || data.fields.Length > 64) return false;
        // Inactive construction lets serialized settings arrive before Awake/Start.
        go.SetActive(false);
        Component component = go.AddComponent(type);
        try
        {
            foreach (var item in data.fields)
            {
                var field = string.Equals(item.name, "remainingItemKeys", StringComparison.OrdinalIgnoreCase) && MerchantType(type) ?
                    MerchantStockField(type) : type.GetField(item.name, ReflectInstance);
                bool merchantStock = field != null && MerchantKeys(type, field);
                if (field == null || field.IsStatic || field.IsInitOnly || (!merchantStock && (field.IsNotSerialized || !Scalar(field.FieldType) ||
                    (!field.IsPublic && !Attribute.IsDefined(field, typeof(SerializeField)))))) continue;
                if (MerchantKeys(type, field))
                {
                    var saved = JsonUtility.FromJson<WaMerchantKeys>(item.value);
                    if (saved == null || (saved.keys != null && (saved.keys.Length > 256 ||
                        Array.Exists(saved.keys, k => k != null && k.Length > 512))))
                        throw new InvalidOperationException("Invalid merchant stock");
                    field.SetValue(component, saved.isNull || saved.keys == null ? null : new List<string>(saved.keys));
                    continue;
                }
                object value = field.FieldType.IsEnum ? Enum.Parse(field.FieldType, item.value) :
                    Convert.ChangeType(item.value, field.FieldType, CultureInfo.InvariantCulture);
                field.SetValue(component, value);
            }
            go.SetActive(true);
            return true;
        }
        catch
        {
            // Do not leave a partially configured talk script enabled.
            var behaviour = component as Behaviour; if (behaviour != null) behaviour.enabled = false;
            Destroy(component); go.SetActive(true); throw;
        }
    }
    static bool IsWa(Component component)
    {
        if (component == null) return false;
        Type type = component.GetType();
        if (type.Namespace != null && type.Namespace.StartsWith("WarmAshes", StringComparison.Ordinal)) return true;
        string name = type.Name.Replace("_", "");
        return string.IsNullOrEmpty(type.Namespace) && (name == "WATalkNPC" || name == "WAEnterShip" || MerchantType(type));
    }
    static PlayerActivate.CustomActivation RegisteredActivation(Transform t)
    {
        var field = typeof(PlayerActivate).GetField("customModActivations", BindingFlags.Static | BindingFlags.NonPublic);
        var map = field == null ? null : field.GetValue(null) as IDictionary;
        string name = t.name; int end = name.IndexOf(']'); if (end >= 0) name = name.Substring(0, end + 1);
        if (map == null || !map.Contains(name)) return null;
        object entry = map[name]; var actionField = entry.GetType().GetField("Action", ReflectInstance);
        var action = actionField == null ? null : actionField.GetValue(entry) as PlayerActivate.CustomActivation;
        if (action == null || action.Method.DeclaringType == null || action.Method.DeclaringType.Namespace == null ||
            !action.Method.DeclaringType.Namespace.StartsWith("WarmAshes", StringComparison.Ordinal)) return null;
        return action;
    }
    static bool HasInteraction(NativeShip n, Transform t)
    {
        foreach (var c in t.GetComponents<Component>()) if (IsWa(c) && c is IPlayerActivable) return true;
        if (RegisteredActivation(t) != null) return true;
        // Candidate only; owner resolves the real callback before invoking anything.
        var b = t.GetComponent<DaggerfallBillboard>();
        return b != null && ((b.Summary.Archive == 195 && b.Summary.Record == 1) ||
            (b.Summary.Archive == 3101 && b.Summary.Record == 93));
    }
    void ConfigureInteraction(LocalShip s, WaShipPart part, GameObject go)
    {
        if (!part.interactive && string.IsNullOrEmpty(part.talkType)) return;
        var mesh = go.GetComponent<MeshFilter>();
        if (mesh == null || mesh.sharedMesh == null) return;
        var collider = go.AddComponent<BoxCollider>();
        collider.center = mesh.sharedMesh.bounds.center;
        var size = mesh.sharedMesh.bounds.size; size.z = Mathf.Max(.1f, size.z);
        collider.size = size; collider.isTrigger = true;
        try
        {
            if (RestoreTalk(part, go))
            {
                if (IsMerchantPart(part) && AttachMerchantGate(s.Record.id, part.key, go) == null) collider.enabled = false;
                return;
            }
        }
        catch (Exception ex) { Debug.LogWarning(Tag + "Talk component unavailable: " + ex.Message); }
        // A merchant must not fall through to the generic remote conversation
        // route, which would bypass the authoritative stock lease.
        if (IsMerchantPart(part)) { collider.enabled = false; return; }
        var activator = go.AddComponent<WaShipNpcActivation>();
        activator.Ship = s.Record.id; activator.Part = part.key;
    }

    sealed class InteractionRoute
    {
        public uint token, ship, requester, owner, step;
        public int part;
        public float expires;
        public bool prompted;
        public int[] buttons;
    }
    readonly Dictionary<uint, InteractionRoute> interactionRoutes = new Dictionary<uint, InteractionRoute>();
    uint nextInteraction;
    WaShipInteract ownerInteraction;
    float ownerInteractionUntil;
    object ownerPreviousWindow;
    DaggerfallMessageBox ownerPrompt, remotePrompt;
    bool ownerPromptSent;
    uint ownerStep;
    float ownerTransitionUntil;
    uint remoteToken;
    float nextInteractionRequest;

    void InstallInteractionHandlers()
    {
        if (NetworkServer.active)
        {
            NetworkServer.ReplaceHandler<WaShipInteract>(RouteInteraction);
            NetworkServer.ReplaceHandler<WaShipPrompt>(RoutePrompt);
            NetworkServer.ReplaceHandler<WaShipAnswer>(RouteAnswer);
        }
        if (NetworkClient.active)
        {
            NetworkClient.ReplaceHandler<WaShipInteract>(RunInteraction);
            NetworkClient.ReplaceHandler<WaShipPrompt>(ShowRemotePrompt);
            NetworkClient.ReplaceHandler<WaShipAnswer>(AnswerOriginalPrompt);
        }
    }
    static NetworkConnection Connection(uint id)
    {
        foreach (var c in NetworkServer.connections.Values) if (c != null && c.identity != null && c.identity.netId == id) return c;
        return null;
    }
    public static void ActivateReplica(uint ship, int part, float distance)
    {
        if (instance == null || !Connected || !Outside || distance > 5f || !HullReady(ship) || Time.unscaledTime < instance.nextInteractionRequest) return;
        instance.nextInteractionRequest = Time.unscaledTime + 1f;
        NetworkClient.Send(new WaShipInteract { ship = ship, part = part });
    }
    void RouteInteraction(NetworkConnection conn, WaShipInteract m)
    {
        var player = Player(conn); ServerShip ship;
        if (player == null || !WithinBudget(conn) || !server.TryGetValue(m.ship, out ship) || ship.Motion.removed) return;
        WaShipPart? target = null;
        foreach (var p in ship.Parts) if (p.key == m.part && p.interactive) { target = p; break; }
        if (!target.HasValue || IsMerchantPart(target.Value)) return;
        var offset = ship.Motion.offset + ship.Motion.rotation * Vector3.Scale(target.Value.position, ship.Motion.scale);
        if (Horizontal(ship.Record.worldX + (int)(offset.x * 40), ship.Record.worldZ + (int)(offset.z * 40), player.x, player.z) > 8) return;
        // The existing quest protocol is party scoped; never start another party's event through this bridge.
        if (!MultiplayerPartyManager.AreSameParty(conn.identity.netId, ship.Source))
        { conn.Send(new WaShipPrompt { text = "Join the ship owner's party to start this encounter." }); return; }
        var owner = Connection(ship.Source); var ownerPlayer = Player(owner);
        if (ownerPlayer == null || Horizontal(ship.Record.worldX, ship.Record.worldZ, ownerPlayer.x, ownerPlayer.z) > 350)
        { conn.Send(new WaShipPrompt { text = "The ship's encounter owner is unavailable or too far away." }); return; }
        foreach (var route in interactionRoutes.Values)
            if (route.expires > Time.unscaledTime && (route.ship == m.ship || route.owner == ship.Source || route.requester == conn.identity.netId))
            { conn.Send(new WaShipPrompt { text = "A ship conversation is already in progress." }); return; }
        WarmAshesMultiplayerCompatibility.Trace(Tag + "Captain route ship=" + m.ship + " owner=" + ship.Source + " requester=" + conn.identity.netId);
        var r = new InteractionRoute { token = ++nextInteraction, ship = m.ship, part = m.part,
            requester = conn.identity.netId, owner = ship.Source, expires = Time.unscaledTime + 60f };
        interactionRoutes[r.token] = r;
        owner.Send(new WaShipInteract { ship = r.ship, part = r.part, token = r.token });
    }
    void RunInteraction(WaShipInteract request)
    {
        if (!Connected || !Outside) return;
        if (ownerInteraction.token != 0 || !(DaggerfallUI.UIManager.TopWindow is DaggerfallHUD))
        { NetworkClient.Send(new WaShipPrompt { token = request.token, text = "The encounter owner is busy. Try again shortly." }); return; }
        NativeShip source = null;
        foreach (var n in native.Values) if (n.Id == request.ship && !n.Suppressed && n.Object != null) { source = n; break; }
        LocalShip s;
        if (source == null || !local.TryGetValue(request.ship, out s) || !IsLocalSource(s.Record) || s.Motion.removed || s.Replica)
        {
            NetworkClient.Send(new WaShipPrompt { token = request.token, text = "The original encounter NPC is unavailable after streaming. Try again when the native ship is available." });
            return;
        }
        Transform target = null;
        foreach (var t in Candidates(source)) if (t.gameObject.GetInstanceID() == request.part && t.gameObject.activeInHierarchy) { target = t; break; }
        if (target == null) { NetworkClient.Send(new WaShipPrompt { token = request.token, text = "That NPC is no longer available." }); return; }
        ownerInteraction = request; ownerInteractionUntil = Time.unscaledTime + 60f;
        ownerPreviousWindow = DaggerfallUI.UIManager.TopWindow; ownerPrompt = null; ownerPromptSent = false;
        ownerStep = 0; ownerTransitionUntil = Time.unscaledTime + 2f;
        try
        {
            RaycastHit hit;
            if (!HitOriginal(target, out hit)) throw new InvalidOperationException("original NPC has no usable collider");
            var action = RegisteredActivation(target);
            if (action != null) { action(hit); return; }
            for (Transform t = target; t != null; t = t.parent)
            {
                foreach (var c in t.GetComponents<Component>())
                    if (IsWa(c) && c is IPlayerActivable) { ((IPlayerActivable)c).Activate(hit); return; }
                if (t == source.Object.transform) break;
            }
            LogUnknown(source.Object.transform);
            throw new InvalidOperationException("no registered WA callback or IPlayerActivable on NPC/ship");
        }
        catch (Exception ex)
        {
            Debug.LogWarning(Tag + "Interaction not run: " + ex.Message);
            NetworkClient.Send(new WaShipPrompt { token = request.token, text = "This WA interaction is not supported yet. See Player.log." });
            ownerInteraction = new WaShipInteract();
        }
    }
    static bool HitOriginal(Transform target, out RaycastHit hit)
    {
        hit = new RaycastHit();
        foreach (var c in target.GetComponentsInChildren<Collider>())
        {
            if (!c.enabled) continue;
            var center = c.bounds.center;
            foreach (var direction in new[] { Vector3.forward, Vector3.right, Vector3.up })
            {
                var ray = new Ray(center - direction * 2f, direction);
                if (c.Raycast(ray, out hit, 4f)) return true;
            }
        }
        return false;
    }
    void RoutePrompt(NetworkConnection conn, WaShipPrompt prompt)
    {
        InteractionRoute route;
        if (Player(conn) == null || !interactionRoutes.TryGetValue(prompt.token, out route) || route.owner != conn.identity.netId ||
            route.expires <= Time.unscaledTime || prompt.text == null || prompt.text.Length > 8192 ||
            (prompt.buttons != null && prompt.buttons.Length > 8)) return;
        if (prompt.buttons != null)
            foreach (int button in prompt.buttons) if (!Enum.IsDefined(typeof(DaggerfallMessageBox.MessageBoxButtons), button)) return;
        if (prompt.advance)
        {
            if (prompt.step != route.step) return;
            route.prompted = false; route.buttons = null;
            var requester = Connection(route.requester); if (requester != null) requester.Send(prompt);
            return;
        }
        if (prompt.buttons != null && prompt.buttons.Length > 0)
        {
            if (route.prompted || prompt.step != route.step + 1) return;
            route.step = prompt.step;
        }
        route.buttons = prompt.buttons; route.prompted = true;
        route.expires = Time.unscaledTime + 60f;
        var target = Connection(route.requester); if (target != null) target.Send(prompt);
        if (prompt.buttons == null || prompt.buttons.Length == 0) interactionRoutes.Remove(prompt.token);
    }
    void ShowRemotePrompt(WaShipPrompt prompt)
    {
        if (remotePrompt != null && prompt.token == remoteToken)
        { remotePrompt.CloseWindow(); remotePrompt = null; }
        if (string.IsNullOrEmpty(prompt.text)) return;
        var box = new DaggerfallMessageBox(DaggerfallUI.UIManager);
        box.SetText(prompt.text);
        if (prompt.buttons == null || prompt.buttons.Length == 0)
        { box.ClickAnywhereToClose = true; box.Show(); return; }
        remoteToken = prompt.token; remotePrompt = box;
        foreach (int button in prompt.buttons) box.AddButton((DaggerfallMessageBox.MessageBoxButtons)button);
        box.OnButtonClick += (sender, button) =>
        {
            if (remotePrompt != sender) return;
            remotePrompt = null; remoteToken = 0;
            sender.CloseWindow(); NetworkClient.Send(new WaShipAnswer { token = prompt.token, step = prompt.step, button = (int)button });
        };
        box.Show();
    }
    void RouteAnswer(NetworkConnection conn, WaShipAnswer answer)
    {
        InteractionRoute route;
        if (Player(conn) == null || !interactionRoutes.TryGetValue(answer.token, out route) || route.requester != conn.identity.netId ||
            route.expires <= Time.unscaledTime || answer.step != route.step || !route.prompted || route.buttons == null || Array.IndexOf(route.buttons, answer.button) < 0) return;
        route.prompted = false; route.buttons = null; // one choice per step; keep route for subsequent prompts
        route.expires = Time.unscaledTime + 60f;
        var owner = Connection(route.owner); if (owner != null) owner.Send(answer);
    }
    static bool IsWaPrompt(DaggerfallMessageBox box)
    {
        // QuestNetSync already owns quest message boxes. Only bridge a direct WA
        // callback's initial prompt, or the requester could receive two choice UIs.
        var field = typeof(DaggerfallMessageBox).GetField("OnButtonClick", ReflectInstance);
        var handlers = field == null ? null : field.GetValue(box) as Delegate;
        if (handlers == null) return false;
        foreach (var handler in handlers.GetInvocationList())
        {
            var type = handler.Method.DeclaringType;
            if (type != null && type.Namespace != null && type.Namespace.StartsWith("WarmAshes", StringComparison.Ordinal)) return true;
        }
        return false;
    }
    static List<Button> PromptButtons(DaggerfallMessageBox box)
    {
        var f = typeof(DaggerfallMessageBox).GetField("buttons", ReflectInstance);
        return f == null ? null : f.GetValue(box) as List<Button>;
    }
    void AnswerOriginalPrompt(WaShipAnswer answer)
    {
        if (ownerInteraction.token != answer.token || ownerStep != answer.step || ownerPrompt == null || !ReferenceEquals(DaggerfallUI.UIManager.TopWindow, ownerPrompt)) return;
        var buttons = PromptButtons(ownerPrompt); if (buttons == null) return;
        foreach (var button in buttons)
            if ((int)(DaggerfallMessageBox.MessageBoxButtons)button.Tag == answer.button)
            {
                ownerPreviousWindow = ownerPrompt;
                ownerPrompt = null; ownerPromptSent = false;
                ownerTransitionUntil = Time.unscaledTime + 2f;
                ownerInteractionUntil = Time.unscaledTime + 60f;
                button.TriggerMouseClick(); // DFU's actual button event invokes WA's original handler.
                return;
            }
    }
    void TickInteractions()
    {
        if (interactionRoutes.Count != 0)
        {
            foreach (var pair in new List<KeyValuePair<uint, InteractionRoute>>(interactionRoutes))
                if (pair.Value.expires < Time.unscaledTime)
                {
                    var conn = Connection(pair.Value.requester);
                    if (conn != null) conn.Send(new WaShipPrompt { token = pair.Key, text = "The ship interaction timed out. Try again." });
                    interactionRoutes.Remove(pair.Key);
                }
        }
        if (ownerInteraction.token == 0 || !Connected) return;
        var window = DaggerfallUI.UIManager.TopWindow;
        if (ownerInteractionUntil < Time.unscaledTime || (ownerPromptSent && !ReferenceEquals(window, ownerPrompt)))
        {
            NetworkClient.Send(new WaShipPrompt { token = ownerInteraction.token, text = "The original ship conversation has closed." });
            ownerInteraction = new WaShipInteract(); ownerPrompt = null; return;
        }
        if (!ownerPromptSent && window is DaggerfallHUD && Time.unscaledTime >= ownerTransitionUntil)
        {
            NetworkClient.Send(new WaShipPrompt { token = ownerInteraction.token, text = "" });
            ownerInteraction = new WaShipInteract(); ownerPrompt = null; return;
        }
        if (ownerPromptSent || ReferenceEquals(window, ownerPreviousWindow)) return;
        var box = window as DaggerfallMessageBox;
        if (box == null || !IsWaPrompt(box)) return;
        var buttons = PromptButtons(box);
        var labelField = typeof(DaggerfallMessageBox).GetField("label", ReflectInstance);
        var label = labelField == null ? null : labelField.GetValue(box) as MultiFormatTextLabel;
        if (buttons == null || buttons.Count == 0 || buttons.Count > 8 || label == null || label.TextLabels.Count == 0) return;
        var text = new StringBuilder(); foreach (var line in label.TextLabels) text.AppendLine(line.Text);
        if (text.Length > 8192) return;
        var values = new List<int>(); foreach (var button in buttons) values.Add((int)(DaggerfallMessageBox.MessageBoxButtons)button.Tag);
        ownerPrompt = box; ownerPromptSent = true;
        uint token = ownerInteraction.token;
        uint step = ++ownerStep;
        ownerInteractionUntil = Time.unscaledTime + 60f;
        box.OnButtonClick += (sender, button) =>
        {
            if (ownerInteraction.token != token || ownerStep != step || ownerPrompt != sender) return;
            ownerPreviousWindow = sender; ownerPrompt = null; ownerPromptSent = false;
            ownerTransitionUntil = Time.unscaledTime + 2f;
            NetworkClient.Send(new WaShipPrompt { token = token, step = step, advance = true, text = "" });
        };
        NetworkClient.Send(new WaShipPrompt { token = token, step = step, text = text.ToString(), buttons = values.ToArray() });
    }
    // Shared ship-merchant stock. Separate from ship geometry, loot and the
    // regular shop system. The dedicated server never loads a WA component.
    sealed class MerchantStock
    {
        public WaShipPart Part;
        public bool Ready, NullList, Blocked;
        public string[] Keys;
        public uint Revision;
        public MerchantLease Lease;
    }
    sealed class MerchantLease
    {
        public MerchantStock Stock;
        public ServerShip Ship;
        public NetworkConnection Connection;
        public uint Player, Token, Request, Sequence;
        public int Part;
        public bool Faulted;
    }
    sealed class MerchantPending
    {
        public WaShipMerchantGate Gate;
        public Collider Original;
        public RaycastHit Hit;
        public uint Request, Ship;
        public int Part;
        public float At;
        public NetworkConnection Connection;
    }
    sealed class MerchantLocalSession
    {
        public WaShipMerchantGate Gate;
        public NetworkConnection Connection;
        public uint Ship, Token, Sequence;
        public int Part;
        public bool Ready, NullList, Activating, Closing, SeenWindow, SawTrade, TradeConfirmed, AwaitingRemoval, InvalidStock, Abort;
        public readonly HashSet<IUserInterfaceWindow> OwnedWindows = new HashSet<IUserInterfaceWindow>();
        public float NextPoll;
        public string[] Last;
        public float HudSince = -1f;
        public IUserInterfaceWindow Baseline;
        public IUserInterfaceManager Manager;
        public DaggerfallTradeWindow Trade;
        public DaggerfallTradeWindow.OnTradeHandler TradeHook;
        public EventHandler WindowHook;
        public bool Reordered, TradeValidated, OtherWindowSeen;
        public IUserInterfaceWindow PreludeWindow;
        public int PreludeRestores;
    }
    readonly Dictionary<NetworkConnection, MerchantLease> merchantLeases = new Dictionary<NetworkConnection, MerchantLease>();
    readonly List<MerchantLease> merchantExpired = new List<MerchantLease>();
    readonly HashSet<WaShipMerchantGate> merchantGates = new HashSet<WaShipMerchantGate>();
    readonly List<WaShipMerchantGate> deadMerchantGates = new List<WaShipMerchantGate>();
    MerchantPending merchantPending;
    MerchantLocalSession merchantSession;
    uint nextMerchantRequest, nextMerchantToken;
    float merchantCheckAt, nextMerchantClick;

    static uint NextNonzero(ref uint n) { if (++n == 0) ++n; return n; }
    // Match the exact field supported by v3.13, including a private field
    // that may live in the mod's base class. No assumptions about other fields.
    internal static FieldInfo MerchantStockField(Type type)
    {
        if (!MerchantType(type)) return null;
        for (Type t = type; t != null; t = t.BaseType)
        {
            var f = t.GetField("remainingItemKeys", ReflectInstance | BindingFlags.DeclaredOnly | BindingFlags.IgnoreCase);
            if (f != null && !f.IsStatic && !f.IsInitOnly && f.FieldType == typeof(List<string>)) return f;
        }
        return null;
    }
    // TEST3 diagnostics identified the installed WA's real source of
    // stock: npcItems, a DFU ItemCollection separate from remainingItemKeys.
    // Only the exact known field/type is accepted; no third-party source.
    internal static FieldInfo MerchantInventoryField(Type type)
    {
        if (!MerchantType(type)) return null;
        for (Type t = type; t != null; t = t.BaseType)
        {
            var f = t.GetField("npcItems", ReflectInstance | BindingFlags.DeclaredOnly | BindingFlags.IgnoreCase);
            if (f != null && !f.IsStatic && f.FieldType == typeof(ItemCollection)) return f;
        }
        return null;
    }
    static bool ValidMerchantKeys(string[] keys)
    {
        if (keys == null || keys.Length > 256) return false;
        int bytes = 0;
        foreach (var k in keys)
        {
            if (k != null && k.Length > 512) return false;
            bytes += (k == null ? 0 : Encoding.UTF8.GetByteCount(k)) + 4;
            if (bytes > 8192) return false;
        }
        return true;
    }
    static bool SameKeys(string[] a, string[] b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; ++i) if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
        return true;
    }
    // WA's own diagnostic keys are group|template|material|stackCount|
    // shortName|LongName|value (including potion name and worth). Preserve
    // exact identifiers, allowing only quantity reductions for known keys.
    // Keep opaque/unknown key formats on the earlier exact-multiset rule.
    static bool TryStackKey(string key, out string identity, out int units)
    {
        identity = null; units = 0;
        if (string.IsNullOrEmpty(key)) return false;
        var parts = key.Split('|');
        int group, template, material, value;
        if (parts.Length < 7 ||
            !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out group) ||
            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out template) ||
            !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out material) ||
            !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out units) || units < 1 ||
            !int.TryParse(parts[parts.Length-1], NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return false;
        identity = parts[0] + "|" + parts[1] + "|" + parts[2] + "|" +
            string.Join("|", parts, 4, parts.Length - 4);
        return true;
    }
    // Complete a one-to-one plan before touching anything. First preserve
    // exact stack keys, including duplicates; then choose the smallest
    // unused sufficient stack of the identical confirmed item identity.
    // No new item identities/units, stack splits or merges are accepted.
    static bool TryStockPlan(string[] before, string[] after, bool allowReducedStack, out int[] match)
    {
        match = null;
        if (!ValidMerchantKeys(before) || !ValidMerchantKeys(after) || after.Length > before.Length) return false;
        var used = new bool[before.Length];
        var plan = new int[after.Length];
        for (int i = 0; i < after.Length; i++)
        {
            plan[i] = -1;
            for (int j = 0; j < before.Length; j++)
                if (!used[j] && string.Equals(before[j], after[i], StringComparison.Ordinal))
                { used[j] = true; plan[i] = j; break; }
        }
        for (int i = 0; i < after.Length; i++)
        {
            if (plan[i] >= 0) continue;
            string wanted; int wantedUnits;
            if (!allowReducedStack || !TryStackKey(after[i], out wanted, out wantedUnits)) return false;
            int best = -1, bestUnits = int.MaxValue;
            for (int j = 0; j < before.Length; j++)
            {
                if (used[j]) continue;
                string available; int availableUnits;
                if (TryStackKey(before[j], out available, out availableUnits) &&
                    string.Equals(wanted, available, StringComparison.Ordinal) &&
                    availableUnits >= wantedUnits && (best < 0 || availableUnits < bestUnits))
                { best = j; bestUnits = availableUnits; }
            }
            if (best < 0) return false;
            used[best] = true; plan[i] = best;
        }
        match = plan; return true;
    }
    static bool StockRemovalOnly(string[] before, string[] after)
    {
        int[] plan; return TryStockPlan(before, after, true, out plan);
    }
    static string MerchantItemKey(DaggerfallUnityItem item)
    {
        // This is a match to the runtime diagnostic format, not a copied
        // Warm Ashes function. The FULL signature is used, not item name or
        // template alone (e.g. distinct potions use the same template).
        return string.Format(CultureInfo.InvariantCulture, "{0}|{1}|{2}|{3}|{4}|{5}|{6}",
            (int)item.ItemGroup, item.TemplateIndex, item.nativeMaterialValue,
            item.stackCount, item.shortName, item.LongName, item.value);
    }
    static bool ReadInventoryKeys(ItemCollection items, out DaggerfallUnityItem[] entries, out string[] keys)
    {
        entries = null; keys = null;
        if (items == null || items.Count > 256) return false;
        try
        {
            entries = new DaggerfallUnityItem[items.Count]; keys = new string[entries.Length];
            for (int i = 0; i < entries.Length; i++)
            {
                var item = items.GetItem(i);
                if (item == null || item.stackCount < 1) return false;
                entries[i] = item; keys[i] = MerchantItemKey(item);
            }
            return ValidMerchantKeys(keys);
        }
        catch (Exception) { entries = null; keys = null; return false; }
    }
    // A cached inventory can be null before WA lazily initializes it.
    // Return true/deferred without mutating such a cache; actual trade
    // inventory is independently validated after opening.
    bool ReconcileActualInventory(WaShipMerchantGate gate, string[] authoritative, out bool deferred, out bool changed, out string[] actual)
    {
        deferred = false; changed = false; actual = null;
        if (gate == null || gate.Target == null || !ValidMerchantKeys(authoritative)) return false;
        if (gate.InventoryField == null) { deferred = true; return true; }
        try
        {
            var items = gate.InventoryField.GetValue(gate.Target) as ItemCollection;
            if (items == null) { deferred = true; return true; }
            DaggerfallUnityItem[] entries;
            if (!ReadInventoryKeys(items, out entries, out actual)) return false;
            // An empty collection with a nonempty stock can still be lazily
            // constructed by WA on activation. Never invent missing objects.
            if (entries.Length == 0 && authoritative.Length > 0) { deferred = true; return true; }
            if (IsSameStock(actual, authoritative)) return true;
            int[] match;
            if (!TryStockPlan(actual, authoritative, true, out match)) return false;
            var keep = new int[entries.Length];
            for (int i = 0; i < match.Length; i++)
            {
                int j = match[i];
                if (string.Equals(actual[j], authoritative[i], StringComparison.Ordinal)) keep[j] = entries[j].stackCount;
                else
                {
                    string identity; int units;
                    if (!TryStackKey(authoritative[i], out identity, out units) || units > entries[j].stackCount)
                        return false;
                    keep[j] = units;
                }
            }
            // Only after every authoritative item has a genuine local match,
            // remove stale extras and reduce stacks. Preserve the existing
            // ItemCollection object and the original surviving item objects.
            // No items are created, added, repriced or transferred.
            int before = items.Count, beforeUnits = items.GetNumItems();
            for (int j = entries.Length - 1; j >= 0; j--)
            {
                if (keep[j] == 0) items.RemoveItem(entries[j]);
                else if (keep[j] < entries[j].stackCount) entries[j].stackCount = keep[j];
            }
            DaggerfallUnityItem[] checkedEntries; string[] checkedKeys;
            if (!ReadInventoryKeys(items, out checkedEntries, out checkedKeys) || !IsSameStock(authoritative, checkedKeys))
            {
                actual = checkedKeys;
                return false; // fail closed; never recreate a sold item
            }
            changed = true; actual = checkedKeys;
            WarmAshesMultiplayerCompatibility.Trace(Tag + "[Merchant] reconciled actual npcItems ship=" + gate.Ship + " part=" + gate.Part +
                " entries " + before + " -> " + items.Count + " units " + beforeUnits + " -> " + items.GetNumItems());
            return true;
        }
        catch (Exception ex) { Debug.LogWarning(Tag + "[Merchant] npcItems reconciliation: " + ex.Message); return false; }
    }
    static bool ReadInitialMerchant(WaShipPart part, out bool nullList, out string[] keys)
    {
        nullList = false; keys = null;
        if (!MerchantTypeName(part.talkType) || string.IsNullOrEmpty(part.talkData)) return false;
        try
        {
            var data = JsonUtility.FromJson<WaTalkFields>(part.talkData);
            if (data == null || data.fields == null || data.fields.Length > 64) return false;
            foreach (var f in data.fields)
            {
                if (!string.Equals(f.name, "remainingItemKeys", StringComparison.OrdinalIgnoreCase)) continue;
                var saved = JsonUtility.FromJson<WaMerchantKeys>(f.value);
                if (saved == null) return false;
                nullList = saved.isNull || saved.keys == null;
                keys = nullList ? new string[0] : saved.keys;
                return ValidMerchantKeys(keys);
            }
        }
        catch (Exception) { }
        return false;
    }
    static MerchantStock FindMerchant(ServerShip ship, int key)
    {
        foreach (var m in ship.Merchants) if (m.Part.key == key) return m;
        return null;
    }
    static bool HasPart(WaShipPart[] parts, int key)
    { foreach (var p in parts) if (p.key == key) return true; return false; }
    void MergeMerchantDetails(ServerShip ship, WaShipPart[] parts)
    {
        foreach (var p in parts)
        {
            bool nullList; string[] keys;
            if (!ReadInitialMerchant(p, out nullList, out keys)) continue;
            var stock = FindMerchant(ship, p.key);
            if (stock == null)
            {
                // The native hull can be recreated. Keep the same stock if
                // exactly one vanished merchant matches its visual identity
                // and hull-local position. Never merge simultaneously live NPCs.
                MerchantStock match = null; bool ambiguous = false;
                foreach (var old in ship.Merchants)
                {
                    if (HasPart(parts, old.Part.key) || old.Part.archive != p.archive || old.Part.record != p.record ||
                        old.Part.sourceName != p.sourceName || old.Part.talkType != p.talkType ||
                        Vector3.Distance(old.Part.position, p.position) > .5f) continue;
                    if (match != null) { ambiguous = true; break; }
                    match = old;
                }
                if (!ambiguous) stock = match;
            }
            if (stock == null)
            {
                if (ship.Merchants.Count >= MaxParts) continue;
                stock = new MerchantStock { Part = p, NullList = nullList, Keys = keys,
                    Ready = !nullList && keys.Length > 0 };
                ship.Merchants.Add(stock);
                WarmAshesMultiplayerCompatibility.Trace(Tag + "[Merchant] registered ship=" + ship.Record.id + " part=" + p.key + " stock=" + keys.Length + " initialized=" + stock.Ready);
            }
            else
            {
                stock.Part = p;
                // Owner's initial snapshot is useful only before any player
                // has initialized stock. Later periodic details cannot reset
                // canonical inventory or override a session in progress.
                if (!stock.Ready && stock.Lease == null && !nullList && keys.Length > 0)
                { stock.Keys = keys; stock.NullList = false; stock.Ready = true; stock.Revision++; }
            }
        }
    }
    void InstallMerchantHandlers()
    {
        if (NetworkServer.active)
        {
            NetworkServer.ReplaceHandler<WaMerchantOpen>(ReceiveMerchantOpen);
            NetworkServer.ReplaceHandler<WaMerchantUpdate>(ReceiveMerchantUpdate);
            NetworkServer.ReplaceHandler<WaMerchantCancel>(ReceiveMerchantCancel);
        }
        if (NetworkClient.active)
        {
            NetworkClient.ReplaceHandler<WaMerchantGrant>(ReceiveMerchantGrant);
            NetworkClient.ReplaceHandler<WaMerchantNotice>(ReceiveMerchantNotice);
            NetworkClient.ReplaceHandler<WaMerchantState>(ReceiveMerchantState);
        }
    }
    static bool MerchantNearby(ServerShip ship, WaShipPart part, PositionMultiplayer player)
    {
        var offset = ship.Motion.offset + ship.Motion.rotation * Vector3.Scale(part.position, ship.Motion.scale);
        return Horizontal(ship.Record.worldX + (int)(offset.x * 40), ship.Record.worldZ + (int)(offset.z * 40), player.x, player.z) <= 8;
    }
    void ReceiveMerchantOpen(NetworkConnection conn, WaMerchantOpen m)
    {
        var player = Player(conn); ServerShip ship;
        string error = null;
        MerchantStock stock = null; WaShipPart target = default(WaShipPart);
        if (player == null || m.request == 0 || !WithinBudget(conn)) error = "The merchant is unavailable. Try again.";
        else if (!server.TryGetValue(m.ship, out ship) || ship.Motion.removed) error = "That ship is no longer available.";
        else
        {
            foreach (var p in ship.Parts)
                if (p.key == m.part && MerchantTypeName(p.talkType)) { target = p; stock = FindMerchant(ship, p.key); break; }
            if (stock == null) error = "The ship merchant is not ready yet. Try again.";
            else if (!MerchantNearby(ship, target, player)) error = "You are too far from the merchant.";
            else if (stock.Blocked) error = "This merchant has an unresolved stock change. See Player.log.";
            else if (merchantLeases.ContainsKey(conn) || stock.Lease != null) error = "This merchant is busy. Try again when the other player finishes trading.";
            else
            {
                var lease = new MerchantLease { Stock = stock, Ship = ship, Connection = conn, Player = conn.identity.netId,
                    Token = NextNonzero(ref nextMerchantToken), Request = m.request, Part = m.part };
                stock.Lease = lease; merchantLeases.Add(conn, lease);
                conn.Send(new WaMerchantGrant { ship = m.ship, part = m.part, request = m.request, token = lease.Token,
                    ready = stock.Ready, nullList = stock.NullList, revision = stock.Revision, keys = stock.Keys });
                WarmAshesMultiplayerCompatibility.Trace(Tag + "[Merchant] locked ship=" + m.ship + " part=" + m.part + " player=" + lease.Player + " stock=" + stock.Keys.Length);
                return;
            }
        }
        if (conn != null && conn.isReady) conn.Send(new WaMerchantGrant { ship = m.ship, part = m.part, request = m.request, error = error });
    }
    void ReceiveMerchantCancel(NetworkConnection conn, WaMerchantCancel m)
    {
        MerchantLease lease;
        if (merchantLeases.TryGetValue(conn, out lease) && lease.Request == m.request && lease.Ship.Record.id == m.ship && lease.Part == m.part)
        {
            // Cancel is only valid before the first stock message. A granted
            // abandoned client sends a regular finish with its token instead.
            if (lease.Sequence == 0) ReleaseMerchant(lease, "request cancelled");
        }
    }
    void ReceiveMerchantUpdate(NetworkConnection conn, WaMerchantUpdate m)
    {
        MerchantLease lease;
        if (!merchantLeases.TryGetValue(conn, out lease) || lease.Token != m.token || lease.Part != m.part ||
            lease.Ship.Record.id != m.ship || m.sequence == 0 || m.sequence <= lease.Sequence) return;
        lease.Sequence = m.sequence;
        var stock = lease.Stock;
        if (m.update && !lease.Faulted)
        {
            if (!ValidMerchantKeys(m.keys) || (stock.Ready && !StockRemovalOnly(stock.Keys, m.keys)))
            {
                lease.Faulted = true; stock.Blocked = true;
                Debug.LogWarning(Tag + "[Merchant] rejected stock addition/reset or invalid payload ship=" + m.ship + " part=" + m.part);
                conn.Send(new WaMerchantNotice { ship = m.ship, part = m.part, token = m.token, error = "Merchant stock changed unexpectedly. The trade was closed; reopen the merchant." });
            }
            else
            {
                int before = stock.Keys.Length;
                bool modified = !stock.Ready || !SameKeys(stock.Keys, m.keys);
                stock.Ready = true; stock.NullList = false; stock.Keys = m.keys;
                if (modified)
                {
                    stock.Revision++;
                    Broadcast(lease.Ship, new WaMerchantState { ship = m.ship, part = stock.Part.key, revision = stock.Revision, keys = stock.Keys });
                    WarmAshesMultiplayerCompatibility.Trace(Tag + "[Merchant] stock committed ship=" + m.ship + " part=" + m.part + " player=" + lease.Player + " " + before + " -> " + stock.Keys.Length + " rev=" + stock.Revision);
                }
            }
        }
        if (m.finish)
        {
            // If a confirmed purchase could not be reconciled to the WA list,
            // do not let the next customer buy possibly already sold goods.
            if (m.fault) { stock.Blocked = true; lease.Faulted = true; Debug.LogWarning(Tag + "[Merchant] blocked unresolved purchase ship=" + m.ship + " part=" + m.part); }
            ReleaseMerchant(lease, lease.Faulted ? "faulted trade closed" : "trade closed");
        }
    }
    void ReleaseMerchant(MerchantLease lease, string reason)
    {
        if (lease.Stock.Lease == lease) lease.Stock.Lease = null;
        merchantLeases.Remove(lease.Connection);
        WarmAshesMultiplayerCompatibility.Trace(Tag + "[Merchant] unlocked ship=" + lease.Ship.Record.id + " part=" + lease.Part + " player=" + lease.Player + " (" + reason + ")");
    }
    void TickMerchantServer()
    {
        if (!NetworkServer.active || merchantLeases.Count == 0 || Time.unscaledTime < merchantCheckAt) return;
        merchantCheckAt = Time.unscaledTime + .5f;
        merchantExpired.Clear();
        foreach (var l in merchantLeases.Values)
        {
            // A paused or long-running negotiation remains locked. A genuine
            // disconnected connection can no longer buy, so release it. Do not
            // expire an active window based on an arbitrary trade timeout.
            if (!ReferenceEquals(Connection(l.Player), l.Connection) || !l.Connection.isAuthenticated || !l.Connection.isReady)
                merchantExpired.Add(l);
        }
        foreach (var l in merchantExpired) ReleaseMerchant(l, "connection gone");
        merchantExpired.Clear();
    }

    // Client side. Both the original and the replica use a click-only collider
    // adapter. PlayerActivate calls the first IPlayerActivable on the actual
    // hit object; disabling a MonoBehaviour is NOT sufficient to intercept it.
    WaShipMerchantGate AttachMerchantGate(uint ship, int part, GameObject go)
    {
        if (go == null) return null;
        Component target = null; FieldInfo field = null;
        foreach (var c in go.GetComponents<Component>())
            if (c != null && MerchantType(c.GetType())) { target = c; field = MerchantStockField(c.GetType()); break; }
        if (target == null) return null;
        var gate = go.GetComponent<WaShipMerchantGate>();
        if (gate != null && (gate.Ship != ship || gate.Part != part)) return gate;
        if (gate == null)
        {
            gate = go.AddComponent<WaShipMerchantGate>();
            gate.Ship = ship; gate.Part = part; gate.Target = target; gate.StockField = field;
            gate.InventoryField = MerchantInventoryField(target.GetType());
            merchantGates.Add(gate);
            WarmAshesMultiplayerCompatibility.Trace(Tag + "[Merchant] activation adapter ship=" + ship + " part=" + part + " type=" + target.GetType().FullName +
                " field=" + (field != null ? field.Name : "missing") + ", actual inventory=" + (gate.InventoryField != null ? gate.InventoryField.Name : "unavailable"));
        }
        gate.RepairColliders();
        return gate;
    }
    public static void ActivateMerchant(WaShipMerchantGate gate, Collider original, RaycastHit hit)
    {
        if (instance == null || gate == null || original == null) return;
        instance.RequestMerchant(gate, original, hit);
    }
    static IUserInterfaceManager MerchantUI() { return DaggerfallUI.UIManager; }
    void MerchantText(string text)
    {
        if (GameManager.HasInstance && !string.IsNullOrEmpty(text)) DaggerfallUI.SetMidScreenText(text);
    }
    void RequestMerchant(WaShipMerchantGate gate, Collider original, RaycastHit hit)
    {
        if (!Connected || !Outside || hit.distance > 5f || !HullReady(gate.Ship) || Time.unscaledTime < nextMerchantClick) return;
        if (gate.StockField == null || gate.Target == null)
        { MerchantText("This Warm Ashes merchant version is not supported. See Player.log."); return; }
        if (merchantPending != null || merchantSession != null) { MerchantText("A ship merchant interaction is already in progress."); return; }
        var ui = MerchantUI();
        if (ui == null || !(ui.TopWindow is DaggerfallHUD)) return;
        nextMerchantClick = Time.unscaledTime + .3f;
        var pending = new MerchantPending { Gate = gate, Original = original, Hit = hit, Ship = gate.Ship, Part = gate.Part,
            Request = NextNonzero(ref nextMerchantRequest), At = Time.unscaledTime, Connection = NetworkClient.connection };
        merchantPending = pending;
        NetworkClient.Send(new WaMerchantOpen { ship = pending.Ship, part = pending.Part, request = pending.Request });
    }
    void ReceiveMerchantGrant(WaMerchantGrant m)
    {
        var pending = merchantPending;
        if (pending == null || pending.Request != m.request || pending.Ship != m.ship || pending.Part != m.part)
        {
            // Late grant for a request the local player already abandoned.
            if (Connected && m.token != 0) NetworkClient.Send(new WaMerchantUpdate { ship = m.ship, part = m.part, token = m.token, sequence = 1, finish = true });
            return;
        }
        merchantPending = null;
        if (m.token == 0 || !string.IsNullOrEmpty(m.error)) { MerchantText(m.error); return; }
        var gate = pending.Gate; var ui = MerchantUI();
        if (!Connected || !ReferenceEquals(pending.Connection, NetworkClient.connection) || !Outside ||
            gate == null || !gate.gameObject.activeInHierarchy || pending.Original == null || gate.Target == null ||
            !HullReady(m.ship) || ui == null || !(ui.TopWindow is DaggerfallHUD) || !ValidMerchantKeys(m.keys) ||
            Vector3.Distance(GameManager.Instance.PlayerObject.transform.position, gate.transform.position) > 8f)
        {
            if (Connected) NetworkClient.Send(new WaMerchantUpdate { ship = m.ship, part = m.part, token = m.token, sequence = 1, finish = true });
            return;
        }
        var session = new MerchantLocalSession { Gate = gate, Connection = NetworkClient.connection, Ship = m.ship,
            Part = m.part, Token = m.token, Ready = m.ready, NullList = m.nullList,
            Last = m.keys, Baseline = ui.TopWindow, Manager = ui, Activating = true };
        merchantSession = session;
        session.WindowHook = (sender, args) => MerchantWindowChanged(session);
        ui.OnWindowChange += session.WindowHook;
        try
        {
            if (!gate.WriteKeys(m.nullList, m.keys)) throw new InvalidOperationException("could not restore authoritative merchant stock");
            bool writtenNull; string[] writtenKeys;
            if (!gate.ReadKeys(m.keys, out writtenNull, out writtenKeys) ||
                writtenNull != m.nullList || !SameKeys(m.keys, writtenKeys))
                throw new InvalidOperationException("authoritative merchant stock did not survive the initial write");
            if (m.ready)
            {
                // Correct the actual cached inventory before WA opens its
                // greeting. If it has not been generated yet, retry only at
                // the known pre-trade boundary; never invent missing items.
                bool deferred, changed; string[] actual;
                if (!ReconcileActualInventory(gate, m.keys, out deferred, out changed, out actual))
                    WarmAshesMultiplayerCompatibility.Trace(Tag + "[Merchant] grant actual inventory not yet reconcilable; checking the settled greeting. expected=" +
                        MerchantKeySample(m.keys) + " actual=" + MerchantKeySample(actual));
            }
            gate.Revision = Math.Max(gate.Revision, m.revision);
            WarmAshesMultiplayerCompatibility.Trace(Tag + "[Merchant] grant ship=" + m.ship + " part=" + m.part + " keys=" + m.keys.Length + " ready=" + m.ready + " rev=" + m.revision);
            if (!gate.InvokeOriginal(pending.Original, pending.Hit)) throw new InvalidOperationException("original merchant activation could not be invoked");
        }
        catch (Exception ex)
        {
            Debug.LogWarning(Tag + "[Merchant] activation failed: " + ex.Message);
            MerchantText("Could not open this ship merchant. See Player.log.");
            EndMerchant(session, true, false); return;
        }
        finally { session.Activating = false; }
        MerchantWindowChanged(session);
    }
    void ReceiveMerchantState(WaMerchantState m)
    {
        if (!Connected || !ValidMerchantKeys(m.keys)) return;
        foreach (var gate in merchantGates)
        {
            if (gate == null || gate.Ship != m.ship || gate.Part != m.part || gate.Target == null ||
                m.revision <= gate.Revision) continue;
            // Never replace a live basket/session's backing stock on receipt.
            if (merchantSession != null && merchantSession.Gate == gate) { gate.Revision = m.revision; continue; }
            if (merchantPending != null && merchantPending.Gate == gate) continue;
            // This merchant is idle on this peer. Remove stale actual
            // cached items when their FULL signature can be verified; if the
            // cache is not present/matched, defer to the next granted trade.
            bool deferred, changed; string[] actual;
            ReconcileActualInventory(gate, m.keys, out deferred, out changed, out actual);
            if (gate.WriteKeys(false, m.keys)) gate.Revision = m.revision;
        }
    }
    void ReceiveMerchantNotice(WaMerchantNotice m)
    {
        var s = merchantSession;
        if (s == null || s.Token != m.token || s.Ship != m.ship || s.Part != m.part) return;
        MerchantText(m.error); EndMerchant(s, true, false);
    }
    void ObserveMerchantTrade(MerchantLocalSession s)
    {
        if (s.Manager == null) return;
        var top = s.Manager.TopWindow;
        if (top != null && !(top is DaggerfallHUD) && !ReferenceEquals(top, s.Baseline))
        {
            // Only the first native greeting is a known no-basket boundary.
            // Never reassert keys from an unfamiliar later/custom purchase UI.
            if (!s.SeenWindow && !s.SawTrade && top is DaggerfallMessageBox)
                s.PreludeWindow = top;
            if (top != s.PreludeWindow) s.OtherWindowSeen = true;
            s.SeenWindow = true;
            var type = top.GetType();
            // Track only WA/trade/dialog windows, or the window directly
            // pushed by our original activation. Never pop unrelated menus.
            if (s.Activating || top is DaggerfallTradeWindow || top is DaggerfallMessageBox ||
                (type.Namespace != null && type.Namespace.StartsWith("WarmAshes", StringComparison.Ordinal)) ||
                type.Name.Replace("_", "").StartsWith("WA", StringComparison.Ordinal)) s.OwnedWindows.Add(top);
        }
        var trade = top as DaggerfallTradeWindow;
        if (trade != null && trade != s.Trade)
        {
            if (s.Trade != null && s.TradeHook != null) s.Trade.OnTrade -= s.TradeHook;
            s.Trade = trade; s.SawTrade = true; s.Reordered = false; s.TradeValidated = false;
            s.TradeHook = (mode, count, value) =>
            {
                if (merchantSession != s || s.Closing) return;
                if (mode == DaggerfallTradeWindow.WindowModes.Buy && count > 0)
                {
                    s.TradeConfirmed = true; s.AwaitingRemoval = true;
                    // A confirmation must never precede validation of the real
                    // trade stock. At this point DFU has already deducted gold,
                    // so block the unresolved ledger rather than risk a second buy.
                    if (!s.TradeValidated)
                    {
                        s.Abort = true;
                        Debug.LogWarning(Tag + "[Merchant] buy confirmation reached an unvalidated stock window");
                        return;
                    }
                }
                WarmAshesMultiplayerCompatibility.Trace(Tag + "[Merchant] OnTrade mode=" + mode + " count=" + count + " value=" + value);
                try { CaptureMerchantStock(s, false); }
                catch (Exception ex) { s.Abort = true; Debug.LogWarning(Tag + "[Merchant] purchase observer: " + ex.Message); }
            };
            trade.OnTrade += s.TradeHook;
            WarmAshesMultiplayerCompatibility.Trace(Tag + "[Merchant] trade window=" + trade.GetType().FullName + " items=" + (trade.MerchantItems != null ? trade.MerchantItems.Count : -1));
        }
        else if (top != null && !(top is DaggerfallHUD) && diagnostics.Add("MerchantUI:" + top.GetType().FullName))
            WarmAshesMultiplayerCompatibility.Trace(Tag + "[Merchant] active UI=" + top.GetType().FullName);
    }
    void MerchantWindowChanged(MerchantLocalSession s)
    {
        if (merchantSession != s || s.Closing) return;
        try
        {
            ObserveMerchantTrade(s);
            // WA can finish constructing its stock immediately after pushing
            // the trade window. Validate the settled window on the next early
            // Update, before new player input, rather than judging it mid-push.
            if (!s.Activating && (s.Trade == null || s.TradeValidated)) CaptureMerchantStock(s, false);
        }
        catch (Exception ex) { s.Abort = true; Debug.LogWarning(Tag + "[Merchant] window observer: " + ex.Message); }
        // OnWindowChange is fired after OnPop, including WA's stock callback.
        if (s.Manager.TopWindow is DaggerfallHUD) { if (s.HudSince < 0f) s.HudSince = Time.unscaledTime; }
        else s.HudSince = -1f;
    }
    static bool IsSameStock(string[] expected, string[] actual)
    {
        if (expected == null || actual == null || expected.Length != actual.Length) return false;
        if (SameKeys(expected, actual)) return true;
        int[] match; return TryStockPlan(expected, actual, false, out match);
    }
    static string MerchantKeySample(IList<string> keys)
    {
        if (keys == null) return "<unreadable>";
        var text = new StringBuilder();
        for (int i = 0; i < keys.Count && i < 12; i++)
        {
            if (i > 0) text.Append(", ");
            string key = keys[i] ?? "<null>";
            // These are in-game stock identifiers, not full mod/save data.
            key = key.Replace("\r", " ").Replace("\n", " ");
            text.Append(key.Length > 120 ? key.Substring(0, 120) + "..." : key);
        }
        if (keys.Count > 12) text.Append(", ...");
        return "[" + text + "]";
    }
    static string MerchantItemSample(ItemCollection items)
    {
        if (items == null) return "<none>";
        var text = new StringBuilder();
        text.Append("count=").Append(items.Count).Append(" units=").Append(items.GetNumItems()).Append(" [");
        for (int i = 0; i < items.Count && i < 12; i++)
        {
            var item = items.GetItem(i);
            if (i > 0) text.Append(", ");
            if (item == null) { text.Append("<null>"); continue; }
            text.Append((int)item.ItemGroup).Append('/').Append(item.TemplateIndex).Append('/')
                .Append(item.nativeMaterialValue).Append(" x").Append(item.stackCount);
        }
        if (items.Count > 12) text.Append(", ...");
        return text.Append(']').ToString();
    }
    void MerchantStockDiagnostic(MerchantLocalSession s, string reason, string[] actual, bool nullList)
    {
        Debug.LogWarning(Tag + "[Merchant] " + reason + " ship=" + s.Ship + " part=" + s.Part +
            " expected=" + MerchantKeySample(s.Last) + " actualNull=" + nullList +
            " actual=" + MerchantKeySample(actual) + " UI=" + MerchantItemSample(s.Trade != null ? s.Trade.MerchantItems : null));
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        // Inspect only the installed component's stock-like fields (never
        // invoke unknown mod methods or inspect its source). A separate cached
        // collection would explain a valid key list but too many UI items.
        if (s.Gate == null || s.Gate.Target == null) return;
        try
        {
            int fields = 0;
            for (Type t = s.Gate.Target.GetType(); t != null && fields < 8; t = t.BaseType)
                foreach (var f in t.GetFields(ReflectInstance | BindingFlags.DeclaredOnly))
                {
                    if (f.IsStatic || (f.FieldType != typeof(ItemCollection) && f.FieldType != typeof(List<string>))) continue;
                    if (++fields > 8) break;
                    var value = f.GetValue(s.Gate.Target);
                    var keys = value as List<string>;
                    WarmAshesMultiplayerCompatibility.Trace(Tag + "[Merchant] cached stock field " + t.Name + "." + f.Name + " " +
                        (value is ItemCollection ? MerchantItemSample(value as ItemCollection) :
                         keys != null ? "keys=" + keys.Count + " " + MerchantKeySample(keys) : "<null>"));
                }
        }
        catch (Exception ex) { Debug.LogWarning(Tag + "[Merchant] stock-field diagnostic: " + ex.Message); }
#endif
    }
    bool RestorePreludeStock(MerchantLocalSession s, bool read, bool nullList, string[] keys)
    {
        // At the first native greeting only, before a basket/purchase exists,
        // reconcile npcItems itself. TEST2 showed WA rebuilds keys from this
        // separate collection; changing the list alone cannot persist.
        if (!read || nullList || !StockRemovalOnly(keys, s.Last))
        {
            MerchantStockDiagnostic(s, "unexpected pre-trade stock (not a verified stale superset)", keys, nullList);
            s.InvalidStock = true; s.Abort = true; return true;
        }
        bool deferred, changed; string[] actual;
        if (!ReconcileActualInventory(s.Gate, s.Last, out deferred, out changed, out actual))
        {
            MerchantStockDiagnostic(s, "actual npcItems lacks authoritative item(s)", actual, false);
            s.InvalidStock = true; s.Abort = true; return true;
        }
        if (!changed && IsSameStock(s.Last, keys)) return true;
        if (++s.PreludeRestores > 4 || s.Gate == null || !s.Gate.WriteKeys(false, s.Last))
        {
            MerchantStockDiagnostic(s, "cannot restore authoritative pre-trade stock", keys, nullList);
            s.InvalidStock = true; s.Abort = true; return true;
        }
        WarmAshesMultiplayerCompatibility.Trace(Tag + "[Merchant] restored WA greeting stock " + keys.Length +
            " -> " + s.Last.Length + " before opening trade; actual cache changed=" + changed +
            " deferred=" + deferred + " attempt=" + s.PreludeRestores);
        bool repairedNull; string[] repaired;
        if (!s.Gate.ReadKeys(s.Last, out repairedNull, out repaired) || repairedNull ||
            !IsSameStock(s.Last, repaired))
        {
            MerchantStockDiagnostic(s, "pre-trade restoration did not persist", repaired, repairedNull);
            s.InvalidStock = true; s.Abort = true;
        }
        return true;
    }
    bool ValidateMerchantTrade(MerchantLocalSession s)
    {
        // Validate the actual DFU collection against the FULL key multiset,
        // not merely its count or the field we wrote. Never correct a live
        // trade basket; if WA ignored the pre-trade repair, close safely.
        bool nullList = true; string[] keys = null;
        bool read = s.Gate != null && s.Gate.ReadKeys(s.Last, out nullList, out keys);
        var items = s.Trade != null ? s.Trade.MerchantItems : null;
        DaggerfallUnityItem[] uiEntries; string[] uiKeys;
        bool uiRead = ReadInventoryKeys(items, out uiEntries, out uiKeys);
        bool valid = read && !nullList && uiRead && IsSameStock(keys, uiKeys) &&
            (!s.Ready || IsSameStock(s.Last, keys));
        if (!valid)
        {
            MerchantStockDiagnostic(s, "actual merchant trade stock failed validation", keys, nullList);
            Debug.LogWarning(Tag + "[Merchant] trade collection full keys=" + MerchantKeySample(uiKeys));
            s.InvalidStock = true; s.Abort = true; return false;
        }
        s.TradeValidated = true;
        WarmAshesMultiplayerCompatibility.Trace(Tag + "[Merchant] validated actual trade stock ship=" + s.Ship + " part=" + s.Part +
            " keys=" + keys.Length + " collection=" + items.Count + " restores=" + s.PreludeRestores);
        return true;
    }
    void CaptureMerchantStock(MerchantLocalSession s, bool finish)
    {
        if (!Connected || !ReferenceEquals(s.Connection, NetworkClient.connection)) return;
        bool nullList = true; string[] keys = null;
        bool read = s.Gate != null && s.Gate.ReadKeys(s.Last, out nullList, out keys);
        if (!finish && !s.Closing && !s.Activating && s.Ready && !s.SawTrade &&
            !s.TradeConfirmed && !s.AwaitingRemoval && s.Manager != null &&
            !s.OtherWindowSeen &&
            (s.Manager.TopWindow == s.PreludeWindow || s.Manager.TopWindow is DaggerfallHUD))
        {
            if (RestorePreludeStock(s, read, nullList, keys)) return;
        }
        if (!finish && s.SawTrade && !s.TradeValidated) return; // validate the settled UI first
        if ((!read || (nullList && s.Ready)) && !s.Closing)
        {
            s.InvalidStock = true; s.Abort = true;
            Debug.LogWarning(Tag + "[Merchant] reflected stock unavailable/reset during active session");
            return;
        }
        bool update = false;
        if (read && !nullList)
        {
            if (!s.Ready)
            {
                // WA may initialize lazily on opening its menu. An empty
                // initial list is finalized only when leaving the session.
                update = keys.Length > 0 || finish;
            }
            else if (!SameKeys(s.Last, keys))
            {
                if (!StockRemovalOnly(s.Last, keys))
                {
                    Debug.LogWarning(Tag + "[Merchant] local stock reset/addition detected " + s.Last.Length + " -> " + keys.Length);
                    // A mod that repopulates a sold-out list must not allow
                    // purchasing that freshly created stock. Fail closed.
                    if (!s.Closing)
                    {
                        // This may run inside the actual OnTrade or window
                        // callback. Defer closing until the next Update.
                        s.InvalidStock = true; s.Abort = true; return;
                    }
                }
                else
                {
                    // The stock list is separate from the vanilla basket.
                    // Prefer the confirmed purchase event; for closed-source
                    // custom UIs sample changes and at final window close.
                    update = s.TradeConfirmed || !s.SawTrade || finish;
                }
            }
        }
        if (update && s.AwaitingRemoval && s.Last != null && !IsSameStock(s.Last, keys) && StockRemovalOnly(s.Last, keys))
        { s.AwaitingRemoval = false; s.TradeConfirmed = false; }
        bool fault = finish && s.AwaitingRemoval;
        if (fault) Debug.LogWarning(Tag + "[Merchant] confirmed purchase did not remove a reflected stock key. Blocking this merchant rather than duplicating goods.");
        if (update || finish)
        {
            NetworkClient.Send(new WaMerchantUpdate { ship = s.Ship, part = s.Part, token = s.Token, sequence = NextNonzero(ref s.Sequence),
                update = update, keys = update ? keys : null, finish = finish, fault = fault });
            if (update)
            {
                WarmAshesMultiplayerCompatibility.Trace(Tag + "[Merchant] local stock " + (s.Last != null ? s.Last.Length : 0) + " -> " + keys.Length + " finish=" + finish);
                s.Last = keys; s.Ready = true; s.NullList = false;
            }
        }
    }
    void EndMerchant(MerchantLocalSession s, bool close, bool commit)
    {
        if (merchantSession != s || s.Closing) return;
        s.Closing = true;
        try
        {
            if (s.Trade != null && s.TradeHook != null) s.Trade.OnTrade -= s.TradeHook;
            if (s.Manager != null && s.WindowHook != null) s.Manager.OnWindowChange -= s.WindowHook;
            if (close && s.Manager != null && s.SeenWindow)
            {
                // Only known windows opened on top of the original HUD by
                // this activation. Never pop unrelated loading/quest menus.
                for (int i = 0; i < 8; ++i)
                {
                    var top = s.Manager.TopWindow;
                    if (top == null || top is DaggerfallHUD || ReferenceEquals(top, s.Baseline) || !s.OwnedWindows.Contains(top)) break;
                    s.Manager.PopWindow();
                    if (ReferenceEquals(top, s.Manager.TopWindow)) break;
                }
            }
        }
        catch (Exception ex) { Debug.LogWarning(Tag + "[Merchant] UI close: " + ex.Message); }
        finally
        {
            try
            {
                if (commit) CaptureMerchantStock(s, true);
                else if (Connected && ReferenceEquals(s.Connection, NetworkClient.connection))
                    NetworkClient.Send(new WaMerchantUpdate { ship = s.Ship, part = s.Part, token = s.Token,
                        sequence = NextNonzero(ref s.Sequence), finish = true, fault = s.AwaitingRemoval });
            }
            catch (Exception ex) { Debug.LogWarning(Tag + "[Merchant] final stock/release: " + ex.Message); }
            finally
            {
                if (s.Gate != null && s.Last != null) s.Gate.WriteKeys(s.NullList, s.Last);
                merchantSession = null;
            }
        }
    }
    void TickMerchantClient()
    {
        if (merchantPending != null)
        {
            var p = merchantPending;
            if (!Connected || !ReferenceEquals(p.Connection, NetworkClient.connection) || !Outside || p.Gate == null ||
                Time.unscaledTime - p.At > 8f)
            {
                if (Connected && ReferenceEquals(p.Connection, NetworkClient.connection))
                    NetworkClient.Send(new WaMerchantCancel { ship = p.Ship, part = p.Part, request = p.Request });
                merchantPending = null;
            }
        }
        var s = merchantSession;
        if (s == null || s.Activating || s.Closing) return;
        if (!Connected || !ReferenceEquals(s.Connection, NetworkClient.connection)) { EndMerchant(s, true, false); return; }
        if (!Outside || s.Gate == null || s.Gate.Target == null || !HullReady(s.Ship))
        { EndMerchant(s, Outside, true); return; }
        if (s.Abort) { MerchantText("Merchant stock changed unexpectedly. See Player.log."); EndMerchant(s, true, false); return; }
        ObserveMerchantTrade(s);
        if (s.Trade != null && !s.TradeValidated)
        {
            // A window closed immediately without buying need not be
            // validated or treated as a sale. Do not commit any stale keys.
            if (s.Manager.TopWindow is DaggerfallHUD && !s.TradeConfirmed && !s.AwaitingRemoval)
            { EndMerchant(s, false, false); return; }
            if (!ValidateMerchantTrade(s))
            {
                MerchantText("Merchant stock changed unexpectedly. See Player.log.");
                EndMerchant(s, true, false); return;
            }
        }
        // WA may subscribe after pushing the window. Re-append once, so our
        // observer normally runs after the actual WA purchase handler.
        if (s.Trade != null && !s.Reordered && s.TradeHook != null)
        { s.Trade.OnTrade -= s.TradeHook; s.Trade.OnTrade += s.TradeHook; s.Reordered = true; }
        if (Time.unscaledTime >= s.NextPoll)
        { s.NextPoll = Time.unscaledTime + .1f; CaptureMerchantStock(s, false); }
        if (merchantSession != s || s.Abort) return;
        if (s.Manager.TopWindow is DaggerfallHUD)
        {
            if (s.HudSince < 0f) s.HudSince = Time.unscaledTime;
            // Give the original callback one short UI transition to replace
            // its window. This is not a timeout on an active trade.
            if (Time.unscaledTime - s.HudSince > .25f) EndMerchant(s, false, true);
        }
        else s.HudSince = -1f;
    }
    void ClearMerchants()
    {
        if (merchantSession != null) EndMerchant(merchantSession, true, false);
        if (merchantPending != null && Connected && ReferenceEquals(merchantPending.Connection, NetworkClient.connection))
            NetworkClient.Send(new WaMerchantCancel { ship = merchantPending.Ship, part = merchantPending.Part, request = merchantPending.Request });
        merchantPending = null;
        foreach (var gate in merchantGates) if (gate != null) gate.RestoreAndRemove();
        merchantGates.Clear(); deadMerchantGates.Clear(); merchantLeases.Clear(); merchantExpired.Clear();
        nextMerchantClick = merchantCheckAt = 0f;
    }
    void PruneMerchantGates()
    {
        deadMerchantGates.Clear();
        foreach (var g in merchantGates) if (g == null) deadMerchantGates.Add(g);
        foreach (var g in deadMerchantGates) merchantGates.Remove(g);
        deadMerchantGates.Clear();
    }

    void ClearInteractions()
    {
        questShipLinks.Clear();
        interactionRoutes.Clear(); ownerInteraction = new WaShipInteract(); ownerPrompt = null;
        if (remotePrompt != null) remotePrompt.CloseWindow(); remotePrompt = null; remoteToken = 0;
    }

}

// Local markers, not network prefabs or saved data.
public sealed class WaShipReplica : MonoBehaviour { }

/// <summary>Keep native sibling loot alive for stock initialization, but invisible
/// and non-interactive until both its hull and shared inventory are ready.</summary>
public sealed class WaShipLootGate : MonoBehaviour
{
    public uint ShipId;
    static readonly HashSet<WaShipLootGate> all = new HashSet<WaShipLootGate>();
    DaggerfallLoot loot;
    float nextWarning;
    readonly List<Renderer> hidden = new List<Renderer>();
    readonly List<Collider> blocked = new List<Collider>();
    void Awake()
    {
        loot = GetComponent<DaggerfallLoot>();
        nextWarning = Time.unscaledTime + 15f;
        all.Add(this);
    }
    void LateUpdate()
    {
        if (!NetworkClient.active || !WorldContainerPolicy.Enabled) { Restore(); return; }
        if (WarmAshesMultiplayerCompatibility.HullReady(ShipId) && WorldContainerSync.IsBound(loot))
        { Restore(); return; }
        if (Time.unscaledTime >= nextWarning)
        {
            nextWarning = Time.unscaledTime + 60f;
            Debug.LogWarning("[WAShipMP v3.14-merchant3] Treasure waiting: " + name + " shipId=" + ShipId +
                " hullReady=" + WarmAshesMultiplayerCompatibility.HullReady(ShipId) +
                " inventoryBound=" + WorldContainerSync.IsBound(loot));
        }
        foreach (Renderer r in GetComponentsInChildren<Renderer>(true))
            if (r.enabled) { if (!hidden.Contains(r)) hidden.Add(r); r.enabled = false; }
        foreach (Collider c in GetComponentsInChildren<Collider>(true))
            if (c.enabled) { if (!blocked.Contains(c)) blocked.Add(c); c.enabled = false; }
    }
    void Restore()
    {
        foreach (var r in hidden) if (r != null) r.enabled = true;
        foreach (var c in blocked) if (c != null) c.enabled = true;
        hidden.Clear(); blocked.Clear();
    }
    public static void ReleaseAll()
    {
        foreach (var gate in new List<WaShipLootGate>(all))
            if (gate != null) { gate.Restore(); Destroy(gate); }
        all.Clear();
    }
    void OnDestroy() { Restore(); all.Remove(this); }
}

public struct WaShipAreaClaim : NetworkMessage { }
// Additive messages only. The existing hull/loot/merchant wire structures
// retain their layouts; rebuild peers and dedicated server together.
public struct WaShipSourceReload : NetworkMessage { public uint serial; public int worldX, worldZ; }
public struct WaShipReloadAck : NetworkMessage { public uint serial; public int worldX, worldZ, retired; }
public struct WaShipRejected : NetworkMessage { public int token; }
public struct WaShipMotion : NetworkMessage
{
    public uint id, revision;
    public Vector3 offset, scale;
    public Quaternion rotation;
    public bool removed;
}
public struct WaShipPart
{
    public int key, archive, record;
    public uint model;
    public bool billboard, faceY, interactive;
    public string talkType, talkData, sourceName;
    public Vector3 position, scale;
    public Quaternion rotation;
}
public struct WaShipDetails : NetworkMessage
{
    public uint id, revision;
    public WaShipPart[] parts;
}

[Serializable] public sealed class WaTalkField { public string name, value; }
[Serializable] public sealed class WaTalkFields { public WaTalkField[] fields; }
public struct WaShipInteract : NetworkMessage { public uint ship, token; public int part; }
public struct WaShipPrompt : NetworkMessage { public uint token, step; public bool advance; public string text; public int[] buttons; }
public struct WaShipAnswer : NetworkMessage { public uint token, step; public int button; }
public sealed class WaShipNpcActivation : MonoBehaviour, IPlayerActivable
{
    public uint Ship;
    public int Part;
    public void Activate(RaycastHit hit) { WarmAshesMultiplayerCompatibility.ActivateReplica(Ship, Part, hit.distance); }
}

// Local activation adapter only; never asks the encounter owner to move a player.
public sealed class WaShipBoardingActivation : MonoBehaviour, IPlayerActivable
{
    public uint Ship;
    public IPlayerActivable Target;
    float nextClick;
    public void Activate(RaycastHit hit)
    {
        if (hit.distance > 100f || Time.unscaledTime < nextClick) return;
        nextClick = Time.unscaledTime + .5f;
        WarmAshesMultiplayerCompatibility.Trace("[WAShipMP v3.14-merchant3] Boarding click ship=" + Ship + " hitObject=" + name + " distance=" + hit.distance + " target=" + (Target == null ? "missing" : Target.GetType().FullName));
        var component = Target as Component;
        if (component == null) return;
        var before = DaggerfallUI.UIManager.TopWindow;
        try
        {
            Target.Activate(hit);
            WarmAshesMultiplayerCompatibility.Trace("[WAShipMP v3.14-merchant3] Boarding returned ship=" + Ship + " windowChanged=" + !ReferenceEquals(before, DaggerfallUI.UIManager.TopWindow));
        }
        catch (Exception ex) { Debug.LogWarning("[WAShipMP v3.14-merchant3] Boarding failed ship=" + Ship + " " + ex); }
    }
}

[Serializable] public sealed class WaMerchantKeys { public bool isNull; public string[] keys; }
// Merchant-only messages; the existing ship and loot wire structs remain unchanged.
public struct WaMerchantOpen : NetworkMessage { public uint ship, request; public int part; }
public struct WaMerchantCancel : NetworkMessage { public uint ship, request; public int part; }
public struct WaMerchantGrant : NetworkMessage
{
    public uint ship, request, token, revision; public int part;
    public bool ready, nullList; public string[] keys; public string error;
}
public struct WaMerchantUpdate : NetworkMessage
{
    public uint ship, token, sequence; public int part;
    public bool update, finish, fault; public string[] keys;
}
public struct WaMerchantState : NetworkMessage { public uint ship, revision; public int part; public string[] keys; }
public struct WaMerchantNotice : NetworkMessage { public uint ship, token; public int part; public string error; }

// A child with ONLY our IPlayerActivable. This prevents PlayerActivate's
// GetComponent<IPlayerActivable>() from calling the original component before
// the server grants the session. Native code remains in place and is invoked
// normally after the stock has been set. No source or Harmony dependency.
public sealed class WaShipMerchantClick : MonoBehaviour, IPlayerActivable
{
    internal WaShipMerchantGate Gate;
    internal Collider Original;
    public void Activate(RaycastHit hit)
    { WarmAshesMultiplayerCompatibility.ActivateMerchant(Gate, Original, hit); }
}
public sealed class WaShipMerchantGate : MonoBehaviour
{
    internal uint Ship, Revision;
    internal int Part;
    internal Component Target;
    internal FieldInfo StockField, InventoryField;
    sealed class ClickLink { public Collider Original, Proxy; public GameObject Object; }
    readonly List<ClickLink> links = new List<ClickLink>();
    bool invoking, removing, warned;
    internal bool ReadKeys(string[] previous, out bool nullList, out string[] keys)
    {
        nullList = false; keys = null;
        if (Target == null || StockField == null) return false;
        try
        {
            var list = StockField.GetValue(Target) as List<string>;
            nullList = list == null;
            if (list != null && list.Count > 256) return false;
            if (list == null) keys = previous != null && previous.Length == 0 ? previous : new string[0];
            else
            {
                bool same = previous != null && previous.Length == list.Count;
                if (same) for (int i = 0; i < list.Count; i++) if (!string.Equals(previous[i], list[i], StringComparison.Ordinal)) { same = false; break; }
                keys = same ? previous : list.ToArray();
            }
            // Client limits match the server's; malformed/mod-changed stock
            // never causes a very large reliable network message.
            int bytes = 0;
            foreach (var k in keys)
            { if (k != null && k.Length > 512) return false; bytes += (k == null ? 0 : Encoding.UTF8.GetByteCount(k)) + 4; if (bytes > 8192) return false; }
            return true;
        }
        catch (Exception ex) { if (!warned) { warned = true; Debug.LogWarning("[WAShipMP Merchant] stock read: " + ex.Message); } return false; }
    }
    internal bool WriteKeys(bool nullList, string[] keys)
    {
        if (Target == null || StockField == null || keys == null) return false;
        try
        {
            // WA can hold a reference to its list. Preserve the existing
            // list object if possible, rather than replacing it on every open.
            var current = StockField.GetValue(Target) as List<string>;
            if (nullList) StockField.SetValue(Target, null);
            else if (current == null) StockField.SetValue(Target, new List<string>(keys));
            else { current.Clear(); current.AddRange(keys); }
            return true;
        }
        catch (Exception ex) { if (!warned) { warned = true; Debug.LogWarning("[WAShipMP Merchant] stock write: " + ex.Message); } return false; }
    }
    static Collider CopyCollider(Collider original, GameObject go)
    {
        var box = original as BoxCollider;
        if (box != null)
        {
            var c = go.AddComponent<BoxCollider>(); c.center = box.center; c.size = box.size; return c;
        }
        var sphere = original as SphereCollider;
        if (sphere != null)
        {
            var c = go.AddComponent<SphereCollider>(); c.center = sphere.center; c.radius = sphere.radius; return c;
        }
        var capsule = original as CapsuleCollider;
        if (capsule != null)
        {
            var c = go.AddComponent<CapsuleCollider>(); c.center = capsule.center; c.radius = capsule.radius;
            c.height = capsule.height; c.direction = capsule.direction; return c;
        }
        var mesh = original as MeshCollider;
        if (mesh != null && mesh.sharedMesh != null)
        {
            var c = go.AddComponent<MeshCollider>(); c.sharedMesh = mesh.sharedMesh; c.convex = mesh.convex; return c;
        }
        return null;
    }
    internal void RepairColliders()
    {
        if (removing || Target == null) return;
        foreach (var original in GetComponents<Collider>())
        {
            if (original == null) continue;
            bool exists = false;
            foreach (var link in links) if (link.Original == original) { exists = true; break; }
            if (exists || !original.enabled) continue;
            GameObject go = null;
            try
            {
                go = new GameObject("MP_WA_MerchantClick");
                go.layer = gameObject.layer;
                go.transform.SetParent(transform, false);
                // RaycastHit.transform resolves an attached Rigidbody before
                // the collider's transform. Give a nested collider its own
                // kinematic body when necessary, so PlayerActivate always
                // sees our proxy and not the original WA component.
                if (original.attachedRigidbody != null)
                {
                    var body = go.AddComponent<Rigidbody>(); body.isKinematic = true; body.useGravity = false;
                }
                var proxy = CopyCollider(original, go);
                if (proxy == null) throw new InvalidOperationException("unsupported merchant collider " + original.GetType().Name);
                proxy.isTrigger = original.isTrigger; proxy.sharedMaterial = original.sharedMaterial;
                var click = go.AddComponent<WaShipMerchantClick>(); click.Gate = this; click.Original = original;
                links.Add(new ClickLink { Original = original, Proxy = proxy, Object = go });
                original.enabled = false;
            }
            catch (Exception ex)
            {
                if (go != null) { go.SetActive(false); Destroy(go); }
                // No unguarded merchant activation on a collider we could not
                // adapt. Restore it on disconnect so singleplayer is intact.
                links.Add(new ClickLink { Original = original }); original.enabled = false;
                Debug.LogWarning("[WAShipMP Merchant] activation adapter unavailable: " + ex.Message);
            }
        }
    }
    void LateUpdate()
    {
        if (invoking || removing) return;
        // If WA enables its collider again after dismissing a dialog, keep
        // the original gated; the proxy remains the only click path.
        foreach (var link in links) if (link.Original != null && link.Original.enabled) link.Original.enabled = false;
    }
    internal bool InvokeOriginal(Collider original, RaycastHit clicked)
    {
        if (removing || Target == null || original == null || !gameObject.activeInHierarchy) return false;
        var activable = Target as IPlayerActivable;
        if (activable == null) return false;
        invoking = true;
        original.enabled = true;
        try
        {
            // Build a real RaycastHit on the native collider. The saved
            // click hit was on an identical proxy, not the WA object itself.
            RaycastHit actual;
            var center = original.bounds.center;
            var player = GameManager.Instance.PlayerObject.transform.position + Vector3.up;
            Vector3 direction = center - player;
            if (direction.sqrMagnitude > .0001f && original.Raycast(new Ray(player, direction.normalized), out actual, direction.magnitude + 2f))
            { activable.Activate(actual); return true; }
            direction = clicked.normal;
            if (direction.sqrMagnitude > .01f && original.Raycast(new Ray(clicked.point + direction * 2f, -direction), out actual, 4f))
            { activable.Activate(actual); return true; }
            foreach (var axis in new[] { Vector3.forward, Vector3.right, Vector3.up })
                if (original.Raycast(new Ray(center - axis * 2f, axis), out actual, 4f))
                { activable.Activate(actual); return true; }
            return false;
        }
        finally { if (original != null) original.enabled = false; invoking = false; }
    }
    internal void RestoreAndRemove()
    {
        if (removing) return;
        removing = true; enabled = false;
        RestoreColliders(); Destroy(this);
    }
    void RestoreColliders()
    {
        foreach (var link in links)
        {
            if (link.Proxy != null) link.Proxy.enabled = false;
            if (link.Object != null) { link.Object.SetActive(false); Destroy(link.Object); }
            if (link.Original != null) link.Original.enabled = true;
        }
        links.Clear();
    }
    void OnDestroy() { RestoreColliders(); }
}

