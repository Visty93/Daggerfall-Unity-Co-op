using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using Mirror;
using DaggerfallConnect;
using DaggerfallConnect.Arena2;
using DaggerfallConnect.Utility;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game.Entity;
using DaggerfallWorkshop.Game.MagicAndEffects;
using DaggerfallWorkshop.Game.Utility;
using DaggerfallWorkshop.Utility;

namespace DaggerfallWorkshop.Game
{
    /// <summary>
    /// Local-player-only multiplayer respawn helper.
    ///
    /// Full respawn clears ordinary classic diseases and poisons that could immediately
    /// kill the restored player again. It deliberately preserves vampirism/lycanthropy
    /// infections and curses, racial transformations, quest effects, and other bundles.
    /// </summary>
    public class MultiplayerRespawnManager : MonoBehaviour
    {
        // Fighters Guild faction observed in the live building data (distinct from Fighter Trainers).
        private const int FightersGuildFactionId = 41;

        public enum RespawnHealthMode
        {
            OneHP,
            TenPercent,
            HalfHealth,
            FullHealth,
        }

        // Only map metadata is indexed. This never constructs unloaded locations or buildings.
        private sealed class SanctuarySite
        {
            public int regionIndex, locationIndex, worldX, worldZ;
            public DFRegion.LocationTypes locationType;
            public long distanceSquared;
        }
        private static readonly List<SanctuarySite> sanctuaryMapIndex = new List<SanctuarySite>();
        private static bool sanctuaryMapIndexComplete;
        // Candidate results are not cached permanently: modded building data may change.
        private const int MaxSanctuaryBuildingChecksPerType = 60;
        private const int MaxSanctuaryLocationReadsPerType = 256;

        private class RespawnMoveResult
        {
            public bool Moved;
        }

        [Header("Multiplayer Respawn")]
        public RespawnHealthMode HealthMode = RespawnHealthMode.FullHealth;

        [Tooltip("Default MP auto-respawn delay. SP death still uses vanilla PlayerDeath.TimeBeforeReset.")]
        public float RespawnDelaySeconds = 30f;

        [Tooltip("Disabled by default so death actually waits the configured MP delay.")]
        public bool AllowManualRespawnInput = true;

        [Tooltip("If manual input is enabled, ignore clicks before this many seconds have passed.")]
        public float ManualRespawnMinDelaySeconds = 10f;

        [Tooltip("Health percentage restored when another player revives this downed player before auto-respawn.")]
        public int ReviveHealthPercent = 30;

        public float exteriorSafeAnchorInterval = 0.50f;
        public float postRespawnExtraPositionSyncSeconds = 1.0f;
        public float transitionSettleSeconds = 0.35f;

        PlayerDeath playerDeath;
        PlayerEntity playerEntity;
        PlayerEnterExit playerEnterExit;
        PlayerGPS playerGPS;
        StreamingWorld streamingWorld;
        Transform playerTransform;

        bool respawnInProgress;
        Coroutine respawnCoroutine;
        Coroutine positionRefreshCoroutine;
        Coroutine locationRepositionCoroutine;
        Vector3 lastSafeExteriorPosition;
        bool hasLastSafeExteriorPosition;
        DFLocation lastKnownLocation;
        bool hasLastKnownLocation;
        float nextAnchorUpdateTime;
        int respawnSerial;

        public bool RespawnInProgress { get { return respawnInProgress; } }
        public bool IsGroupWipeRespawnAllowed
        {
            get
            {
                if (!OptionsMultiplayer.requireLocalGroupWipe) return true;
                global::PlayerMultiplayer player = global::PlayerMultiplayer.GetLocalPlayer();
                return player != null && player.CanSelfRespawnAfterLocalWipe;
            }
        }

        void Awake()
        {
            CacheReferences();
        }

        void OnEnable()
        {
            CacheReferences();
        }

        void Update()
        {
            if (!IsMultiplayerActive())
                return;

            CacheReferences();
            UpdateRespawnAnchors();
        }

        public static bool IsMultiplayerActive()
        {
            if (NetworkServer.active || NetworkClient.active)
                return true;

            try
            {
                return global::PlayerMultiplayer.state != 0;
            }
            catch
            {
                return false;
            }
        }

        public void NotifyLocalDeathStarted(string reason)
        {
            if (!IsMultiplayerActive())
                return;

            try
            {
                global::PlayerMultiplayer pm = global::PlayerMultiplayer.GetLocalPlayer();
                if (pm != null)
                    pm.ReportLocalLifeState(global::PlayerMultiplayer.MultiplayerLifeState.Downed, reason);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MPRespawn] Failed to report local Downed state. reason=" + reason + " error=" + ex.Message);
            }
        }

        public void RequestRespawnNow(string reason)
        {
            if (!IsMultiplayerActive())
                return;

            if (respawnInProgress)
                return;

            if (!IsGroupWipeRespawnAllowed)
                return;

            if (!isActiveAndEnabled)
                return;

            try
            {
                global::PlayerMultiplayer pm = global::PlayerMultiplayer.GetLocalPlayer();
                if (pm != null)
                    pm.ReportLocalLifeState(global::PlayerMultiplayer.MultiplayerLifeState.Respawning, reason);
            }
            catch { }

            respawnCoroutine = StartCoroutine(RespawnRoutine(reason));
        }

        public bool ReviveLocalPlayerFromNetwork(int reviveHealthPercent, uint reviverNetId)
        {
            if (!IsMultiplayerActive())
                return false;

            CacheReferences();

            if (respawnCoroutine != null)
            {
                StopCoroutine(respawnCoroutine);
                respawnCoroutine = null;
            }

            respawnInProgress = false;
            int serial = ++respawnSerial;

            if (playerEntity == null)
            {
                Debug.LogWarning("[MPRespawn] Cannot revive: PlayerEntity is missing. reviver=" + reviverNetId);
                return false;
            }

            int maxHealth = Mathf.Max(1, playerEntity.MaxHealth);
            int percent = Mathf.Clamp(reviveHealthPercent, 10, 50);
            int restoreHealth = Mathf.Clamp(Mathf.CeilToInt(maxHealth * (percent / 100f)), 1, maxHealth);
            int restoreFatigue = GetRecoveryFatigue(OptionsMultiplayer.reviveFatiguePercent);

            playerEntity.SetHealth(restoreHealth, true);
            playerEntity.SetFatigue(restoreFatigue, true);

            if (playerDeath != null)
                playerDeath.ClearDeathAnimation();

            if (InputManager.Instance != null)
                InputManager.Instance.IsPaused = false;

            // Apply again after clearing death in case another system disturbed vitals during the same frame.
            playerEntity.SetHealth(restoreHealth, true);
            playerEntity.SetFatigue(restoreFatigue, true);

            try
            {
                global::PlayerMultiplayer pm = global::PlayerMultiplayer.GetLocalPlayer();
                if (pm != null)
                {
                    pm.ReportLocalLifeState(global::PlayerMultiplayer.MultiplayerLifeState.Alive, "revived-by-" + reviverNetId);
                    pm.ForceSyncLocalPlayerHealthToMPNow("revived-by-" + reviverNetId);
                }
            }
            catch { }

            ForcePositionSync("mp-revive-" + reviverNetId);

            if (positionRefreshCoroutine != null)
                StopCoroutine(positionRefreshCoroutine);
            positionRefreshCoroutine = StartCoroutine(ForcePositionSyncForASecond(serial));

            Debug.Log("[MPRespawn] Local player revived by netId=" + reviverNetId +
                " health=" + restoreHealth + "/" + maxHealth + " percent=" + percent +
                " fatigue=" + restoreFatigue + "/" + Mathf.Max(1, playerEntity.MaxFatigue) +
                " fatigueFloorPercent=" + Mathf.Clamp(OptionsMultiplayer.reviveFatiguePercent, 10, 50));
            return true;
        }

