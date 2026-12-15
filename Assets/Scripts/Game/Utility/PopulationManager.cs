// Project:         Daggerfall Unity
// Copyright:       Copyright (C) 2009-2023 Daggerfall Workshop
// Web Site:        http://www.dfworkshop.net
// License:         MIT License (http://www.opensource.org/licenses/mit-license.php)
// Source Code:     https://github.com/Interkarma/daggerfall-unity
// Original Author: Gavin Clayton (interkarma@dfworkshop.net)
// Contributors:    
// 
// Notes:
//

using UnityEngine;
using System.Collections.Generic;
using DaggerfallConnect.Arena2;
using DaggerfallConnect.Utility;
using DaggerfallWorkshop.Utility;
using DaggerfallWorkshop.Game.Entity;

namespace DaggerfallWorkshop.Game.Utility
{
    /// <summary>
    /// Manages a pool of civilian mobiles (wandering NPCs) for the local town environment.
    /// Attached to the same GameObject as DaggerfallLocation and CityNavigation by environment layout process in StreamingWorld.
    /// </summary>
    [RequireComponent(typeof(DaggerfallLocation))]
    [RequireComponent(typeof(CityNavigation))]
    public class PopulationManager : MonoBehaviour
    {
        #region Fields

        const float ticksPerSecond = 10;                        // How often population manager will tick per second

        const string mobileNPCName = "MobileNPC";               // Name displayed in scene view
        const int maxPlayerDistanceOutsideRect = 2500;          // Max world units beyond location rect where no mobiles are spawned
        const int populationIndexPer16Blocks = 24;              // This many NPCs will be spawned around player per 16 RMB blocks in location
        const int navGridSpawnRadius = 96;                      // Radius of spawn distance around player or target point
        const float recycleDistance = 150f;                     // Distance in world units after which NPCs are recycled
        const float allowVisiblePopRange = 120f;                // Distance in world units after which visible popin/popout is allowed

        bool playerInLocationRange = false;
        int baseMaxPopulation = 0;
        int maxPopulation = 0;
        int sameTownPlayerCount = 1;
        float updateTimer = 0;
        float nextPopulationQuotaRefreshRealtime = 0;

        [Header("Multiplayer population sharing")]
        [Tooltip("Divide this town's normal civilian maximum between all network players currently outside in the same town.")]
        public bool dividePopulationBetweenSameTownPlayers = true;

        [Tooltip("Realtime interval for recounting network players in this town.")]
        public float populationQuotaRefreshInterval = 0.75f;

        [Tooltip("Maximum excess civilians marked for recycling per population tick after the same-town player count increases.")]
        public int maxQuotaRecyclesPerTick = 2;

        [Tooltip("Maximum game seconds an excess owned civilian may wait for a hidden recycle opportunity before it is returned to the pool.")]
        public float quotaRecycleForceDelay = 2.0f;

        FactionFile.FactionRaces populationRace;

        PlayerGPS playerGPS;
        DaggerfallLocation dfLocation;
        CityNavigation cityNavigation;

        List<PoolItem> populationPool = new List<PoolItem>();
        const int returnedGuardOverflow = 4;
        const float returnedGuardQuotaGrace = 5f;

        #endregion

        #region Structs & Enums

        public struct PoolItem
        {
            public bool active;                             // NPC is currently active/inactive
            public bool scheduleEnable;                     // NPC is active and waiting to be made visible
            public bool scheduleRecycle;                    // NPC is active and waiting to be hidden for recycling
            public bool scheduleQuotaRecycle;               // Recycle was requested only because multiplayer quota decreased
            public float quotaRecycleRequestedTime;         // Game time when quota recycling was requested
            public float distanceToPlayer;                  // Distance to player
            public MobilePersonNPC npc;                     // NPC motor
            public uint returnedGuardTicket;                // Prepared, not yet published
            public float returnedGuardQuotaGraceUntil;      // Brief protection from quota recycling
        }

        #endregion

        #region Properties

        /// <summary>
        /// Gets max population calculated for this location.
        /// </summary>
        public int MaxPopulation
        {
            get { return maxPopulation; }
        }

        public int BaseMaxPopulation
        {
            get { return baseMaxPopulation; }
        }

        public int SameTownPlayerCount
        {
            get { return sameTownPlayerCount; }
        }

        public List<PoolItem> PopulationPool
        {
            get { return populationPool; }
        }

        #endregion

        #region Unity

