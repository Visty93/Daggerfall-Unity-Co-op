using System.Globalization;
using System.Collections.Generic;
using DaggerfallConnect.Arena2;
using UnityEngine;
using Mirror;
using DaggerfallWorkshop.Game.Entity;
using DaggerfallConnect;
using DaggerfallWorkshop.Game.Utility;
using DaggerfallWorkshop.Utility;

namespace DaggerfallWorkshop.Game
{
    // City-watch encounter helpers. Only guards registered by PlayerEntity's
    // crime spawning paths participate; quest/mod guards retain their own AI.
    public static class GuardHostility
    {
        public static string PlayerToken(uint id) => "|" + id.ToString(CultureInfo.InvariantCulture) + "|";

        public static PlayerMultiplayer ResolvePlayer(DaggerfallEntityBehaviour behaviour)
        {
            if (behaviour == null) return null;
            var pm = behaviour.GetComponentInParent<PlayerMultiplayer>();
            if (pm != null) return pm;
            if (NetworkClient.active && GameManager.Instance != null &&
                behaviour == GameManager.Instance.PlayerEntityBehaviour)
                return PlayerMultiplayer.GetLocalPlayer();
            return null;
        }

        // Only full respawn recovery, not a teammate revive. The real PlayerEntity
        // regains HP before the relocation coroutine completes.
        public static bool IsLocalFullRespawnInProgress()
        {
            if (!NetworkClient.active || GameManager.Instance == null || GameManager.Instance.PlayerObject == null)
                return false;
            var respawn = GameManager.Instance.PlayerObject.GetComponent<MultiplayerRespawnManager>();
            return respawn != null && respawn.RespawnInProgress;
        }

        public static bool BlocksPlayer(SetupDemoEnemy guard, PlayerMultiplayer player)
        {
            return guard != null && guard.IsManagedCityGuard && player != null &&
                (!guard.IsGuardHostileTo(player.netId) || player.GuardCourtSimulationBlocked);
        }

        public static bool SharesGuardLocation(SetupDemoEnemy guard, PlayerMultiplayer player, bool allowDefeated = false)
        {
            if (guard == null || player == null || !guard.IsManagedCityGuard)
                return false;
            var behaviour = guard.GetComponent<DaggerfallEntityBehaviour>();
            if (behaviour == null || !(behaviour.Entity is EnemyEntity enemy) ||
                enemy.MobileEnemy.ID != (int)MobileTypes.Knight_CityWatch)
                return false;
            // The struck guard may already have received the killing blow when the
            // attack callback runs. It can witness/provoke the encounter, but only
            // living, active guards are eligible to join retaliation.
            if ((!guard.gameObject.activeInHierarchy || enemy.CurrentHealth <= 0) &&
                !(allowDefeated && enemy.CurrentHealth <= 0))
                return false;
            var world = guard.GetComponent<EnemyWorldPosition>();
            var position = player.GetComponent<PositionMultiplayer>();
            if (world == null || position == null || world.isDungeonSpawn ||
                position.PartyCurrentLocationState == PositionMultiplayer.PartyLocationState.DungeonInterior)
                return false;
            bool inside = position.PartyCurrentLocationState == PositionMultiplayer.PartyLocationState.BuildingInterior;
            // The local host has direct access to the actual interior while its
            // presentation SyncVars may still be catching up.
            if (player.isLocalPlayer && NetworkClient.active && GameManager.Instance != null)
            {
                var enterExit = GameManager.Instance.PlayerEnterExit;
                if (enterExit != null)
                {
                    if (enterExit.IsPlayerInsideDungeon) return false;
                    inside = enterExit.IsPlayerInsideBuilding;
                }
            }
            if (inside != world.isInteriorSpawn) return false;
            if (inside)
            {
                if (world.PresentationBuildingKey == 0 || position.PartyBuildingKey == 0 ||
                    world.PresentationBuildingKey != position.PartyBuildingKey ||
                    world.PresentationRegionName != position.PartyRegionName ||
                    world.PresentationLocationName != position.PartyLocationName) return false;
            }
            return true;
        }