        private IEnumerator RespawnRoutine(string reason)
        {
            respawnInProgress = true;
            int serial = ++respawnSerial;

            // Let the death frame finish before moving the controller. This avoids fighting
            // the same-frame health/death event and gives fade/camera state a chance to settle.
            yield return null;

            CacheReferences();

            if (playerEntity == null)
            {
                Debug.LogWarning("[MPRespawn] Cannot respawn: PlayerEntity is missing.");
                respawnInProgress = false;
                respawnCoroutine = null;
                yield break;
            }

            bool diedInsideDungeon = playerEnterExit != null && playerEnterExit.IsPlayerInsideDungeon;
            bool diedInsideInterior = playerEnterExit != null && playerEnterExit.IsPlayerInside && !diedInsideDungeon;
            // A local group wipe always exits the death dungeon, regardless of the
            // ordinary inside/outside dungeon respawn preference.
            bool requireSanctuary = OptionsMultiplayer.requireLocalGroupWipe ||
                                    OptionsMultiplayer.nearestSanctuaryRespawn;
            bool enteredSanctuary = false;
            string sanctuaryBuildingLabel = string.Empty;
            bool moved = false;
            DFLocation deathLocation;
            bool hasDeathLocation = TryGetBestDeathLocation(out deathLocation);

            // Remove repeatable lethal conditions before restoring health. Special disease
            // infections expose Diseases.None and are preserved by the selective manager API.
            // Teammate revive intentionally does not call this: a revive is not a free cure.
            ClearTemporaryLethalEffectsForFullRespawn(reason);
            playerEntity.CrimeCommitted = PlayerEntity.Crimes.None;
            playerEntity.ResolveMultiplayerGuardEncounter();

            int restoreHealth = GetRespawnHealth();
            int restoreFatigue = GetRecoveryFatigue(OptionsMultiplayer.respawnFatiguePercent);

            // Restore health/fatigue before moving/clearing death, otherwise the death state can retrigger.
            // Fatigue uses a floor: preserve the pre-respawn value when it was already higher.
            playerEntity.SetHealth(restoreHealth, true);
            playerEntity.SetFatigue(restoreFatigue, true);

            if (requireSanctuary)
            {
                RespawnMoveResult sanctuaryResult = new RespawnMoveResult();
                yield return StartCoroutine(RespawnAtNearestSanctuaryRoutine(
                    sanctuaryResult, label => sanctuaryBuildingLabel = label,
                    hasDeathLocation ? deathLocation : default(DFLocation)));
                moved = sanctuaryResult.Moved;
                enteredSanctuary = moved;
                if (moved)
                {
                    yield return WaitForTransitionSettle();
                    if (IsTavernRespawnLabel(sanctuaryBuildingLabel))
                        yield return MoveRespawnedTavernPlayerToRestMarkerRoutine("nearest-sanctuary");
                }
            }

            if (!requireSanctuary && diedInsideDungeon)
            {
                // Special/off-map dungeons have no usable exterior: retain their live start marker.
                bool usableExterior = false;
                if (hasDeathLocation)
                {
                    DFPosition pixel = MapsFile.LongitudeLatitudeToMapPixel(
                        (int)deathLocation.MapTableData.Longitude, deathLocation.MapTableData.Latitude);
                    usableExterior = pixel.X >= TerrainHelper.minMapPixelX && pixel.X <= TerrainHelper.maxMapPixelX &&
                        pixel.Y >= TerrainHelper.minMapPixelY && pixel.Y <= TerrainHelper.maxMapPixelY;
                }
                if (OptionsMultiplayer.respawnOutsideDungeon && usableExterior)
                {
                    RespawnMoveResult result = new RespawnMoveResult();
                    yield return RespawnAtLocationFastTravelRoutine(deathLocation, "dungeon-respawn-outside", result);
                    moved = result.Moved;
                }
                else
                    moved = TryRespawnInsideCurrentDungeon();
                if (!moved)
                    moved = TryRespawnOutsideCurrentDungeonFallback(hasDeathLocation ? deathLocation : default(DFLocation));
                if (moved)
                    yield return WaitForTransitionSettle();
            }

            if (!moved && !requireSanctuary && !diedInsideDungeon && hasDeathLocation)
            {
                // Inspect the location's buildings regardless of its map classification.
                // Small tavern sites qualify too; palace dungeon data must not override
                // a usable town building. Death inside an actual dungeon is handled above.
                string buildingLabel = string.Empty;
                bool leavingBuilding = playerEnterExit != null && playerEnterExit.IsPlayerInsideBuilding;
                bool exteriorReady = TryEnsureExterior("town-respawn");
                if (exteriorReady && leavingBuilding)
                {
                    // Interior exit schedules deferred object destruction. Let that frame
                    // finish before the next interior is created and its scene cache restored.
                    // Street deaths need no extra frame; this is not a timed settle delay.
                    yield return null;
                    CacheReferences();
                }
                // A vampire already in a town should wake in that town's cemetery
                // before considering the tavern. No remote graveyard dungeon travel.
                if (exteriorReady && IsRespawningPlayerVampire() && IsTownOrCity(deathLocation) &&
                    TryPlaceAtTownGraveyard(deathLocation, "current-town-graveyard"))
                {
                    moved = true;
                    buildingLabel = "town-graveyard";
                }
                if (!moved)
                    moved = exteriorReady && TryEnterPreferredTownRespawnBuilding(deathLocation, out buildingLabel);
                if (moved)
                {
                    enteredSanctuary = true;
                    sanctuaryBuildingLabel = buildingLabel;
                    Debug.Log("[MPRespawn] Respawned inside town " + buildingLabel + ". reason=" + reason);
                    yield return WaitForTransitionSettle();
                    if (IsTavernRespawnLabel(buildingLabel))
                        yield return MoveRespawnedTavernPlayerToRestMarkerRoutine("town-tavern");
                }
            }

            if (!moved && !diedInsideInterior && hasDeathLocation &&
                !IsTownOrCity(deathLocation) && LocationHasDungeon(deathLocation))
            {
                // Only non-town dungeon locations use this exterior rule.
                RespawnMoveResult fastTravelResult = new RespawnMoveResult();
                yield return RespawnAtLocationFastTravelRoutine(deathLocation, "exterior-dungeon-location-fast-travel", fastTravelResult);
                moved = fastTravelResult.Moved;
                if (moved)
                    yield return WaitForTransitionSettle();
            }

            if (!moved && hasDeathLocation)
            {
                // Generic current-location fallback: use the same kind of start marker fast travel uses.
                RespawnMoveResult fastTravelResult = new RespawnMoveResult();
                yield return RespawnAtLocationFastTravelRoutine(deathLocation, "generic-location-fast-travel", fastTravelResult);
                moved = fastTravelResult.Moved;
                if (moved)
                    yield return WaitForTransitionSettle();
            }

            if (!moved)
            {
                // Emergency wilderness fallback: do not use the exact same position if possible.
                moved = TryRespawnAtRandomOffsetFromLastSafeExterior();
            }

            if (!moved)
                Debug.LogWarning("[MPRespawn] No respawn movement path succeeded; restoring health in-place. reason=" + reason);

            CacheReferences();

            bool graveyardRespawn = enteredSanctuary && moved && IsGraveyardRespawnLabel(sanctuaryBuildingLabel);
            string healingMessage = graveyardRespawn
                ? "You awaken among the gravestones, battered but still alive."
                : null;
            // The same optional healing fee applies to a successful graveyard, temple,
            // or tavern sanctuary respawn. Non-sanctuary fallbacks and teammate revives
            // remain free. Without enough gold, recovery is limited to 10% health.
            if (enteredSanctuary && moved && OptionsMultiplayer.sanctuaryHealingFeeEnabled &&
                playerEntity != null)
            {
                int level = Mathf.Clamp(playerEntity.Level, 1, 100);
                int fee = level * Mathf.Clamp(OptionsMultiplayer.sanctuaryGoldPerLevel, 10, 1000);
                bool paid = false;
                if (playerEntity.GetGoldAmount() >= fee)
                {
                    int unpaid = playerEntity.DeductGoldAmount(fee);
                    paid = unpaid == 0;
                    if (!paid)
                        Debug.LogWarning("[MPRespawn] Incomplete healing/burial fee deduction: " + unpaid + " gold remained.");
                }

                if (!paid)
                    restoreHealth = Mathf.Clamp(Mathf.CeilToInt(playerEntity.MaxHealth * 0.10f), 1, playerEntity.MaxHealth);

                healingMessage = graveyardRespawn
                    ? CreateGraveyardCareMessage(paid, fee)
                    : CreateSanctuaryCareMessage(IsTavernRespawnLabel(sanctuaryBuildingLabel), paid, fee);
            }

            // Some transitions or collision correction can disturb vitals. Re-apply the
            // exact recovery values once so travel/transition code cannot silently fill fatigue.
            if (playerEntity != null)
            {
                playerEntity.SetHealth(restoreHealth, true);
                playerEntity.SetFatigue(restoreFatigue, true);
            }

            if (playerDeath != null)
                playerDeath.ClearDeathAnimation();

            if (InputManager.Instance != null)
                InputManager.Instance.IsPaused = false;

            try
            {
                global::PlayerMultiplayer pm = global::PlayerMultiplayer.GetLocalPlayer();
                if (pm != null)
                {
                    pm.ReportLocalLifeState(global::PlayerMultiplayer.MultiplayerLifeState.Alive, "respawn-complete-" + reason);
                    pm.ForceSyncLocalPlayerHealthToMPNow("respawn-complete-" + reason);
                }
            }
            catch { }

            ForcePositionSync("mp-respawn-" + reason);
            if (!string.IsNullOrEmpty(healingMessage))
            {
                // The player is already alive and safely placed before opening a popup.
                yield return null;
                DaggerfallUI.MessageBox(healingMessage);
            }

            if (positionRefreshCoroutine != null)
                StopCoroutine(positionRefreshCoroutine);
            positionRefreshCoroutine = StartCoroutine(ForcePositionSyncForASecond(serial));

            respawnInProgress = false;
            respawnCoroutine = null;
        }