        private void Start()
        {
            // Cache references
            playerGPS = GameManager.Instance.PlayerGPS;
            dfLocation = GetComponent<DaggerfallLocation>();
            cityNavigation = GetComponent<CityNavigation>();

            // Get dominant race in locations climate zone
            populationRace = playerGPS.ClimateSettings.People;

            // Calculate maximum population
            int totalBlocks = dfLocation.Summary.BlockWidth * dfLocation.Summary.BlockHeight;
            int populationBlocks = Mathf.Clamp(totalBlocks / 16, 1, 4);
            baseMaxPopulation = populationBlocks * populationIndexPer16Blocks;
            maxPopulation = baseMaxPopulation;
        }

        private void Update()
        {
            // Increment update timer
            updateTimer += Time.deltaTime;
            if (updateTimer < (1f / ticksPerSecond))
                return;
            else
                updateTimer = 0;

            // Check if player inside max world range for population to exist
            playerInLocationRange = false;
            RectOffset locationRect = dfLocation.LocationRect;
            if (playerGPS.WorldX >= locationRect.left - maxPlayerDistanceOutsideRect &&
                playerGPS.WorldX <= locationRect.right + maxPlayerDistanceOutsideRect &&
                playerGPS.WorldZ >= locationRect.top - maxPlayerDistanceOutsideRect &&
                playerGPS.WorldZ <= locationRect.bottom + maxPlayerDistanceOutsideRect)
            {
                playerInLocationRange = true;
            }

            UpdateMultiplayerPopulationQuota();

            // Apply a reduced multiplayer quota before another pooled mobile can be enabled.
            // UpdateMobiles can process quota recycle marks during this same population tick.
            EnforcePopulationQuota();
            SpawnAvailableMobile();
            UpdateMobiles();
        }

        #endregion

        #region Private Methods

        void UpdateMultiplayerPopulationQuota()
        {
            if (!dividePopulationBetweenSameTownPlayers || baseMaxPopulation <= 0)
            {
                sameTownPlayerCount = 1;
                maxPopulation = baseMaxPopulation;
                return;
            }

            float realNow = Time.realtimeSinceStartup;
            if (realNow < nextPopulationQuotaRefreshRealtime)
                return;

            nextPopulationQuotaRefreshRealtime = realNow + Mathf.Max(0.25f, populationQuotaRefreshInterval);

            // This manager exists around the local player, so always count the local player.
            // Add only remote player objects whose dedicated NPC-presence SyncVars identify the
            // exact same exterior MapID. This remains independent of party-HUD privacy settings.
            int playersInTown = 1;
            int localMapId = dfLocation ? dfLocation.Summary.MapID : -1;
            MobileNpcSync[] syncs = GameObject.FindObjectsOfType<MobileNpcSync>();
            for (int i = 0; i < syncs.Length; i++)
            {
                MobileNpcSync sync = syncs[i];
                if (!sync || sync.isLocalPlayer)
                    continue;

                if (sync.npcPopulationExteriorActive && sync.npcPopulationLocationMapId == localMapId)
                    playersInTown++;
            }

            sameTownPlayerCount = Mathf.Max(1, playersInTown);
            maxPopulation = Mathf.Max(1, baseMaxPopulation / sameTownPlayerCount);
        }