        public static bool IsInGuardRange(SetupDemoEnemy guard, PlayerMultiplayer player, float radius, bool allowDefeated = false)
        {
            if (!SharesGuardLocation(guard, player, allowDefeated)) return false;
            var world = guard.GetComponent<EnemyWorldPosition>();
            var position = player.GetComponent<PositionMultiplayer>();
            if (world.isInteriorSpawn)
                return (guard.transform.position - player.transform.position).sqrMagnitude <= radius * radius;
            // Keep reuse and provocation proximity measured in DF world coordinates.
            if (!world.initialized && world.worldX == 0 && world.worldZ == 0) return false;
            double dx = ((double)world.worldX - position.x) / 40.0;
            double dz = ((double)world.worldZ - position.z) / 40.0;
            double dy = guard.transform.position.y - player.transform.position.y;
            return dx * dx + dz * dz + dy * dy <= radius * radius;
        }

        // Use the same player-centred radius and world/interior checks as crime
        // guard reuse. This never spawns enemies or changes the attacker's crime.
        public static void ServerProvokeNearbyGuards(SetupDemoEnemy struckGuard, PlayerMultiplayer attacker)
        {
            if (!NetworkServer.active || struckGuard == null || attacker == null ||
                attacker.netId == 0 || attacker.LifeState != PlayerMultiplayer.MultiplayerLifeState.Alive)
                return;

            // Preserve the existing direct provocation range for ranged attacks.
            // A defeated struck guard may still provoke other living guards.
            if (!GuardHostility.IsInGuardRange(struckGuard, attacker, 200f, allowDefeated: true))
                return;
            if (IsInGuardRange(struckGuard, attacker, 200f))
                struckGuard.ServerAddGuardTarget(attacker.netId, "direct-provocation");

            foreach (var identity in NetworkServer.spawned.Values)
            {
                if (identity == null) continue;
                var guard = identity.GetComponent<SetupDemoEnemy>();
                if (guard == null || guard == struckGuard || !guard.IsManagedCityGuard ||
                    guard.IsGuardHostileTo(attacker.netId) || !IsInGuardRange(guard, attacker, 77.5f))
                    continue;
                guard.ServerAddGuardTarget(attacker.netId, "nearby-provocation");
            }
        }

        public static void ServerClearPlayer(uint id)
        {
            if (!NetworkServer.active) return;
            int removed = 0;
            foreach (var identity in NetworkServer.spawned.Values)
            {
                if (identity == null) continue;
                var guard = identity.GetComponent<SetupDemoEnemy>();
                if (guard == null || !guard.IsManagedCityGuard) continue;
                if (guard.HasGuardTarget(id)) removed++;
                guard.ServerRemoveGuardTarget(id);
            }
            Debug.Log($"[GUARDS][Resolve] player={id} removedFrom={removed}");
        }

        // Preserve the original active-enemy scope for surrender dialogue. No extra
        // distance check; unmanaged city-watch enemies retain the vanilla test.
        public static bool HasLocalHostileGuardForSurrender()
        {
            var local = PlayerMultiplayer.GetLocalPlayer();
            if (local == null)
                return GameManager.Instance.HowManyEnemiesOfType(MobileTypes.Knight_CityWatch, true) > 0;
            foreach (var behaviour in ActiveGameObjectDatabase.GetActiveEnemyBehaviours())
            {
                if (behaviour == null || !(behaviour.Entity is EnemyEntity enemy) ||
                    enemy.MobileEnemy.ID != (int)MobileTypes.Knight_CityWatch || enemy.CurrentHealth <= 0)
                    continue;
                var motor = behaviour.GetComponent<EnemyMotor>();
                if (motor == null || !motor.IsHostile || enemy.Team == MobileTeams.PlayerAlly) continue;
                var guard = behaviour.GetComponent<SetupDemoEnemy>();
                if (guard == null || !guard.IsManagedCityGuard || guard.HasGuardTarget(local.netId))
                    return true;
            }
            // Vanilla HowManyEnemiesOfType also counts active foe spawners.
            foreach (var spawner in ActiveGameObjectDatabase.GetActiveFoeSpawners())
                if (spawner != null && spawner.FoeType == MobileTypes.Knight_CityWatch) return true;
            return false;
        }