        private void ClearTemporaryLethalEffectsForFullRespawn(string reason)
        {
            EntityEffectManager effectManager = null;
            if (GameManager.Instance != null && GameManager.Instance.PlayerObject != null)
                effectManager = GameManager.Instance.PlayerObject.GetComponent<EntityEffectManager>();

            if (effectManager == null)
            {
                Debug.LogWarning("[MPRespawn] Cannot clear ordinary disease/poison effects: PlayerEffectManager is missing.");
                return;
            }

            int removedClassicDiseases = effectManager.CureAllClassicDiseases(
                "mp-full-respawn-" + (reason ?? string.Empty));
            int removedPoisons = effectManager.PoisonCount;
            effectManager.CureAllPoisons();

            Debug.Log(
                "[MPRespawn] Cleared temporary lethal effects before full respawn. reason=" + reason +
                " classicDiseases=" + removedClassicDiseases +
                " poisons=" + removedPoisons +
                " specialInfectionsPreserved=true");
        }

        private IEnumerator WaitForTransitionSettle()
        {
            float wait = Mathf.Max(0.05f, transitionSettleSeconds);
            float endAt = Time.realtimeSinceStartup + wait;
            while (Time.realtimeSinceStartup < endAt)
                yield return null;
        }

        private int GetRespawnHealth()
        {
            int maxHealth = 1;
            if (playerEntity != null)
                maxHealth = Mathf.Max(1, playerEntity.MaxHealth);

            return Mathf.Clamp(Mathf.CeilToInt(maxHealth *
                (Mathf.Clamp(OptionsMultiplayer.respawnHealthPercent, 10, 50) / 100f)), 1, maxHealth);
        }

        private int GetRecoveryFatigue(int minimumPercent)
        {
            if (playerEntity == null)
                return 1;

            int maxFatigue = Mathf.Max(1, playerEntity.MaxFatigue);
            int currentFatigue = Mathf.Clamp(playerEntity.CurrentFatigue, 0, maxFatigue);
            int fatigueFloor = Mathf.Clamp(Mathf.CeilToInt(maxFatigue *
                (Mathf.Clamp(minimumPercent, 10, 50) / 100f)), 1, maxFatigue);

            // Never reduce fatigue as part of revive/respawn. Only raise it to the
            // configured minimum when the player was below that threshold.
            return Mathf.Max(currentFatigue, fatigueFloor);
        }