        void EnforcePopulationQuota()
        {
            if (maxPopulation < 0 || populationPool.Count == 0)
                return;

            int activeCount = 0;
            int alreadyScheduledForRecycle = 0;
            for (int i = 0; i < populationPool.Count; i++)
            {
                PoolItem item = populationPool[i];
                if (!item.active || item.returnedGuardTicket != 0)
                    continue;

                activeCount++;
                if (item.scheduleRecycle)
                    alreadyScheduledForRecycle++;
            }

            // If players left this town and the quota grew again, cancel only quota-driven
            // recycle requests. Distance/daytime/seek recycling remains authoritative.
            int projectedActiveCount = activeCount - alreadyScheduledForRecycle;
            for (int i = 0; i < populationPool.Count && projectedActiveCount < maxPopulation; i++)
            {
                PoolItem item = populationPool[i];
                if (!item.active || !item.scheduleRecycle || !item.scheduleQuotaRecycle)
                    continue;

                item.scheduleRecycle = false;
                item.scheduleQuotaRecycle = false;
                item.quotaRecycleRequestedTime = 0f;
                populationPool[i] = item;
                alreadyScheduledForRecycle--;
                projectedActiveCount++;
            }

            // Pending mobiles have never raised OnMobileNPCEnable and can be returned to the pool
            // immediately without visible pop-out or a network disable message.
            for (int i = 0; i < populationPool.Count && activeCount - alreadyScheduledForRecycle > maxPopulation; i++)
            {
                PoolItem item = populationPool[i];
                if (!item.active || !item.scheduleEnable || item.scheduleRecycle || item.returnedGuardTicket != 0)
                    continue;

                item.active = false;
                item.scheduleEnable = false;
                item.scheduleRecycle = false;
                item.scheduleQuotaRecycle = false;
                item.quotaRecycleRequestedTime = 0f;
                populationPool[i] = item;
                activeCount--;
            }

            int recycleMarksNeeded = activeCount - maxPopulation - alreadyScheduledForRecycle;
            int recycleMarkLimit = Mathf.Max(1, maxQuotaRecyclesPerTick);
            for (int mark = 0; mark < recycleMarkLimit && recycleMarksNeeded > 0; mark++)
            {
                int farthestIndex = -1;
                float farthestDistance = float.MinValue;
                for (int i = 0; i < populationPool.Count; i++)
                {
                    PoolItem item = populationPool[i];
                    if (!item.active || item.scheduleEnable || item.scheduleRecycle || item.returnedGuardTicket != 0 ||
                        item.returnedGuardQuotaGraceUntil > Time.realtimeSinceStartup)
                        continue;

                    if (item.distanceToPlayer > farthestDistance)
                    {
                        farthestDistance = item.distanceToPlayer;
                        farthestIndex = i;
                    }
                }

                if (farthestIndex < 0)
                    break;

                PoolItem farthest = populationPool[farthestIndex];
                farthest.scheduleRecycle = true;
                farthest.scheduleQuotaRecycle = true;
                farthest.quotaRecycleRequestedTime = Time.time;
                populationPool[farthestIndex] = farthest;
                recycleMarksNeeded--;
            }
        }

        /// <summary>
        /// Spawn a new pool item within range of player.
        /// </summary>
        void SpawnAvailableMobile()
        {
            // Player must be in range of location
            if (!playerInLocationRange)
                return;

            // Get a free mobile from pool
            int item = GetNextFreePoolItem();
            if (item == -1)
                return;

            // Get closest point on navgrid to player position in world
            DFPosition playerWorldPos = new DFPosition(playerGPS.WorldX, playerGPS.WorldZ);
            DFPosition playerGridPos = cityNavigation.WorldToNavGridPosition(playerWorldPos);

            // Spawn mobile at a random position and schedule to be live
            DFPosition spawnPosition;
            if (cityNavigation.GetRandomSpawnPosition(playerGridPos, out spawnPosition, navGridSpawnRadius))
            {
                PoolItem poolItem = populationPool[item];

                // Setup spawn position
                DFPosition worldPosition = cityNavigation.NavGridToWorldPosition(spawnPosition);
                Vector3 scenePosition = cityNavigation.WorldToScenePosition(worldPosition);                
                poolItem.npc.Motor.transform.position = scenePosition;
                GameObjectHelper.AlignBillboardToGround(poolItem.npc.Motor.gameObject, new Vector2(0, 2f));

                // Schedule for enabling
                poolItem.active = true;
                poolItem.scheduleEnable = true;
                poolItem.returnedGuardQuotaGraceUntil = 0f;

                populationPool[item] = poolItem;
            }
        }