        public static int CountLocalHostileGuards()
        {
            var local = PlayerMultiplayer.GetLocalPlayer();
            if (local == null) return 0;
            int count = 0;
            foreach (var identity in NetworkClient.spawned.Values)
            {
                if (identity == null) continue;
                var guard = identity.GetComponent<SetupDemoEnemy>();
                if (guard != null && guard.IsGuardHostileTo(local.netId) &&
                    IsInGuardRange(guard, local, 77.5f)) count++;
            }
            return count;
        }
    }

    // Managed crime guards only. Retirement does not touch the enemy ownership,
    // spawn limits, legal reputation, or ordinary enemy/NPC simulation.
    public static class GuardRetirement
    {
        private const float PassiveSeconds = 10f;
        private const float AwaySeconds = 10f;
        private const float CleanupRadius = 150f;
        private const float ConversionRadius = 120f;
        private const float PrepareTimeout = 6f;
        private const float RetrySeconds = 5f;

        private sealed class State
        {
            public SetupDemoEnemy guard;
            public uint revision, ticket;
            public int hp, x, z, mapId;
            public float passiveSince, awaySince = -1f, expires, nextAttempt;
            public MobileNpcSync owner;
            public readonly Dictionary<uint, float> retryOwnerAfter = new Dictionary<uint, float>();
        }
        private static readonly Dictionary<uint, State> states = new Dictionary<uint, State>();
        private static uint nextTicket;
        private static readonly Dictionary<uint, float> nextDiagnostic = new Dictionary<uint, float>();

        private static void Diagnostic(SetupDemoEnemy guard, float now, string detail)
        {
            uint id = guard.netId;
            if (nextDiagnostic.TryGetValue(id, out float next) && now < next) return;
            nextDiagnostic[id] = now + 5f;
            Debug.Log($"[GUARDS][Retire] guard={id} {detail}");
        }

        private static bool CanRetire(SetupDemoEnemy guard, out int hp)
        {
            return CanRetire(guard, out hp, out _);
        }

        private static bool CanRetire(SetupDemoEnemy guard, out int hp, out string reason)
        {
            hp = 0;
            reason = "missing-or-inactive-guard";
            if (!guard || !guard.gameObject.activeInHierarchy) return false;
            reason = $"encounter-not-resolved targets={guard.HasGuardTargets} syncedHostile={guard.SyncedMotorIsHostile}";
            if (!guard.CanRetireGuardEncounter) return false;
            reason = "not-city-watch";
            if (guard.EnemyType != MobileTypes.Knight_CityWatch) return false;
            var behaviour = guard.GetComponent<DaggerfallEntityBehaviour>();
            var motor = guard.GetComponent<EnemyMotor>();
            var world = guard.GetComponent<EnemyWorldPosition>();
            reason = "missing-or-dead-enemy-entity";
            if (!behaviour || !(behaviour.Entity is EnemyEntity enemy) ||
                enemy.MobileEnemy.ID != (int)MobileTypes.Knight_CityWatch || enemy.CurrentHealth <= 0) return false;
            hp = enemy.CurrentHealth;
            reason = "missing-motor-or-world-or-dungeon";
            if (!motor || !world || world.isDungeonSpawn) return false;
            var senses = guard.GetComponent<EnemySenses>();
            reason = "enemy-infighting-or-awaiting-owner-combat-state";
            if (senses != null && senses.IsGuardInfightingForRetirement()) return false;
            reason = $"motor-busy simulator={motor.ShouldSimulateCombat()} hostile={motor.IsHostile} bashing={motor.Bashing} falls={motor.Falls} knockback={motor.KnockbackSpeed}";
            if (motor.IsGuardBusyForRetirement) return false;
            reason = "eligible";
            return true;
        }

        private static double ExteriorDistanceSquared(EnemyWorldPosition world, PositionMultiplayer position)
        {
            double dx = ((double)world.worldX - position.x) / 40.0;
            double dz = ((double)world.worldZ - position.z) / 40.0;
            return dx * dx + dz * dz;
        }