        private bool TryRespawnInsideCurrentDungeon()
        {
            CacheReferences();

            if (playerEnterExit == null || !playerEnterExit.IsPlayerInsideDungeon)
                return false;

            if (playerEnterExit.Dungeon == null)
                return false;

            try
            {
                playerEnterExit.MovePlayerToDungeonStart();
                Debug.Log("[MPRespawn] Respawned inside current live dungeon at StartMarker.");
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MPRespawn] MovePlayerToDungeonStart failed, will try exterior fallback. error=" + ex.Message);
                return false;
            }
        }

        private bool TryRespawnOutsideCurrentDungeonFallback(DFLocation fallbackLocation)
        {
            DaggerfallDungeon dungeon = null;
            if (playerEnterExit != null)
                dungeon = playerEnterExit.Dungeon;

            DFLocation dungeonLocation = fallbackLocation;
            bool hasLocation = dungeonLocation.Loaded;

            if (dungeon != null)
            {
                try
                {
                    if (dungeon.Summary.LocationData.Loaded)
                    {
                        dungeonLocation = dungeon.Summary.LocationData;
                        hasLocation = true;
                    }
                    else if (!string.IsNullOrEmpty(dungeon.Summary.RegionName) && !string.IsNullOrEmpty(dungeon.Summary.LocationName))
                    {
                        DFLocation loaded;
                        if (DaggerfallUnity.Instance.ContentReader.GetLocation(dungeon.Summary.RegionName, dungeon.Summary.LocationName, out loaded))
                        {
                            dungeonLocation = loaded;
                            hasLocation = true;
                        }
                    }
                }
                catch { }
            }

            // If the live dungeon is gone/invalid, leave to the dungeon location's normal
            // fast-travel/start-marker point rather than forcing the physical dungeon door.
            if (hasLocation && TryRespawnAtLocationFastTravel(dungeonLocation, "inside-dungeon-invalid-fallback-fast-travel"))
                return true;

            return TryEnsureExterior("inside-dungeon-no-location");
        }

        private bool TryRespawnAtDungeonExterior(DFLocation location, string reason)
        {
            // Kept as a compatibility helper for any older call-sites. For respawn, a dungeon
            // exterior should use the same coarse location fast-travel/start-marker placement
            // as the map travel point, not the exact physical dungeon entrance door.
            return TryRespawnAtLocationFastTravel(location, "dungeon-location-fast-travel-" + reason);
        }

        /// <summary>
        /// Find a temple then tavern (non-vampire), or town graveyard then tavern
        /// (vampire), within each settlement in distance order. Prefer the player's
        /// own town when possible, without loading every town's scene.
        /// Never search remote standalone graveyard dungeons as vampire sanctuaries.
        /// </summary>
        private IEnumerator RespawnAtNearestSanctuaryRoutine(RespawnMoveResult result,
            Action<string> onBuildingEntered, DFLocation deathLocation)
        {
            if (result != null) result.Moved = false;
            CacheReferences();
            if (streamingWorld == null || playerGPS == null)
                yield break;

            bool vampire = IsRespawningPlayerVampire();
            if (IsTownOrCity(deathLocation) && TryEnsureExterior("sanctuary-current-town"))
            {
                // TransitionExterior can finish its object cleanup next frame.
                yield return null;
                CacheReferences();
                if (vampire && TryPlaceAtTownGraveyard(deathLocation, "vampire-current-town"))
                {
                    if (result != null) result.Moved = true;
                    if (onBuildingEntered != null) onBuildingEntered("town-graveyard");
                    yield break;
                }

                // Check this town's preferred option before moving to another town:
                // temple then tavern for mortals; graveyard then tavern for vampires.
                string localLabel;
                if (TryEnterPreferredTownRespawnBuilding(deathLocation, out localLabel))
                {
                    if (result != null) result.Moved = true;
                    if (onBuildingEntered != null) onBuildingEntered(localLabel);
                    yield break;
                }
            }

            // Cache only region map-table metadata; constructing locations is deferred.
            // A cancelled respawn can safely restart indexing on the next attempt.
            if (!sanctuaryMapIndexComplete)
            {
                sanctuaryMapIndex.Clear();
                var map = DaggerfallUnity.Instance.ContentReader.MapFileReader;
                for (int region = 0; region < map.RegionCount; region++)
                {
                    try
                    {
                        DFRegion regionData = map.GetRegion(region);
                        if (regionData.MapTable != null)
                        {
                            for (int index = 0; index < regionData.LocationCount; index++)
                            {
                                var entry = regionData.MapTable[index];
                                var type = entry.LocationType;
                                if (type != DFRegion.LocationTypes.TownCity &&
                                    type != DFRegion.LocationTypes.TownVillage &&
                                    type != DFRegion.LocationTypes.TownHamlet &&
                                    type != DFRegion.LocationTypes.ReligionTemple &&
                                    type != DFRegion.LocationTypes.ReligionCult &&
                                    type != DFRegion.LocationTypes.Tavern)
                                    continue;
                                DFPosition pixel = MapsFile.LongitudeLatitudeToMapPixel((int)entry.Longitude, entry.Latitude);
                                DFPosition world = MapsFile.MapPixelToWorldCoord(pixel.X, pixel.Y);
                                sanctuaryMapIndex.Add(new SanctuarySite {
                                    regionIndex = region, locationIndex = index,
                                    worldX = world.X, worldZ = world.Y, locationType = type,
                                });
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning("[MPRespawn] Sanctuary map metadata region " + region + ": " + ex.Message);
                    }
                    if ((region & 3) == 3) yield return null;
                }
                sanctuaryMapIndexComplete = true;
                Debug.Log("[MPRespawn] Sanctuary metadata indexed " + sanctuaryMapIndex.Count + " candidate settlements.");
            }
            if (sanctuaryMapIndex.Count == 0)
                yield break;

            int originX = playerGPS.WorldX, originZ = playerGPS.WorldZ;
            global::PlayerMultiplayer local = global::PlayerMultiplayer.GetLocalPlayer();
            PositionMultiplayer position = local != null ? local.GetComponent<PositionMultiplayer>() : null;
            if (position != null && position.x > 0 && position.z > 0)
            {
                originX = position.x;
                originZ = position.z;
            }
            // Copy metadata, since sorting the static index would scramble other callers.
            var sorted = new List<SanctuarySite>(sanctuaryMapIndex);
            for (int i = 0; i < sorted.Count; i++)
            {
                long dx = (long)sorted[i].worldX - originX;
                long dz = (long)sorted[i].worldZ - originZ;
                sorted[i].distanceSquared = dx * dx + dz * dz;
            }
            sorted.Sort((a, b) => a.distanceSquared.CompareTo(b.distanceSquared));

            var mapReader = DaggerfallUnity.Instance.ContentReader.MapFileReader;
            // One distance-ordered pass for both player types. Per location, the
            // building-entry routine already tries temple before tavern for mortals,
            // and tavern only for vampires (after their cemetery check below).
            // Preserve the old two-pass non-vampire search budget, but do not force
            // players past a nearer inn just to find a temple in a distant town.
            int maxInspections = MaxSanctuaryBuildingChecksPerType * (vampire ? 1 : 2);
            int maxLocationReads = MaxSanctuaryLocationReadsPerType * (vampire ? 1 : 2);
            int inspections = 0;
            int locationsRead = 0;
            foreach (SanctuarySite site in sorted)
            {
                if (inspections >= maxInspections || locationsRead >= maxLocationReads) break;
                locationsRead++;
                // Reading many distant location records can take time. Spread the
                // rare broad searches over frames instead of producing a long hitch.
                if ((locationsRead & 7) == 0) yield return null;
                // Both temple and tavern can qualify for mortals. Vampires only
                // seek a tavern if the current site's graveyard is unavailable.
                DFLocation location;
                try { location = mapReader.GetLocation(site.regionIndex, site.locationIndex); }
                catch (Exception ex)
                {
                    Debug.LogWarning("[MPRespawn] Sanctuary map location load failed: " + ex.Message);
                    continue;
                }
                if (!location.Loaded) continue;

                // A town GRVE block is an outdoor vampire destination, even if
                // the town's building-list header contains no tavern. Consider it
                // BEFORE the tavern of this same town, not before all taverns in
                // every other town. Standalone graveyard locations are not indexed.
                int graveX, graveY;
                if (vampire && IsTownOrCity(location) &&
                    TryFindTownGraveyardBlock(location, out graveX, out graveY))
                {
                    inspections++;
                    RespawnMoveResult graveyardMove = new RespawnMoveResult();
                    yield return RespawnAtLocationFastTravelRoutine(location, "nearest-town-graveyard", graveyardMove);
                    if (graveyardMove.Moved)
                    {
                        // The location has finished streaming; probe real colliders
                        // rather than trusting a guessed map-block centre.
                        yield return null;
                        if (TryPlaceAtTownGraveyard(location, "nearest-town-graveyard"))
                        {
                            if (result != null) result.Moved = true;
                            if (onBuildingEntered != null) onBuildingEntered("town-graveyard");
                            Debug.Log("[MPRespawn] Vampire respawned at town graveyard: " +
                                location.Name + " region=" + location.RegionName);
                            yield break;
                        }
                    }
                    // If the graveyard cannot be reached safely, try the same
                    // town's tavern below instead of accepting an unsafe point.
                }

                // Cheap MAPS.BSA header check for either acceptable building type.
                // ReligionTemple/Cult and Tavern site classifications still get
                // verified even when their building-list headers are incomplete.
                bool listed = false;
                if (location.Exterior.Buildings != null)
                {
                    foreach (var building in location.Exterior.Buildings)
                    {
                        if (building.BuildingType == DFLocation.BuildingTypes.Tavern ||
                            (!vampire && building.BuildingType == DFLocation.BuildingTypes.Temple))
                        {
                            listed = true;
                            break;
                        }
                    }
                }
                if (!listed && !(site.locationType == DFRegion.LocationTypes.Tavern ||
                    (!vampire && (site.locationType == DFRegion.LocationTypes.ReligionTemple ||
                                  site.locationType == DFRegion.LocationTypes.ReligionCult))))
                    continue;
                inspections++;
                bool verified = false;
                try
                {
                    DFBlock[] blocks = RMBLayout.GetLocationBuildingData(location);
                    int width = location.Exterior.ExteriorData.Width;
                    for (int i = 0; i < blocks.Length; i++)
                    {
                        BuildingSummary[] buildings = RMBLayout.GetBuildingData(blocks[i], i % width, i / width);
                        for (int b = 0; b < buildings.Length; b++)
                        {
                            if ((buildings[b].BuildingType != DFLocation.BuildingTypes.Tavern &&
                                 (vampire || buildings[b].BuildingType != DFLocation.BuildingTypes.Temple)) ||
                                buildings[b].FactionId == FightersGuildFactionId ||
                                buildings[b].FactionId == (int)FactionFile.FactionIDs.Fighter_Trainers)
                                continue;
                            verified = true;
                            break;
                        }
                        if (verified) break;
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[MPRespawn] Sanctuary building data failed for " + location.Name + ": " + ex.Message);
                }
                if (!verified) continue;

                RespawnMoveResult moved = new RespawnMoveResult();
                yield return RespawnAtLocationFastTravelRoutine(location, "nearest-sanctuary", moved);
                if (!moved.Moved) continue;
                // Teleport streaming may complete before the building directory exists.
                yield return null;
                string buildingLabel;
                if (TryEnterPreferredTownRespawnBuilding(location, out buildingLabel))
                {
                    if (result != null) result.Moved = true;
                    if (onBuildingEntered != null) onBuildingEntered(buildingLabel);
                    Debug.Log("[MPRespawn] Nearest sanctuary entered: " + location.Name +
                        " region=" + location.RegionName + " building=" + buildingLabel);
                    yield break;
                }
                Debug.LogWarning("[MPRespawn] Verified sanctuary had no usable door: " + location.Name + ". Trying next.");
                yield return null;
            }
            Debug.LogWarning("[MPRespawn] No enterable sanctuary found; using fee-free exterior fallback.");
        }

        private bool TryRespawnAtLocationFastTravel(DFLocation location, string reason)
        {
            // Compatibility helper for old call-sites. The respawn routine should use
            // RespawnAtLocationFastTravelRoutine() so it can wait for the location object
            // before clearing death. This fallback only arms vanilla auto-reposition.
            if (!location.Loaded)
                return false;

            try
            {
                DFPosition mapPixel = MapsFile.LongitudeLatitudeToMapPixel((int)location.MapTableData.Longitude, location.MapTableData.Latitude);
                DFPosition worldPos = MapsFile.MapPixelToWorldCoord(mapPixel.X, mapPixel.Y);

                if (streamingWorld != null)
                    streamingWorld.SetAutoReposition(StreamingWorld.RepositionMethods.RandomStartMarker, Vector3.zero);

                return TryRespawnPlayerWorldCoordinates(worldPos.X, worldPos.Y, false, true, reason);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MPRespawn] Location fast-travel compatibility respawn failed. reason=" + reason + " error=" + ex.Message);
                return false;
            }
        }

        private IEnumerator RespawnAtLocationFastTravelRoutine(DFLocation location, string reason, RespawnMoveResult result)
        {
            if (result != null)
                result.Moved = false;

            if (!location.Loaded)
                yield break;

            // Generic fallback can be reached from an interior or a failed building entry.
            // StreamingWorld teleport alone does not switch the active scene to exterior.
            if (!TryEnsureExterior(reason + "-leave-building"))
                yield break;

            DFPosition mapPixel;
            try
            {
                mapPixel = MapsFile.LongitudeLatitudeToMapPixel((int)location.MapTableData.Longitude, location.MapTableData.Latitude);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MPRespawn] Could not compute map pixel for location fast-travel respawn. reason=" + reason + " error=" + ex.Message);
                yield break;
            }

            // Important: do not call PlayerEnterExit.RespawnPlayer(... forceReposition=false) here.
            // In exterior/town fallback cases it can leave the player at local terrain 0/0 before
            // StreamingWorld has fully rebuilt the destination location. Instead, move the GPS/world
            // to the target map pixel only, then wait until terrain + location + markers are ready,
            // and finally apply the fast-travel placement ourselves.
            if (!TryTeleportStreamingWorldToMapPixel(mapPixel.X, mapPixel.Y, reason + "-map-pixel"))
                yield break;

            if (streamingWorld != null)
                streamingWorld.SetAutoReposition(StreamingWorld.RepositionMethods.None, Vector3.zero);

            bool placed = false;
            float timeoutAt = Time.realtimeSinceStartup + 8.0f;
            while (Time.realtimeSinceStartup < timeoutAt)
            {
                CacheReferences();

                if (playerEnterExit != null && playerEnterExit.IsPlayerInside)
                    break;

                if (streamingWorld != null && IsStreamingWorldAtMapPixel(mapPixel.X, mapPixel.Y))
                {
                    GameObject terrainObject = streamingWorld.GetTerrainFromPixel(mapPixel.X, mapPixel.Y);
                    DaggerfallLocation currentLocation = streamingWorld.GetPlayerLocationObject();

                    if (terrainObject != null && IsMatchingLocation(currentLocation, location))
                    {
                        if (TryPlacePlayerAtCurrentLocationFastTravel(currentLocation, mapPixel.X, mapPixel.Y, reason))
                        {
                            // RepositionPlayer can fail silently if terrain data is not ready yet.
                            // Validate the actual final position before accepting this respawn path.
                            yield return null;
                            CacheReferences();
                            if (!IsPlayerNearTerrainOrigin())
                            {
                                placed = true;
                                break;
                            }
                        }
                    }
                }

                yield return null;
            }

            if (placed)
            {
                Debug.Log("[MPRespawn] Completed validated location fast-travel respawn. reason=" + reason +
                    " mapPixel=" + mapPixel.X + "/" + mapPixel.Y +
                    " final=" + playerTransform.position + " insideDungeon=" + playerEnterExit.IsPlayerInsideDungeon);
                if (result != null)
                    result.Moved = true;
            }
            else
            {
                Debug.LogWarning("[MPRespawn] Location fast-travel placement timed out or stayed at terrain origin; allowing later fallback. reason=" + reason);
            }
        }

        private bool TryTeleportStreamingWorldToMapPixel(int mapPixelX, int mapPixelY, string reason)
        {
            CacheReferences();
            if (streamingWorld == null)
                return false;

            try
            {
                streamingWorld.TeleportToCoordinates(mapPixelX, mapPixelY, StreamingWorld.RepositionMethods.None);
                streamingWorld.SetAutoReposition(StreamingWorld.RepositionMethods.None, Vector3.zero);
                Debug.Log("[MPRespawn] Teleported StreamingWorld to map pixel " + mapPixelX + "/" + mapPixelY + " without auto-origin reposition. reason=" + reason);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MPRespawn] StreamingWorld map-pixel teleport failed. reason=" + reason + " error=" + ex.Message);
                return false;
            }
        }

        private bool TryPlacePlayerAtCurrentLocationFastTravel(DaggerfallLocation currentLocation, int mapPixelX, int mapPixelY, string reason)
        {
            if (currentLocation == null)
                return false;

            try
            {
                int width = currentLocation.Summary.BlockWidth;
                int height = currentLocation.Summary.BlockHeight;
                DFPosition tilePos = TerrainHelper.GetLocationTerrainTileOrigin(currentLocation.Summary.LegacyLocation);
                Vector3 origin = new Vector3(tilePos.X * RMBLayout.RMBTileSide, 2.0f * MeshReader.GlobalScale, tilePos.Y * RMBLayout.RMBTileSide);

                bool useNearestStartMarker =
                    currentLocation.Summary.LocationType == DFRegion.LocationTypes.TownCity ||
                    currentLocation.Summary.LocationType == DFRegion.LocationTypes.HomeYourShips;
                bool grounded = currentLocation.Summary.LocationType != DFRegion.LocationTypes.HomeYourShips;

                Vector3 targetPosition;
                if (TryChooseFastTravelPosition(currentLocation, origin, width, height, useNearestStartMarker, out targetPosition))
                {
                    if (TryInvokeStreamingWorldRepositionPlayer(mapPixelX, mapPixelY, targetPosition, grounded, reason))
                    {
                        Debug.Log("[MPRespawn] Applied manual fast-travel location placement. reason=" + reason + " target=" + targetPosition);
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MPRespawn] Manual fast-travel placement failed. reason=" + reason + " error=" + ex.Message);
            }

            return false;
        }

        private bool TryChooseFastTravelPosition(DaggerfallLocation dfLocation, Vector3 origin, int mapWidth, int mapHeight, bool useNearestStartMarker, out Vector3 targetPosition)
        {
            targetPosition = Vector3.zero;
            if (dfLocation == null)
                return false;

            float halfWidth = (float)mapWidth * 0.5f * RMBLayout.RMBSide;
            float halfHeight = (float)mapHeight * 0.5f * RMBLayout.RMBSide;
            Vector3 centre = origin + new Vector3(halfWidth, 0, halfHeight);
            float extraDistance = RMBLayout.RMBSide * 0.1f;

            // Pick a side like StreamingWorld.PositionPlayerToLocation() does, then optionally
            // snap to the nearest start marker for towns/cities. This reproduces the fast-travel
            // style placement without letting vanilla fall back to local terrain 0/0.
            int side = UnityEngine.Random.Range(0, 4);
            targetPosition = centre;

            PlayerMouseLook mouseLook = null;
            if (GameManager.Instance != null)
                mouseLook = GameManager.Instance.PlayerMouseLook;

            switch (side)
            {
                case 0: // North
                    targetPosition += new Vector3(0, 0, (halfHeight + extraDistance));
                    if (mouseLook != null) mouseLook.SetFacing(180, 0);
                    break;
                case 1: // South
                    targetPosition += new Vector3(0, 0, -(halfHeight + extraDistance));
                    if (mouseLook != null) mouseLook.SetFacing(0, 0);
                    break;
                case 2: // East
                    targetPosition += new Vector3((halfWidth + extraDistance), 0, 0);
                    if (mouseLook != null) mouseLook.SetFacing(270, 0);
                    break;
                case 3: // West
                default:
                    targetPosition += new Vector3(-(halfWidth + extraDistance), 0, 0);
                    if (mouseLook != null) mouseLook.SetFacing(90, 0);
                    break;
            }

            if (useNearestStartMarker && dfLocation.StartMarkers != null && dfLocation.StartMarkers.Length > 0)
            {
                float smallestDistance = float.MaxValue;
                int closestMarker = -1;
                GameObject[] startMarkers = dfLocation.StartMarkers;
                for (int i = 0; i < startMarkers.Length; i++)
                {
                    if (startMarkers[i] == null)
                        continue;

                    float distance = Vector3.Distance(targetPosition, startMarkers[i].transform.position);
                    if (distance < smallestDistance)
                    {
                        smallestDistance = distance;
                        closestMarker = i;
                    }
                }

                if (closestMarker != -1)
                    targetPosition = startMarkers[closestMarker].transform.position;
            }

            return true;
        }

        private bool TryInvokeStreamingWorldRepositionPlayer(int mapPixelX, int mapPixelY, Vector3 position, bool grounded, string reason)
        {
            if (streamingWorld == null)
                return false;

            try
            {
                MethodInfo method = typeof(StreamingWorld).GetMethod(
                    "RepositionPlayer",
                    BindingFlags.Instance | BindingFlags.NonPublic,
                    null,
                    new Type[] { typeof(int), typeof(int), typeof(Vector3), typeof(bool) },
                    null);

                if (method == null)
                    return false;

                method.Invoke(streamingWorld, new object[] { mapPixelX, mapPixelY, position, grounded });
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MPRespawn] Could not invoke StreamingWorld.RepositionPlayer. reason=" + reason + " error=" + ex.Message);
                return false;
            }
        }

        private bool TryInvokeStreamingWorldPositionPlayerToLocation(string reason)
        {
            if (streamingWorld == null)
                return false;

            try
            {
                MethodInfo method = typeof(StreamingWorld).GetMethod(
                    "PositionPlayerToLocation",
                    BindingFlags.Instance | BindingFlags.NonPublic,
                    null,
                    Type.EmptyTypes,
                    null);

                if (method == null)
                    return false;

                method.Invoke(streamingWorld, null);
                Debug.Log("[MPRespawn] Applied StreamingWorld RandomStartMarker placement. reason=" + reason);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MPRespawn] Could not apply StreamingWorld location placement. reason=" + reason + " error=" + ex.Message);
                return false;
            }
        }

        private bool IsStreamingWorldAtMapPixel(int mapPixelX, int mapPixelY)
        {
            if (streamingWorld == null)
                return false;

            return streamingWorld.MapPixelX == mapPixelX && streamingWorld.MapPixelY == mapPixelY;
        }

        private bool IsMatchingLocation(DaggerfallLocation currentLocation, DFLocation expectedLocation)
        {
            if (currentLocation == null || !expectedLocation.Loaded)
                return false;

            try
            {
                // GetPlayerLocationObject() should already be the current location, but compare
                // names when possible so an old location object from the previous map pixel does
                // not prematurely trigger PositionPlayerToLocation().
                string currentName = currentLocation.Summary.LocationName;
                string expectedName = expectedLocation.Name;

                if (!string.IsNullOrEmpty(currentName) && !string.IsNullOrEmpty(expectedName))
                    return string.Equals(currentName, expectedName, StringComparison.OrdinalIgnoreCase);
            }
            catch { }

            // If name fields are not available in this DFU version, accepting a non-null
            // player location object after the map pixel has switched is still safer than
            // applying placement immediately before locations have loaded.
            return true;
        }

        private bool IsPlayerNearTerrainOrigin()
        {
            CacheReferences();
            if (playerTransform == null)
                return true;

            Vector3 pos = playerTransform.position;
            return Mathf.Abs(pos.x) < 2f && Mathf.Abs(pos.z) < 2f;
        }

        private bool TryRespawnPlayerWorldCoordinates(int worldX, int worldZ, bool insideDungeon, bool forceReposition, string reason)
        {
            CacheReferences();
            if (playerEnterExit == null)
                return false;

            try
            {
                playerEnterExit.RespawnPlayer(worldX, worldZ, insideDungeon, forceReposition);
                Debug.Log("[MPRespawn] RespawnPlayer world=" + worldX + "/" + worldZ + " insideDungeon=" + insideDungeon + " forceReposition=" + forceReposition + " reason=" + reason);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MPRespawn] RespawnPlayer failed. reason=" + reason + " error=" + ex.Message);
                return false;
            }
        }

        private bool TryEnsureExterior(string reason)
        {
            CacheReferences();

            if (playerEnterExit == null)
                return false;

            if (!playerEnterExit.IsPlayerInside)
                return true;

            try
            {
                // Complete the scene switch now; a faded coroutine could still be pending
                // when respawn enters its destination building.
                // TransitionExterior only exits buildings: it returns without doing anything
                // in a dungeon. Use the dungeon-specific path before any exterior placement.
                if (playerEnterExit.IsPlayerInsideDungeon)
                    playerEnterExit.TransitionDungeonExterior(false);
                else
                    playerEnterExit.TransitionExterior(false);
                if (playerEnterExit.IsPlayerInside || playerEnterExit.IsPlayerInsideDungeon)
                {
                    Debug.LogWarning("[MPRespawn] Exterior transition did not complete. reason=" + reason);
                    return false;
                }
                Debug.Log("[MPRespawn] Transitioned to exterior. reason=" + reason);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MPRespawn] TransitionExterior failed. reason=" + reason + " error=" + ex.Message);
                return false;
            }
        }

        // Town graveyard blocks are exterior RMB blocks (GRVE*.RMB), not
        // BuildingTypes and not the region's standalone Graveyard location type.
        private bool TryFindTownGraveyardBlock(DFLocation location, out int blockX, out int blockY)
        {
            blockX = blockY = -1;
            if (!IsTownOrCity(location)) return false;
            DFLocation.ExteriorData exterior = location.Exterior.ExteriorData;
            int width = exterior.Width;
            int height = exterior.Height;
            string[] blockNames = exterior.BlockNames;
            if (width <= 0 || height <= 0 || blockNames == null) return false;
            int count = Mathf.Min(blockNames.Length, width * height);
            for (int i = 0; i < count; i++)
            {
                string name = blockNames[i];
                if (string.IsNullOrEmpty(name) || !name.StartsWith("GRVE", StringComparison.OrdinalIgnoreCase))
                    continue;
                // Accept decorative cemetery RMBs as well as ones with a crypt.
                // Resolve the filename against the installed block archive, so a
                // missing/replaced GRVE does not become an imaginary destination.
                try
                {
                    string resolved = DaggerfallUnity.Instance.ContentReader.BlockFileReader.CheckName(name);
                    if (string.IsNullOrEmpty(resolved) ||
                        !resolved.StartsWith("GRVE", StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[MPRespawn] Graveyard block validation failed: " + ex.Message);
                    continue;
                }
                blockX = i % width;
                blockY = i / width;
                return true;
            }
            return false;
        }

        private bool TryPlaceAtTownGraveyard(DFLocation expectedLocation, string reason)
        {
            CacheReferences();
            if (!IsTownOrCity(expectedLocation) || streamingWorld == null || playerTransform == null ||
                playerEnterExit == null || playerEnterExit.IsPlayerInside)
                return false;

            // StreamingWorld.currentPlayerLocationObject is already a DaggerfallLocation.
            DaggerfallLocation currentLocation = streamingWorld.currentPlayerLocationObject;
            if (currentLocation == null || currentLocation.Summary.MapID != expectedLocation.MapTableData.MapId)
                return false;

            // Use the actual streamed layout when possible (including patched RMBs).
            DFLocation liveData = currentLocation.Summary.LegacyLocation;
            if (!liveData.Loaded) liveData = expectedLocation;
            int blockX, blockY;
            if (!TryFindTownGraveyardBlock(liveData, out blockX, out blockY))
                return false;

            try
            {
                // Same SW location origin and x/y RMB ordering used by
                // DaggerfallLocation.LayoutLocation and StreamingWorld fast travel.
                DFPosition tile = TerrainHelper.GetLocationTerrainTileOrigin(liveData);
                Vector3 sw = new Vector3(tile.X * RMBLayout.RMBTileSide, 0f,
                    tile.Y * RMBLayout.RMBTileSide);
                float side = RMBLayout.RMBSide;
                float baseX = sw.x + blockX * side;
                float baseZ = sw.z + blockY * side;
                float rayY = Mathf.Max(playerTransform.position.y, currentLocation.transform.position.y) + 180f;

                CharacterController controller = playerTransform.GetComponent<CharacterController>();
                float height = controller != null ? Mathf.Max(1f, controller.height) : 1.8f;
                float radius = controller != null ? Mathf.Max(0.15f, controller.radius) : 0.4f;
                // Check a handful of positions around paths/open areas, not just the
                // block centre (which may be a tomb, wall, or grave decoration).
                Vector2[] probes = {
                    new Vector2(0.5f, 0.18f), new Vector2(0.18f, 0.5f),
                    new Vector2(0.82f, 0.5f), new Vector2(0.5f, 0.82f),
                    new Vector2(0.30f, 0.30f), new Vector2(0.70f, 0.30f),
                    new Vector2(0.30f, 0.70f), new Vector2(0.70f, 0.70f),
                    new Vector2(0.5f, 0.5f)
                };
                DFPosition pixel = MapsFile.LongitudeLatitudeToMapPixel(
                    (int)liveData.MapTableData.Longitude, (int)liveData.MapTableData.Latitude);
                for (int p = 0; p < probes.Length; p++)
                {
                    Vector3 top = new Vector3(baseX + probes[p].x * side, rayY,
                        baseZ + probes[p].y * side);
                    RaycastHit[] hits = Physics.RaycastAll(top, Vector3.down, 350f, ~0,
                        QueryTriggerInteraction.Ignore);
                    Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
                    for (int h = 0; h < hits.Length; h++)
                    {
                        RaycastHit hit = hits[h];
                        if (hit.collider == null || hit.normal.y < 0.65f ||
                            hit.collider.transform.IsChildOf(playerTransform)) continue;
                        float feetY = hit.point.y + 0.15f;
                        Vector3 bottom = new Vector3(top.x, feetY + radius, top.z);
                        Vector3 capTop = new Vector3(top.x, feetY + height - radius, top.z);
                        Collider[] overlaps = Physics.OverlapCapsule(bottom, capTop, radius * 0.88f,
                            ~0, QueryTriggerInteraction.Ignore);
                        bool blocked = false;
                        foreach (Collider collider in overlaps)
                        {
                            if (collider != null && !collider.transform.IsChildOf(playerTransform))
                            { blocked = true; break; }
                        }
                        if (blocked) continue;
                        Vector3 destination = new Vector3(top.x, feetY + height * 0.5f, top.z);
                        if (!TryInvokeStreamingWorldRepositionPlayer(pixel.X, pixel.Y,
                            destination, false, reason + "-graveyard-block")) continue;
                        // RepositionPlayer silently does nothing when terrain is missing.
                        // Verify that we actually arrived at this block position.
                        Vector3 actual = playerTransform.position;
                        float dx = actual.x - destination.x, dz = actual.z - destination.z;
                        if (dx * dx + dz * dz > 4f) continue;
                        Debug.Log("[MPRespawn] Placed vampire at town GRVE block " +
                            blockX + "/" + blockY + " name=" + liveData.Name +
                            " position=" + actual + " reason=" + reason);
                        return true;
                    }
                }
                Debug.LogWarning("[MPRespawn] GRVE block found in " + liveData.Name +
                    " but no safe outdoor placement; trying tavern instead.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MPRespawn] Town graveyard placement failed: " + ex.Message);
            }
            return false;
        }

        private bool TryEnterPreferredTownRespawnBuilding(DFLocation expectedLocation, out string buildingLabel)
        {
            buildingLabel = string.Empty;
            CacheReferences();

            if (playerEnterExit == null || playerGPS == null || streamingWorld == null)
                return false;

            if (playerEnterExit.IsPlayerInside)
                return false;

            // Building keys are unique only within one location. Obtain the directory
            // from the same object whose doors will be searched, then verify its map ID.
            BuildingDirectory buildingDirectory = streamingWorld.currentPlayerLocationObject != null
                ? streamingWorld.currentPlayerLocationObject.GetComponent<BuildingDirectory>()
                : null;
            if (buildingDirectory == null || !buildingDirectory.LocationData.Loaded ||
                buildingDirectory.MapID != expectedLocation.MapTableData.MapId ||
                !playerGPS.CurrentLocation.Loaded ||
                playerGPS.CurrentLocation.MapTableData.MapId != buildingDirectory.MapID)
            {
                Debug.LogWarning("[MPRespawn] Cannot select building: missing or mismatched location directory. expected=" +
                    expectedLocation.Name + " type=" + expectedLocation.MapTableData.LocationType);
                return false;
            }

            bool isVampire = IsRespawningPlayerVampire();
            Debug.Log("[MPRespawn] Selecting building. location=" + expectedLocation.Name +
                " type=" + expectedLocation.MapTableData.LocationType + " vampire=" + isVampire +
                " temples=" + buildingDirectory.GetBuildingsOfType(DFLocation.BuildingTypes.Temple).Count +
                " taverns=" + buildingDirectory.GetBuildingsOfType(DFLocation.BuildingTypes.Tavern).Count);

            DaggerfallStaticDoors selectedCollection;
            StaticDoor selectedDoor;
            BuildingSummary selectedSummary;

            if (!isVampire && TryFindBuildingDoor(buildingDirectory, DFLocation.BuildingTypes.Temple, out selectedCollection, out selectedDoor, out selectedSummary))
            {
                if (TryTransitionIntoBuilding(selectedCollection, selectedDoor, selectedSummary, "temple/cathedral"))
                {
                    buildingLabel = "temple/cathedral";
                    return true;
                }
                if (!TryEnsureExterior("failed-temple-entry"))
                    return false;
            }

            if (TryFindBuildingDoor(buildingDirectory, DFLocation.BuildingTypes.Tavern, out selectedCollection, out selectedDoor, out selectedSummary))
            {
                if (TryTransitionIntoBuilding(selectedCollection, selectedDoor, selectedSummary, "tavern"))
                {
                    buildingLabel = "tavern";
                    return true;
                }
            }

            Debug.LogWarning("[MPRespawn] No temple or tavern could be entered at " + playerGPS.CurrentLocation.Name + "; using exterior fallback.");
            return false;
        }

        private bool IsRespawningPlayerVampire()
        {
            EntityEffectManager effects = GameManager.Instance != null
                ? GameManager.Instance.PlayerEffectManager : null;
            return effects != null && effects.HasVampirism();
        }

        // Purely cosmetic variants for successful sanctuary entry. There are three
        // temple and two inn variations per payment outcome. No level is shown,
        // and failed entry never calls this method.
        private string CreateSanctuaryCareMessage(bool tavern, bool paid, int fee)
        {
            string gold = fee.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
            // Temples have three variants per outcome; inns have two. All messages
            // are listed verbatim in ALL_RESPAWN_MESSAGES.txt.
            if (!tavern && paid)
            {
                switch (UnityEngine.Random.Range(0, 3))
                {
                    case 0:
                        return "The temple priests tended to your wounds and charged you " + gold + " gold for their services.";
                    case 1:
                        return "You survived thanks to the temple priests' care. Their services cost you " + gold + " gold.";
                    default:
                        return "The temple healers brought you back from the brink of death. Their care cost you " + gold + " gold.";
                }
            }
            if (!tavern)
            {
                switch (UnityEngine.Random.Range(0, 3))
                {
                    case 0:
                        return "The temple priests took pity on you and tended to your wounds, but you still barely feel alive.";
                    case 1:
                        return "The priests offered you what care they could without payment. You're alive, but only just.";
                    default:
                        return "The temple healers treated your wounds without payment. You survived, though you can barely stand.";
                }
            }
            int variant = UnityEngine.Random.Range(0, 2);
            if (paid)
            {
                return variant == 0
                    ? "The innkeeper took you in while you recovered. The room and care cost you " + gold + " gold."
                    : "You survived with the innkeeper's help. Your recovery cost you " + gold + " gold.";
            }
            return variant == 0
                ? "The innkeeper took pity on you and let you rest, but you still barely feel alive."
                : "The innkeeper offered you shelter despite your empty purse. You're alive, but only just.";
        }

        // Vampire cemetery respawn uses the existing optional sanctuary fee.
        // When fees are disabled, retain the original free graveyard message.
        // The "mass grave" describes the recovery narrative, not a separate
        // physical prop or different placement location within the cemetery.
        private string CreateGraveyardCareMessage(bool paid, int fee)
        {
            if (paid)
            {
                string gold = fee.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
                switch (UnityEngine.Random.Range(0, 3))
                {
                    case 0:
                        return "You awaken in a freshly dug grave. Your burial arrangements cost you " + gold + " gold.";
                    case 1:
                        return "Death could not hold you. You rise from your grave, " + gold + " gold poorer.";
                    default:
                        return "You awaken beside a modest tombstone. Your burial cost you " + gold + " gold.";
                }
            }

            switch (UnityEngine.Random.Range(0, 3))
            {
                case 0:
                    return "You awaken in a mass grave among the forgotten dead, barely able to move.";
                case 1:
                    return "Without gold for a proper burial, you were laid in a common grave. You rise with little strength.";
                default:
                    return "You claw your way out of a pauper's grave, weak and barely able to stand.";
            }
        }

        private bool IsGraveyardRespawnLabel(string buildingLabel)
        {
            return !string.IsNullOrEmpty(buildingLabel) &&
                buildingLabel.IndexOf("graveyard", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private bool IsTavernRespawnLabel(string buildingLabel)
        {
            return !string.IsNullOrEmpty(buildingLabel) &&
                   buildingLabel.IndexOf("tavern", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private IEnumerator MoveRespawnedTavernPlayerToRestMarkerRoutine(string reason)
        {
            // Tavern room rentals do not teleport to a special hardcoded object. The tavern UI
            // stores a random InteriorMarkerTypes.Rest marker index as the allocated bed, then
            // the rest window moves PlayerMotor to that marker. For MP respawn, do the same
            // placement only, without creating any rented room or opening tavern UI.
            float timeoutAt = Time.realtimeSinceStartup + 3.0f;

            while (Time.realtimeSinceStartup < timeoutAt)
            {
                CacheReferences();

                if (playerEnterExit != null &&
                    playerEnterExit.IsPlayerInsideBuilding &&
                    playerEnterExit.Interior != null &&
                    (playerEnterExit.IsPlayerInsideTavern || playerEnterExit.BuildingType == DFLocation.BuildingTypes.Tavern))
                {
                    DaggerfallInterior tavernInterior = playerEnterExit.Interior;
                    Vector3[] restMarkers = tavernInterior.FindMarkers(DaggerfallInterior.InteriorMarkerTypes.Rest);
                    if (restMarkers != null && restMarkers.Length > 0)
                    {
                        int markerIndex = UnityEngine.Random.Range(0, restMarkers.Length);
                        Vector3 bedPosition = restMarkers[markerIndex];

                        if (TryMovePlayerTransform(bedPosition, "tavern-rest-marker-" + reason + " index=" + markerIndex))
                        {
                            // This is an intentional move, not a mod's unwanted upward snap.
                            // End the entry guard in the same frame, after movement succeeds.
                            playerEnterExit.CompleteMultiplayerInteriorEntryGuardForRespawn(tavernInterior);
                            try
                            {
                                PlayerMotor motor = GameManager.Instance != null ? GameManager.Instance.PlayerMotor : null;
                                if (motor != null)
                                    motor.FixStanding(0.4f, 0.4f);
                            }
                            catch { }

                            ForcePositionSync("mp-respawn-tavern-rest-marker");
                            Debug.Log("[MPRespawn] Moved tavern respawn to Rest marker index=" + markerIndex + " count=" + restMarkers.Length + " reason=" + reason);
                        }
                        else
                        {
                            Debug.LogWarning("[MPRespawn] Tavern Rest marker found but player move failed. reason=" + reason + " pos=" + bedPosition);
                        }

                        yield break;
                    }

                    Debug.LogWarning("[MPRespawn] Tavern interior loaded but has no Rest markers. Leaving player at tavern entrance. reason=" + reason);
                    yield break;
                }

                yield return null;
            }

            Debug.LogWarning("[MPRespawn] Timed out waiting for tavern interior before Rest marker placement. Leaving player at tavern entrance. reason=" + reason);
        }

        private bool TryFindBuildingDoor(
            BuildingDirectory buildingDirectory,
            DFLocation.BuildingTypes wantedType,
            out DaggerfallStaticDoors selectedCollection,
            out StaticDoor selectedDoor,
            out BuildingSummary selectedSummary)
        {
            selectedCollection = null;
            selectedDoor = default(StaticDoor);
            selectedSummary = default(BuildingSummary);

            if (buildingDirectory == null)
                return false;

            DaggerfallStaticDoors[] doorCollections = buildingDirectory.GetComponentsInChildren<DaggerfallStaticDoors>(true);
            if (doorCollections == null || doorCollections.Length == 0)
                return false;

            float bestDistance = float.MaxValue;
            Vector3 currentPos = playerTransform != null ? playerTransform.position : Vector3.zero;

            for (int c = 0; c < doorCollections.Length; c++)
            {
                DaggerfallStaticDoors collection = doorCollections[c];
                if (collection == null || collection.Doors == null ||
                    collection.GetComponentInParent<BuildingDirectory>() != buildingDirectory)
                    continue;

                for (int i = 0; i < collection.Doors.Length; i++)
                {
                    StaticDoor door = collection.Doors[i];
                    if (door.doorType != DoorTypes.Building)
                        continue;

                    BuildingSummary summary;
                    if (!buildingDirectory.GetBuildingSummary(door.buildingKey, out summary))
                        continue;

                    if (summary.BuildingType != wantedType)
                        continue;

                    // Guildhalls can be classified as Temple. Exclude both guild and trainer
                    // factions for every player before choosing the nearest eligible door.
                    if (summary.FactionId == FightersGuildFactionId ||
                        summary.FactionId == (int)FactionFile.FactionIDs.Fighter_Trainers)
                        continue;

                    Vector3 doorPosition = collection.GetDoorPosition(i);
                    float distance = Vector3.SqrMagnitude(doorPosition - currentPos);
                    if (selectedCollection == null || distance < bestDistance)
                    {
                        bestDistance = distance;
                        selectedCollection = collection;
                        selectedDoor = door;
                        selectedSummary = summary;
                    }
                }
            }

            return selectedCollection != null;
        }

        private bool TryTransitionIntoBuilding(DaggerfallStaticDoors collection, StaticDoor door, BuildingSummary summary, string label)
        {
            CacheReferences();
            if (collection == null || playerEnterExit == null || playerGPS == null ||
                streamingWorld == null || playerEnterExit.IsPlayerInside)
                return false;

            try
            {
                playerGPS.DiscoverBuilding(door.buildingKey);

                PlayerGPS.DiscoveredBuilding discovery;
                if (playerGPS.GetDiscoveredBuilding(door.buildingKey, out discovery))
                    playerEnterExit.BuildingDiscoveryData = discovery;

                playerEnterExit.IsPlayerInsideOpenShop = false;
                playerEnterExit.IsPlayerInsideTavern = summary.BuildingType == DFLocation.BuildingTypes.Tavern;
                playerEnterExit.IsPlayerInsideResidence = false;

                // BuildingTransitionExteriorLogic queues an original-height door placement.
                // This entry supplies its own MP-aware landing, so cancel that pending move
                // before the interior hides the exterior world again.
                streamingWorld.SetAutoReposition(StreamingWorld.RepositionMethods.None, Vector3.zero);
                playerEnterExit.TransitionInterior(collection.transform, door, true, false);
                DaggerfallInterior enteredInterior = playerEnterExit.Interior;
                if (!playerEnterExit.IsPlayerInsideBuilding || enteredInterior == null ||
                    enteredInterior.EntryDoor.buildingKey != door.buildingKey)
                {
                    Debug.LogWarning("[MPRespawn] Building transition did not enter the requested interior. label=" + label + " buildingKey=" + door.buildingKey);
                    return false;
                }
                // A matching key alone does not prove the intended building was loaded.
                // Do not accept a guildhall or other mismatched interior as a temple/tavern.
                bool fightersGuildInterior =
                    enteredInterior.BuildingData.FactionId == FightersGuildFactionId ||
                    enteredInterior.BuildingData.FactionId == (int)FactionFile.FactionIDs.Fighter_Trainers;
                bool holyInterior = enteredInterior.BuildingData.BuildingType == DFLocation.BuildingTypes.Temple ||
                    fightersGuildInterior;
                if (enteredInterior.BuildingData.BuildingType != summary.BuildingType ||
                    fightersGuildInterior || (IsRespawningPlayerVampire() && holyInterior))
                {
                    Debug.LogWarning("[MPRespawn] Rejected respawn interior. expected=" + summary.BuildingType +
                        " actual=" + enteredInterior.BuildingData.BuildingType +
                        " faction=" + enteredInterior.BuildingData.FactionId + " buildingKey=" + door.buildingKey);
                    return false;
                }
                Debug.Log("[MPRespawn] Validated entry into " + label + " buildingKey=" + door.buildingKey +
                    " faction=" + enteredInterior.BuildingData.FactionId);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MPRespawn] Failed to transition into " + label + ". error=" + ex.Message);
                return false;
            }
        }

        private bool TryRespawnAtRandomOffsetFromLastSafeExterior()
        {
            if (!hasLastSafeExteriorPosition)
                return false;

            Vector3 candidate;
            if (TryFindRandomGroundedOffset(lastSafeExteriorPosition, out candidate))
                return TryMovePlayerTransform(candidate, "random-offset-last-safe-exterior");

            return TryMovePlayerTransform(lastSafeExteriorPosition, "last-safe-exterior-emergency");
        }

        private bool TryFindRandomGroundedOffset(Vector3 origin, out Vector3 result)
        {
            result = origin;
            CacheReferences();

            float controllerHeight = 1.8f;
            float controllerRadius = 0.4f;
            if (GameManager.Instance != null && GameManager.Instance.PlayerController != null)
            {
                controllerHeight = Mathf.Max(0.5f, GameManager.Instance.PlayerController.height);
                controllerRadius = Mathf.Max(0.1f, GameManager.Instance.PlayerController.radius);
            }

            for (int i = 0; i < 24; i++)
            {
                Vector2 circle = UnityEngine.Random.insideUnitCircle.normalized * UnityEngine.Random.Range(8f, 24f);
                Vector3 probe = origin + new Vector3(circle.x, 20f, circle.y);

                RaycastHit hit;
                if (!Physics.Raycast(probe, Vector3.down, out hit, 80f))
                    continue;

                Vector3 standing = hit.point + Vector3.up * ((controllerHeight * 0.5f) + 0.15f);
                Vector3 capsuleBottom = standing + Vector3.up * controllerRadius;
                Vector3 capsuleTop = standing + Vector3.up * (controllerHeight - controllerRadius);

                if (Physics.CheckCapsule(capsuleBottom, capsuleTop, controllerRadius, ~0, QueryTriggerInteraction.Ignore))
                    continue;

                result = standing;
                return true;
            }

            return false;
        }

        private bool TryMovePlayerTransform(Vector3 position, string reason)
        {
            CacheReferences();
            if (playerTransform == null)
                return false;

            CharacterController controller = playerTransform.GetComponent<CharacterController>();
            bool controllerWasEnabled = controller != null && controller.enabled;

            try
            {
                if (controller != null)
                    controller.enabled = false;

                playerTransform.position = position;

                if (controller != null)
                    controller.enabled = controllerWasEnabled;

                try
                {
                    if (GameManager.Instance != null && GameManager.Instance.AcrobatMotor != null)
                        GameManager.Instance.AcrobatMotor.ClearFallingDamage();
                }
                catch { }

                Debug.Log("[MPRespawn] Moved PlayerAdvanced transform. reason=" + reason + " pos=" + position);
                return true;
            }
            catch (Exception ex)
            {
                if (controller != null)
                    controller.enabled = controllerWasEnabled;

                Debug.LogWarning("[MPRespawn] Failed to move PlayerAdvanced transform. reason=" + reason + " error=" + ex.Message);
                return false;
            }
        }

        private void UpdateRespawnAnchors()
        {
            if (Time.realtimeSinceStartup < nextAnchorUpdateTime)
                return;

            nextAnchorUpdateTime = Time.realtimeSinceStartup + Mathf.Max(0.05f, exteriorSafeAnchorInterval);

            if (respawnInProgress)
                return;

            if (playerDeath != null && playerDeath.DeathInProgress)
                return;

            if (playerEntity == null || playerEntity.CurrentHealth <= 0)
                return;

            if (playerGPS != null && playerGPS.CurrentLocation.Loaded)
            {
                lastKnownLocation = playerGPS.CurrentLocation;
                hasLastKnownLocation = true;
            }

            if (playerEnterExit != null && playerEnterExit.IsPlayerInside)
                return;

            if (playerTransform == null)
                return;

            lastSafeExteriorPosition = playerTransform.position;
            hasLastSafeExteriorPosition = true;
        }

        private bool TryGetBestDeathLocation(out DFLocation location)
        {
            CacheReferences();

            if (playerEnterExit != null && playerEnterExit.IsPlayerInsideDungeon && playerEnterExit.Dungeon != null &&
                playerEnterExit.Dungeon.Summary.LocationData.Loaded)
            {
                location = playerEnterExit.Dungeon.Summary.LocationData;
                return true;
            }

            if (playerGPS != null && playerGPS.CurrentLocation.Loaded)
            {
                location = playerGPS.CurrentLocation;
                return true;
            }

            if (hasLastKnownLocation && lastKnownLocation.Loaded)
            {
                location = lastKnownLocation;
                return true;
            }

            if (playerEnterExit != null && playerEnterExit.Dungeon != null)
            {
                try
                {
                    if (playerEnterExit.Dungeon.Summary.LocationData.Loaded)
                    {
                        location = playerEnterExit.Dungeon.Summary.LocationData;
                        return true;
                    }
                }
                catch { }
            }

            location = default(DFLocation);
            return false;
        }

        private bool LocationHasDungeon(DFLocation location)
        {
            try
            {
                return location.Loaded && location.HasDungeon;
            }
            catch
            {
                return false;
            }
        }

        private bool IsTownOrCity(DFLocation location)
        {
            if (!location.Loaded)
                return false;

            DFRegion.LocationTypes type = location.MapTableData.LocationType;
            return type == DFRegion.LocationTypes.TownCity ||
                   type == DFRegion.LocationTypes.TownHamlet ||
                   type == DFRegion.LocationTypes.TownVillage;
        }

        private IEnumerator ForcePositionSyncForASecond(int serial)
        {
            float endAt = Time.realtimeSinceStartup + Mathf.Max(0.1f, postRespawnExtraPositionSyncSeconds);

            while (Time.realtimeSinceStartup < endAt && serial == respawnSerial)
            {
                ForcePositionSync("mp-respawn-refresh");
                yield return new WaitForSecondsRealtime(0.20f);
            }

            if (serial == respawnSerial)
                positionRefreshCoroutine = null;
        }

        private void ForcePositionSync(string reason)
        {
            try
            {
                global::PlayerMultiplayer pm = global::PlayerMultiplayer.GetLocalPlayer();
                if (pm != null)
                {
                    global::PositionMultiplayer positionMultiplayer = pm.GetComponent<global::PositionMultiplayer>();
                    if (positionMultiplayer != null)
                        positionMultiplayer.ForceSendCurrentCoordinatesNow(reason);

                    if (GameManager.Instance != null && GameManager.Instance.PlayerObject != null)
                    {
                        pm.transform.position = GameManager.Instance.PlayerObject.transform.position;
                        pm.transform.rotation = GameManager.Instance.PlayerObject.transform.rotation;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MPRespawn] ForcePositionSync failed: " + ex.Message);
            }
        }

        private void CacheReferences()
        {
            if (playerDeath == null)
                playerDeath = GetComponent<PlayerDeath>();

            if (GameManager.Instance != null)
            {
                playerEntity = GameManager.Instance.PlayerEntity;
                playerEnterExit = GameManager.Instance.PlayerEnterExit;
                playerGPS = GameManager.Instance.PlayerGPS;
                streamingWorld = GameManager.Instance.StreamingWorld;

                if (GameManager.Instance.PlayerObject != null)
                    playerTransform = GameManager.Instance.PlayerObject.transform;
            }
        }
    }
}