        /// <summary>
        /// Promote pending mobiles to live status and recycle out of range mobiles.
        /// </summary>
        void UpdateMobiles()
        {
            // Racial override can suppress population, e.g. transformed lycanthrope
            MagicAndEffects.MagicEffects.RacialOverrideEffect racialOverride = GameManager.Instance.PlayerEffectManager.GetRacialOverrideEffect();
            bool suppressPopulationSpawns = racialOverride != null && racialOverride.SuppressPopulationSpawns;

            bool isDaytime = DaggerfallUnity.Instance.WorldTime.Now.IsDay;
            for (int i = 0; i < populationPool.Count; i++)
            {
                PoolItem poolItem = populationPool[i];
                if (poolItem.returnedGuardTicket != 0)
                    continue;

                // Get distance to player
                poolItem.distanceToPlayer = Vector3.Distance(playerGPS.transform.position, poolItem.npc.Motor.transform.position);

                // Show pending mobiles when available
                if (poolItem.active &&
                    poolItem.scheduleEnable &&
                    AllowMobileActivationChange(ref poolItem) &&
                    isDaytime &&
                    !suppressPopulationSpawns)
                {
                    poolItem.npc.Motor.gameObject.SetActive(true);
                    poolItem.scheduleEnable = false;

                    if (MobileNPCGenerator != null)
                    {
                        MobileNPCGenerator(poolItem);
                    }
                    else
                    {
                        poolItem.npc.RandomiseNPC(GetEntityRace());
                    }

                    poolItem.npc.Motor.InitMotor();

                    // Adjust billboard position for actual size
                    Vector2 size = poolItem.npc.Asset.GetSize();
                    if (Mathf.Abs(size.y - 2f) > 0.1f)
                        poolItem.npc.Asset.transform.Translate(0, (size.y - 2f) * 0.52f, 0);

                    OnMobileNPCEnable?.Invoke(poolItem);
                }

                // Mark for recycling
                if (poolItem.npc.Motor.SeekCount > 4 ||
                    poolItem.distanceToPlayer > recycleDistance ||
                    !isDaytime)
                {
                    poolItem.scheduleRecycle = true;
                    poolItem.scheduleQuotaRecycle = false;
                    poolItem.quotaRecycleRequestedTime = 0f;
                }

                // Prefer normal hidden recycling, but do not allow visible owned civilians to
                // keep every player's old full quota indefinitely. Time.time deliberately pauses
                // with the game, so this local maintenance path cannot run ahead while overloaded.
                bool forceQuotaRecycle =
                    poolItem.scheduleQuotaRecycle &&
                    poolItem.quotaRecycleRequestedTime > 0f &&
                    Time.time - poolItem.quotaRecycleRequestedTime >= Mathf.Max(0f, quotaRecycleForceDelay);

                if (poolItem.active &&
                    poolItem.scheduleRecycle &&
                    (AllowMobileActivationChange(ref poolItem) || forceQuotaRecycle))
                {
                    poolItem.npc.Motor.gameObject.SetActive(false);
                    poolItem.active = false;
                    poolItem.scheduleEnable = false;
                    poolItem.scheduleRecycle = false;
                    poolItem.scheduleQuotaRecycle = false;
                    poolItem.quotaRecycleRequestedTime = 0f;
                    poolItem.returnedGuardQuotaGraceUntil = 0f;
                    if (poolItem.npc.Asset)
                        poolItem.npc.Asset.transform.localPosition = Vector3.zero;

                    OnMobileNPCDisable?.Invoke(poolItem);
                }

                populationPool[i] = poolItem;

                // Do not render active mobile until it has made at least 1 full tile move
                // This hides skating effect while unit aligning to navigation grid
                if (poolItem.active && poolItem.npc.Asset)
                {
                    MeshRenderer billboardRenderer = poolItem.npc.Asset.GetComponent<MeshRenderer>();
                    if (billboardRenderer)
                        billboardRenderer.enabled = (poolItem.npc.Motor.MoveCount > 0) ? true : false;
                }
            }
        }