        private static bool KnownExterior(EnemyWorldPosition world)
        {
            return world != null && !world.isInteriorSpawn && !world.isDungeonSpawn &&
                (world.initialized || world.worldX != 0 || world.worldZ != 0);
        }

        // Unknown/transitioning presence blocks distance cleanup. In interiors
        // keep the guard while any player is still in that exact building.
        private static bool AnyNearbyOrUnknown(EnemyWorldPosition world, List<PlayerMultiplayer> players)
        {
            if (!world) return true;
            if (world.isInteriorSpawn && (world.PresentationBuildingKey == 0 ||
                string.IsNullOrEmpty(world.PresentationLocationName))) return true;
            if (!world.isInteriorSpawn && !KnownExterior(world)) return true;
            foreach (var player in players)
            {
                var pos = player.GetComponent<PositionMultiplayer>();
                if (!pos || !pos.EnemyInterestLocationKnown ||
                    pos.EnemyInterestState == PositionMultiplayer.PartyLocationState.Unknown) return true;
                if (world.isInteriorSpawn)
                {
                    if (pos.EnemyInterestState != PositionMultiplayer.PartyLocationState.BuildingInterior) continue;
                    if (pos.EnemyInterestBuildingKey == 0 || pos.EnemyInterestBuildingKey == world.PresentationBuildingKey ||
                        pos.PartyBuildingKey == world.PresentationBuildingKey)
                        return true;
                }
                else if (pos.EnemyInterestState == PositionMultiplayer.PartyLocationState.ExteriorLocation ||
                         pos.EnemyInterestState == PositionMultiplayer.PartyLocationState.Wilderness)
                {
                    if (ExteriorDistanceSquared(world, pos) <= CleanupRadius * CleanupRadius) return true;
                }
            }
            return false;
        }

        private static bool Candidate(EnemyWorldPosition world, MobileNpcSync sync, int expectedMapId = -1)
        {
            if (!KnownExterior(world) || !sync || !OptionsMultiplayer.mobileNpcSync ||
                !sync.enableMobileNpcSync || !sync.npcPopulationExteriorActive ||
                sync.npcPopulationLocationMapId <= 0 || sync.connectionToClient == null ||
                (expectedMapId > 0 && sync.npcPopulationLocationMapId != expectedMapId)) return false;
            var pm = sync.GetComponent<PlayerMultiplayer>();
            var pos = sync.GetComponent<PositionMultiplayer>();
            if (!pm || pm.LifeState != PlayerMultiplayer.MultiplayerLifeState.Alive ||
                pm.PlayerMPCurrentHealth <= 0 || !pos || !pos.EnemyInterestLocationKnown ||
                pos.EnemyInterestState != PositionMultiplayer.PartyLocationState.ExteriorLocation) return false;
            if (ExteriorDistanceSquared(world, pos) > ConversionRadius * ConversionRadius) return false;
            var a = MapsFile.WorldCoordToMapPixel(world.worldX, world.worldZ);
            var b = MapsFile.WorldCoordToMapPixel(pos.x, pos.z);
            return a.X == b.X && a.Y == b.Y;
        }

        private static bool OwnerBusy(MobileNpcSync owner)
        {
            foreach (var state in states.Values)
                if (state.ticket != 0 && state.owner == owner) return true;
            return false;
        }

        private static void Cancel(State state, string reason)
        {
            if (state.ticket == 0) return;
            uint ticket = state.ticket;
            var owner = state.owner;
            state.ticket = 0;
            state.owner = null;
            state.nextAttempt = Time.realtimeSinceStartup + 1f;
            if (owner)
            {
                state.retryOwnerAfter[owner.netId] = Time.realtimeSinceStartup + RetrySeconds;
                if (owner.connectionToClient != null)
                    owner.TargetFinishReturnedGuard(owner.connectionToClient, ticket, false);
            }
            Debug.Log($"[GUARDS][Retire] cancelled ticket={ticket} reason={reason}");
        }