        // This is an ordinary local population item, not an extra network prefab.
        // The reservation occupies a pool slot but is not registered or rendered
        // until the server commits the replacement. The normal quota pass will
        // compensate for overflow by recycling the farthest eligible NPCs.
        public bool TryPrepareReturnedGuard(uint ticket, int worldX, int worldZ, Vector3 oldScenePosition)
        {
            if (ticket == 0 || !Mirror.NetworkClient.active || !dfLocation || !cityNavigation ||
                !playerGPS || maxPopulation <= 0)
            {
                Debug.Log($"[GUARDS][Retire] NPC prepare blocked ticket={ticket} reason=manager-not-ready");
                return false;
            }
            var racialOverride = GameManager.Instance.PlayerEffectManager.GetRacialOverrideEffect();
            if (racialOverride != null && racialOverride.SuppressPopulationSpawns) return false;
            UpdateMultiplayerPopulationQuota();
            RectOffset rect = dfLocation.LocationRect;
            if (worldX < Mathf.Min(rect.left, rect.right) || worldX > Mathf.Max(rect.left, rect.right) ||
                worldZ < Mathf.Min(rect.top, rect.bottom) || worldZ > Mathf.Max(rect.top, rect.bottom)) return false;

            // Use an actual nearby unoccupied navigation tile, never a random
            // town-wide spawn position or a wall/roof-to-ground teleport.
            DFPosition grid = cityNavigation.WorldToNavGridPosition(new DFPosition(worldX, worldZ));
            Vector3 spawn = Vector3.zero;
            float best = 2.5f * 2.5f;
            bool found = false;
            for (int dx = -1; dx <= 1; dx++)
                for (int dz = -1; dz <= 1; dz++)
                {
                    DFPosition tile = new DFPosition(grid.X + dx, grid.Y + dz);
                    if (cityNavigation.GetNavGridWeightLocal(tile) <= 0 ||
                        cityNavigation.HasFlags(tile, CityNavigation.TileFlags.Occupied)) continue;
                    Vector3 candidate = cityNavigation.WorldToScenePosition(cityNavigation.NavGridToWorldPosition(tile));
                    float x = candidate.x - oldScenePosition.x, z = candidate.z - oldScenePosition.z;
                    float dist = x * x + z * z;
                    if (dist > best || Mathf.Abs(candidate.y - oldScenePosition.y) > 3f) continue;
                    best = dist;
                    spawn = candidate;
                    found = true;
                }
            // Keep the normal 2.5m search unchanged. Only if it fails, look
            // farther away for the nearest tile reachable without crossing geometry.
            bool usedFallback = false;
            if (!found)
            {
                usedFallback = TryFindReturnedGuardFallback(grid, oldScenePosition, ticket, out spawn);
                found = usedFallback;
            }
            if (!found)
            {
                Debug.Log($"[GUARDS][Retire] NPC prepare blocked ticket={ticket} reason=no-nearby-nav-tile world={worldX}/{worldZ} scene={oldScenePosition} fallback=5m");
                return false;
            }

            int activeCount = 0, slot = -1;
            for (int i = 0; i < populationPool.Count; i++)
            {
                PoolItem candidate = populationPool[i];
                if (candidate.active) { activeCount++; continue; }
                if (slot >= 0 || !candidate.npc || !candidate.npc.Motor || candidate.npc.Motor.gameObject.activeSelf)
                    continue;
                var eb = candidate.npc.GetComponent<DaggerfallEntityBehaviour>();
                if (eb && eb.Entity != null && eb.Entity.CurrentHealth <= 0) continue;
                slot = i;
            }
            if (activeCount >= maxPopulation + returnedGuardOverflow)
            {
                Debug.Log($"[GUARDS][Retire] NPC prepare blocked ticket={ticket} reason=overflow-full active={activeCount} quota={maxPopulation} overflow={returnedGuardOverflow} limit={maxPopulation + returnedGuardOverflow}");
                return false;
            }
            if (slot < 0 && populationPool.Count < Mathf.Max(baseMaxPopulation, maxPopulation) + returnedGuardOverflow)
                slot = CreateNewPoolItem();
            if (slot < 0)
            {
                Debug.Log($"[GUARDS][Retire] NPC prepare blocked ticket={ticket} reason=no-pool-slot count={populationPool.Count} quota={maxPopulation}");
                return false;
            }

            PoolItem item = populationPool[slot];
            item.active = true;
            item.scheduleEnable = item.scheduleRecycle = item.scheduleQuotaRecycle = false;
            item.quotaRecycleRequestedTime = 0f;
            item.returnedGuardQuotaGraceUntil = 0f;
            item.returnedGuardTicket = ticket;
            populationPool[slot] = item;
            try
            {
                // Initialize in this call, then deactivate before the next frame.
                // No PopulationManager enable event has been raised yet.
                item.npc.Motor.transform.position = spawn;
                // Fallback already found and checked the actual ground-aligned pose.
                // Do not raycast again and accidentally align onto a nearby actor.
                if (!usedFallback)
                    GameObjectHelper.AlignBillboardToGround(item.npc.Motor.gameObject, new Vector2(0, 2f));
                if (Mathf.Abs(item.npc.Motor.transform.position.y - oldScenePosition.y) > 3f)
                    throw new System.InvalidOperationException("Returned guard floor differs from source");
                item.npc.Motor.gameObject.SetActive(true);
                if (!item.npc.Asset) throw new System.InvalidOperationException("Missing mobile guard asset");
                item.npc.InitialiseReturnedCityGuard(GetEntityRace());
                item.npc.Motor.InitMotor();
                Vector2 size = item.npc.Asset.GetSize();
                if (Mathf.Abs(size.y - 2f) > 0.1f)
                    item.npc.Asset.transform.Translate(0, (size.y - 2f) * 0.52f, 0);
                item.npc.Motor.gameObject.SetActive(false);
                item.distanceToPlayer = Vector3.Distance(playerGPS.transform.position, item.npc.Motor.transform.position);
                populationPool[slot] = item;
                Debug.Log($"[GUARDS][Retire] prepared ticket={ticket} activeBefore={activeCount} quota={maxPopulation}" +
                    (usedFallback ? $" fallback=5m offsetXZ={Vector2.Distance(new Vector2(oldScenePosition.x, oldScenePosition.z), new Vector2(spawn.x, spawn.z)):F2}m" : ""));
                return true;
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"[GUARDS][Retire] NPC prepare failed ticket={ticket}: {ex.Message}");
                CompleteReturnedGuard(ticket, false);
                return false;
            }
        }