        public static void ServerTick()
        {
            if (!NetworkServer.active) return;
            float now = Time.realtimeSinceStartup;
            var players = new List<PlayerMultiplayer>();
            foreach (var connection in NetworkServer.connections.Values)
            {
                if (connection == null || !connection.identity) continue;
                var pm = connection.identity.GetComponent<PlayerMultiplayer>();
                if (pm) players.Add(pm);
            }
            // Snapshot before TargetRpcs/destruction (host can respond locally).
            var guards = new List<SetupDemoEnemy>();
            foreach (var identity in NetworkServer.spawned.Values)
            {
                if (!identity) continue;
                var guard = identity.GetComponent<SetupDemoEnemy>();
                if (guard && guard.IsManagedCityGuard) guards.Add(guard);
            }
            var seen = new HashSet<uint>();
            foreach (var guard in guards)
            {
                if (!guard) continue;
                uint id = guard.netId;
                seen.Add(id);
                State state;
                if (!CanRetire(guard, out int hp, out string blockedReason))
                {
                    // Report only guards that appear passive, not active fights.
                    if (!guard.HasGuardTargets)
                        Diagnostic(guard, now, "blocked=" + blockedReason);
                    if (states.TryGetValue(id, out state))
                    {
                        Cancel(state, "hostile-busy-or-unresolved");
                        states.Remove(id);
                    }
                    continue;
                }
                if (!states.TryGetValue(id, out state) || state.guard != guard)
                {
                    if (state != null) Cancel(state, "guard-replaced");
                    state = new State { guard = guard, hp = hp, revision = guard.GuardMembershipRevision, passiveSince = now };
                    states[id] = state;
                    Debug.Log($"[GUARDS][Retire] timer-start guard={id} hp={hp}");
                }
                if (state.hp != hp || state.revision != guard.GuardMembershipRevision)
                {
                    Cancel(state, "damage-or-membership-changed");
                    state.hp = hp;
                    state.revision = guard.GuardMembershipRevision;
                    state.passiveSince = now;
                    state.awaySince = -1f;
                }
                var world = guard.GetComponent<EnemyWorldPosition>();
                bool near = AnyNearbyOrUnknown(world, players);
                if (near) state.awaySince = -1f;
                else if (state.awaySince < 0f) state.awaySince = now;
                if (state.ticket != 0)
                {
                    if (now >= state.expires || !Candidate(world, state.owner, state.mapId))
                        Cancel(state, "timeout-or-owner-left");
                    else continue;
                }
                if (now - state.passiveSince < PassiveSeconds) continue;
                if (!near && state.awaySince >= 0f && now - state.awaySince >= AwaySeconds)
                {
                    states.Remove(id);
                    Debug.Log($"[GUARDS][Retire] distance cleanup guard={id} interior={world.isInteriorSpawn}");
                    NetworkServer.Destroy(guard.gameObject);
                    continue;
                }
                if (!near || now < state.nextAttempt || !KnownExterior(world) || !OptionsMultiplayer.mobileNpcSync)
                {
                    Diagnostic(guard, now, $"waiting nearOrUnknown={near} interior={world.isInteriorSpawn} knownExterior={KnownExterior(world)} npcSync={OptionsMultiplayer.mobileNpcSync} awaySince={state.awaySince}");
                    continue;
                }
                // The selected client also checks local daytime and navigation, so
                // a dedicated server's placeholder scene/time is not required.
                MobileNpcSync best = null;
                double bestDistance = double.MaxValue;
                foreach (var pm in players)
                {
                    var sync = pm.GetComponent<MobileNpcSync>();
                    if (!Candidate(world, sync) || OwnerBusy(sync) ||
                        (state.retryOwnerAfter.TryGetValue(sync.netId, out float retry) && now < retry)) continue;
                    double d = ExteriorDistanceSquared(world, pm.GetComponent<PositionMultiplayer>());
                    if (d < bestDistance || (d == bestDistance && best && sync.netId < best.netId))
                    {
                        best = sync;
                        bestDistance = d;
                    }
                }
                if (!best)
                {
                    var details = new System.Text.StringBuilder();
                    foreach (var pm in players)
                    {
                        var sync = pm.GetComponent<MobileNpcSync>();
                        var pos = pm.GetComponent<PositionMultiplayer>();
                        details.Append($" player={pm.netId} life={pm.LifeState} hp={pm.PlayerMPCurrentHealth}");
                        if (sync) details.Append($" npcExterior={sync.npcPopulationExteriorActive} npcMap={sync.npcPopulationLocationMapId} enabled={sync.enableMobileNpcSync} ownerBusy={OwnerBusy(sync)} retry={state.retryOwnerAfter.ContainsKey(sync.netId)}");
                        if (pos) details.Append($" locationKnown={pos.EnemyInterestLocationKnown} location={pos.EnemyInterestState} distance={System.Math.Sqrt(ExteriorDistanceSquared(world, pos)):F1}");
                    }
                    Diagnostic(guard, now, "no-eligible-owner" + details.ToString());
                    continue;
                }
                if (++nextTicket == 0) ++nextTicket;
                state.ticket = nextTicket;
                state.owner = best;
                state.expires = now + PrepareTimeout;
                state.x = world.worldX;
                state.z = world.worldZ;
                state.mapId = best.npcPopulationLocationMapId;
                Debug.Log($"[GUARDS][Retire] prepare guard={id} ticket={state.ticket} owner={best.netId}");
                best.TargetPrepareReturnedGuard(best.connectionToClient, state.ticket, id, state.x, state.z, state.mapId);
            }
            var diagnosticStale = new List<uint>();
            foreach (var pair in nextDiagnostic)
                if (!seen.Contains(pair.Key)) diagnosticStale.Add(pair.Key);
            foreach (uint id in diagnosticStale) nextDiagnostic.Remove(id);
            var stale = new List<uint>();
            foreach (var pair in states)
                if (!seen.Contains(pair.Key) || !pair.Value.guard) stale.Add(pair.Key);
            foreach (uint id in stale)
            {
                Cancel(states[id], "guard-no-longer-spawned");
                states.Remove(id);
            }
        }

        // The command is authority-checked by Mirror on the assigned player's
        // existing MobileNpcSync. Only that player's live ticket can commit.
        public static void ServerPrepared(MobileNpcSync owner, uint ticket, bool prepared)
        {
            if (!NetworkServer.active || !owner || ticket == 0) return;
            State state = null;
            uint id = 0;
            foreach (var pair in states)
                if (pair.Value.ticket == ticket && pair.Value.owner == owner)
                { state = pair.Value; id = pair.Key; break; }
            if (state == null)
            {
                if (owner.connectionToClient != null)
                    owner.TargetFinishReturnedGuard(owner.connectionToClient, ticket, false);
                return;
            }
            var guard = state.guard;
            var world = guard ? guard.GetComponent<EnemyWorldPosition>() : null;
            double dx = world ? (double)world.worldX - state.x : double.MaxValue;
            double dz = world ? (double)world.worldZ - state.z : double.MaxValue;
            if (!prepared || Time.realtimeSinceStartup >= state.expires ||
                !CanRetire(guard, out int hp) || hp != state.hp || guard.GuardMembershipRevision != state.revision ||
                !Candidate(world, owner, state.mapId) || dx * dx + dz * dz > 80.0 * 80.0 ||
                !NetworkServer.spawned.TryGetValue(id, out NetworkIdentity identity) || !identity || identity.gameObject != guard.gameObject)
            {
                Cancel(state, prepared ? "commit-revalidation-failed" : "owner-declined");
                return;
            }
            // The replacement was initialized and reserved on the selected owner.
            // Destroy the combat guard authoritatively, then publish the ordinary
            // mobile NPC on the same reliable connection. No corpse/loot is made.
            states.Remove(id);
            Debug.Log($"[GUARDS][Retire] commit guard={id} ticket={ticket} owner={owner.netId}");
            NetworkServer.Destroy(guard.gameObject);
            if (owner && owner.connectionToClient != null)
                owner.TargetFinishReturnedGuard(owner.connectionToClient, ticket, true);
        }
    }
}