        // Conversion-only fallback. Never change the town navgrid or ordinary NPC spawning.
        private bool TryFindReturnedGuardFallback(DFPosition grid, Vector3 source, uint ticket, out Vector3 spawn)
        {
            const float maxDistance = 5f;
            const float maxVerticalDifference = 3f;
            const float billboardCentre = 2f * 0.52f;
            const float groundProbeHalfHeight = 4.5f;
            spawn = Vector3.zero;
            float best = maxDistance * maxDistance;
            bool found = false;
            int inRange = 0, unwalkable = 0, occupied = 0, noGround = 0, heightRejected = 0;
            int destinationBlocked = 0, rayBlocked = 0, capsuleBlocked = 0, valid = 0;
            string destinationExample = "none", rayExample = "none", capsuleExample = "none";
            // Include the grid rounding/centre offset, then enforce the actual scene distance.
            int radius = Mathf.CeilToInt(maxDistance / (2f * CityNavigation.HalfTile)) + 2;
            for (int dx = -radius; dx <= radius; dx++)
                for (int dz = -radius; dz <= radius; dz++)
                {
                    DFPosition tile = new DFPosition(grid.X + dx, grid.Y + dz);
                    // No terrain sampling here: only the candidate's horizontal position is needed.
                    Vector3 candidate = cityNavigation.WorldToScenePosition(cityNavigation.NavGridToWorldPosition(tile), false);
                    float x = candidate.x - source.x, z = candidate.z - source.z;
                    float dist = x * x + z * z;
                    if (dist > maxDistance * maxDistance) continue;
                    inRange++;
                    if (cityNavigation.GetNavGridWeightLocal(tile) <= 0) { unwalkable++; continue; }
                    if (cityNavigation.HasFlags(tile, CityNavigation.TileFlags.Occupied)) { occupied++; continue; }

                    // Probe relative to the guard's current height, not the sampled terrain.
                    // A raised surface can be above the old terrain+0.2m ray origin.
                    // Prefer the actual floor giving a billboard centre closest to the source.
                    // The wider probe also lets us distinguish missing ground from wrong height.
                    float expectedFloor = source.y - billboardCentre;
                    Vector3 probe = new Vector3(candidate.x, expectedFloor + groundProbeHalfHeight, candidate.z);
                    RaycastHit[] groundHits = Physics.RaycastAll(probe, Vector3.down, 2f * groundProbeHalfHeight,
                        Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
                    bool hasGround = false;
                    float bestHeight = float.PositiveInfinity;
                    float groundY = 0f;
                    foreach (RaycastHit hit in groundHits)
                    {
                        if (!IsReturnedGuardGeometry(hit.collider) || hit.normal.y <= 0.25f) continue;
                        hasGround = true;
                        float heightDifference = Mathf.Abs(hit.point.y + billboardCentre - source.y);
                        if (heightDifference > maxVerticalDifference || heightDifference >= bestHeight) continue;
                        bestHeight = heightDifference;
                        groundY = hit.point.y;
                    }
                    if (!hasGround) { noGround++; continue; }
                    if (float.IsPositiveInfinity(bestHeight)) { heightRejected++; continue; }
                    candidate.y = groundY + billboardCentre;
                    string blocker;
                    ReturnedGuardPathResult pathResult = CheckReturnedGuardFallbackPath(source, candidate, out blocker);
                    switch (pathResult)
                    {
                        case ReturnedGuardPathResult.DestinationBlocked:
                            destinationBlocked++;
                            if (destinationExample == "none") destinationExample = blocker;
                            continue;
                        case ReturnedGuardPathResult.RayBlocked:
                            rayBlocked++;
                            if (rayExample == "none") rayExample = blocker;
                            continue;
                        case ReturnedGuardPathResult.CapsuleBlocked:
                            capsuleBlocked++;
                            if (capsuleExample == "none") capsuleExample = blocker;
                            continue;
                    }
                    valid++;
                    if (dist > best) continue;
                    best = dist;
                    spawn = candidate;
                    found = true;
                }
            // One summary per fallback attempt; counts are mutually exclusive and only
            // include tile centres within the real 5m horizontal radius.
            Debug.Log($"[GUARDS][Retire] nav-fallback ticket={ticket} found={found} inRange={inRange} " +
                $"unwalkable={unwalkable} occupied={occupied} noGround={noGround} height={heightRejected} " +
                $"destinationBlocked={destinationBlocked} rayBlocked={rayBlocked} capsuleBlocked={capsuleBlocked} valid={valid} " +
                $"destinationExample={destinationExample} rayExample={rayExample} capsuleExample={capsuleExample}");
            return found;
        }

        private static bool IsReturnedGuardGeometry(Collider col)
        {
            // Ignore the converting guard itself and other actors, but not buildings,
            // terrain or doors. The navgrid occupancy check still applies to NPC tiles.
            return col && !col.GetComponentInParent<MobilePersonNPC>() &&
                !col.GetComponentInParent<MobilePersonMotor>() &&
                !col.GetComponentInParent<DaggerfallEntityBehaviour>() &&
                !col.GetComponentInParent<PlayerMultiplayer>() &&
                !col.GetComponentInParent<CharacterController>();
        }

        private enum ReturnedGuardPathResult
        {
            Clear,
            DestinationBlocked,
            RayBlocked,
            CapsuleBlocked,
        }

        private static string DescribeReturnedGuardBlocker(Collider col)
        {
            return col ? $"'{col.gameObject.name}' ({col.GetType().Name}, parent='{(col.transform.parent ? col.transform.parent.name : "none")}')" : "none";
        }

        private static ReturnedGuardPathResult CheckReturnedGuardFallbackPath(Vector3 source, Vector3 destination, out string blocker)
        {
            blocker = "none";
            const float radius = 0.18f;
            Vector3 body = Vector3.up * 0.35f;
            // Keep the existing obstruction checks unchanged; identify which one rejects a tile.
            foreach (Collider col in Physics.OverlapCapsule(destination - body, destination + body,
                radius, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                if (IsReturnedGuardGeometry(col))
                {
                    blocker = DescribeReturnedGuardBlocker(col);
                    return ReturnedGuardPathResult.DestinationBlocked;
                }

            Vector3 delta = destination - source;
            float length = delta.magnitude;
            if (length <= 0.001f) return ReturnedGuardPathResult.Clear;
            Vector3 direction = delta / length;
            // Centre ray also checks geometry that a sweep starting overlapped may miss.
            foreach (RaycastHit hit in Physics.RaycastAll(source, direction, length,
                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                if (IsReturnedGuardGeometry(hit.collider))
                {
                    blocker = DescribeReturnedGuardBlocker(hit.collider);
                    return ReturnedGuardPathResult.RayBlocked;
                }
            foreach (RaycastHit hit in Physics.CapsuleCastAll(source - body, source + body, radius,
                direction, length, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                if (IsReturnedGuardGeometry(hit.collider))
                {
                    blocker = DescribeReturnedGuardBlocker(hit.collider);
                    return ReturnedGuardPathResult.CapsuleBlocked;
                }
            return ReturnedGuardPathResult.Clear;
        }

        public bool CompleteReturnedGuard(uint ticket, bool commit)
        {
            if (ticket == 0) return false;
            for (int i = 0; i < populationPool.Count; i++)
            {
                PoolItem item = populationPool[i];
                if (item.returnedGuardTicket != ticket) continue;
                item.returnedGuardTicket = 0;
                item.active = commit && item.npc && item.npc.Motor && item.npc.Asset;
                item.scheduleEnable = item.scheduleRecycle = item.scheduleQuotaRecycle = false;
                item.quotaRecycleRequestedTime = 0f;
                item.returnedGuardQuotaGraceUntil = item.active ? Time.realtimeSinceStartup + returnedGuardQuotaGrace : 0f;
                populationPool[i] = item;
                if (item.active)
                {
                    item.npc.Motor.gameObject.SetActive(true);
                    item.npc.Motor.InitMotor();
                    // Publish immediately through the ordinary MobileNpcSync registration event.
                    OnMobileNPCEnable?.Invoke(item);
                    Debug.Log($"[GUARDS][Retire] NPC committed ticket={ticket} quota={maxPopulation}");
                    return true;
                }
                if (item.npc && item.npc.Motor)
                {
                    item.npc.Motor.gameObject.SetActive(false);
                    if (item.npc.Asset) item.npc.Asset.transform.localPosition = Vector3.zero;
                }
                Debug.Log($"[GUARDS][Retire] NPC reservation released ticket={ticket}");
                return false;
            }
            return false;
        }

        // Gets next free pool item
        // Will attempt to create new item if none could be found - up to max population
        // Returns -1 if no free item could be found or created
        int GetNextFreePoolItem()
        {
            // Pool capacity can remain larger after another player joins this town. Enforce the
            // current active quota before reusing any inactive pooled object.
            int activeCount = 0;
            for (int i = 0; i < populationPool.Count; i++)
            {
                if (populationPool[i].active)
                    activeCount++;
            }

            if (activeCount >= maxPopulation)
                return -1;

            // Look for an available inactive pool item
            for (int i = 0; i < populationPool.Count; i++)
            {
                if (!populationPool[i].active)
                    return i;
            }

            // Create a new item if population not at maximum
            if (populationPool.Count < maxPopulation)
                return CreateNewPoolItem();

            return -1;
        }

        // Creates a new pool item with NPC prefab - returns -1 if could not be created
        int CreateNewPoolItem()
        {
            // Must have an NPC prefab set
            if (!DaggerfallUnity.Instance.Option_MobileNPCPrefab)
                return -1;

            // Instantiate NPC prefab
            GameObject go = GameObjectHelper.InstantiatePrefab(DaggerfallUnity.Instance.Option_MobileNPCPrefab.gameObject, mobileNPCName, dfLocation.transform, Vector3.zero);
            go.SetActive(false);

            // Get MobilePersonNPC reference
            MobilePersonNPC npc = go.GetComponent<MobilePersonNPC>();

            // Get motor and set reference to navgrid
            MobilePersonMotor motor = go.GetComponent<MobilePersonMotor>();
            motor.cityNavigation = cityNavigation;

            // Create the pool item and assign new GameObject
            // This pool item starts inactive and can be used later
            PoolItem poolItem = new PoolItem();
            poolItem.npc = npc;
            poolItem.npc.Motor = motor;
            poolItem.npc.Asset = motor.MobileAsset;

            // Add to pool
            populationPool.Add(poolItem);

            OnMobileNPCCreate?.Invoke(poolItem);

            return populationPool.Count - 1;
        }

        bool AllowMobileActivationChange(ref PoolItem poolItem)
        {
            const float fieldOfView = 180f;

            // Allow visible popin/popout beyond control range
            if (poolItem.distanceToPlayer > allowVisiblePopRange)
                return true;

            // Check if outside player's main field of view
            Vector3 directionToMobile = poolItem.npc.Motor.transform.position - playerGPS.transform.position;
            float angle = Vector3.Angle(directionToMobile, playerGPS.transform.forward);
            if (angle > fieldOfView * 0.5f)
            {
                return true;
            }

            return false;
        }

        Races GetEntityRace()
        {
            // Convert factionfile race to entity race
            // DFTFU is mostly isolated from game classes and does not know entity races
            // Need to convert this into something the billboard can use
            // Only Redguard, Nord, Breton have mobile NPC assets
            switch(populationRace)
            {
                case FactionFile.FactionRaces.Redguard:
                    return Races.Redguard;
                case FactionFile.FactionRaces.Nord:
                    return Races.Nord;
                default:
                case FactionFile.FactionRaces.Breton:
                    return Races.Breton;
            }
        }

        #endregion

        #region Events

        //OnMobileNPCCreate
        public delegate void OnMobileNPCCreateHandler(PoolItem poolItem);
        public static event OnMobileNPCCreateHandler OnMobileNPCCreate;

        // MobileNPCGenerator
        public delegate void MobileNPCGenerationHandler(PoolItem poolItem);
        public static MobileNPCGenerationHandler MobileNPCGenerator;

        //OnMobileNPCEnable
        public delegate void OnMobileNPCEnableHandler(PoolItem poolItem);
        public static event OnMobileNPCEnableHandler OnMobileNPCEnable;

        //OnMobileNPCDisable
        public delegate void OnMobileNPCDisableHandler(PoolItem poolItem);
        public static event OnMobileNPCDisableHandler OnMobileNPCDisable;

        #endregion
    }
}
