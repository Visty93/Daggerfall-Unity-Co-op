using UnityEngine;
using System.Collections;
using System.Collections.Generic;
using DaggerfallWorkshop.Utility;
using DaggerfallWorkshop.Game.Entity;
using Mirror;
using DaggerfallConnect;
using DaggerfallWorkshop.Game.Formulas;
using DaggerfallWorkshop.Game.Questing;

namespace DaggerfallWorkshop.Game
{
    /// <summary>
    /// Sets up enemy using demo components.
    /// Currently using this component to setup enemy entity.
    /// TODO: Revise enemy instantiation and entity assignment.
    /// </summary>
    [RequireComponent(typeof(EnemyMotor))]
    public class SetupDemoEnemy : NetworkBehaviour
    {
        // Spawn equipment and ordinary inventory are captured once by the server.
        // Party-private quest items retain their own handling. A retained SyncVar also
        // supplies late joiners without depending on an observer RPC arriving first.
        [SyncVar] private string syncedSpawnEquipment = string.Empty;
        private uint equipmentRequesterNetId;
        private static uint activeDungeonEquipmentRequester;

        public static uint PushDungeonEquipmentRequester(uint requester)
        {
            uint previous = activeDungeonEquipmentRequester;
            activeDungeonEquipmentRequester = requester;
            return previous;
        }

        public static void RestoreDungeonEquipmentRequester(uint previous)
        {
            activeDungeonEquipmentRequester = previous;
        }
        private EnemyEntity equipmentCapturedEntity;
        private EnemyEntity equipmentAppliedEntity;
        private string equipmentAppliedPayload;
        private bool equipmentCaptureFailed;

        [System.Serializable]
        private class SpawnEquipmentData
        {
            public DaggerfallWorkshop.Game.Serialization.ItemData_v1[] items;
            public ulong[] slots;
            public sbyte[] armor;
            // Missing in older snapshots: retain equipment-only interpretation.
            public bool fullInventory;
        }

        public void ConfigureEquipmentRequester(uint requesterNetId)
        {
            equipmentRequesterNetId = requesterNetId;
        }

        // Called by the default equipment delegate. Mod overrides retain their
        // original delegate/signature; their final equipped items are captured too.
        public void ResolveEquipmentGenerationContext(ref int level, ref Genders gender, ref Races race)
        {
            if (!NetworkServer.active)
                return;

            uint requester = equipmentRequesterNetId != 0 ? equipmentRequesterNetId : activeDungeonEquipmentRequester;
            if (requester == 0)
            {
                DaggerfallDungeon dungeon = GetComponentInParent<DaggerfallDungeon>();
                if (dungeon != null)
                    requester = dungeon.RequesterNetId;
                else
                {
                    EnemyWorldPosition position = GetComponent<EnemyWorldPosition>();
                    if (position != null)
                        requester = position.requesterNetId;
                }
            }

            NetworkIdentity identity;
            if (requester != 0 && NetworkServer.spawned.TryGetValue(requester, out identity) && identity != null)
            {
                PlayerMultiplayer player = identity.GetComponent<PlayerMultiplayer>();
                if (player != null)
                    level = Mathf.Clamp(player.PlayerMPLevel, 1, 100);
                PlayerAssets assets = identity.GetComponent<PlayerAssets>();
                if (assets != null)
                {
                    if (System.Enum.IsDefined(typeof(Genders), assets.gender))
                        gender = (Genders)assets.gender;
                    if (assets.race > 0 && System.Enum.IsDefined(typeof(Races), assets.race))
                        race = (Races)assets.race;
                }
            }

            // Explicit spawn/dungeon scaling remains authoritative over the live
            // player level (which may have changed since the spawn request).
            int scalingLevel = GetEffectiveSpawnScalingLevel();
            if (scalingLevel > 0)
                level = scalingLevel;
        }

        // Shared generation inputs for both ordinary enemy loot and default equipment.
        public struct EnemyLootContext
        {
            public int Level;
            public Genders Gender;
            public Races Race;
        }

        static bool warnedMissingServerLootLevel;

        public static EnemyLootContext ResolveEnemyLootContext(EnemyEntity enemy, PlayerEntity localPlayer, int levelOverride = 0)
        {
            // A dedicated server's placeholder PlayerEntity is not a loot owner.
            bool useLocal = !NetworkServer.active || NetworkClient.active;
            var result = new EnemyLootContext
            {
                Level = useLocal && localPlayer != null ? localPlayer.Level : 1,
                Gender = useLocal && localPlayer != null ? localPlayer.Gender : Genders.Male,
                Race = useLocal && localPlayer != null ? localPlayer.Race : Races.Breton
            };
            if (!NetworkServer.active) return result;

            // Zero is a sentinel: ResolveEquipmentGenerationContext sets a positive
            // level only when a requester or explicit spawn scaling is available.
            int resolvedLevel = 0;
            SetupDemoEnemy setup = enemy != null && enemy.EntityBehaviour != null
                ? enemy.EntityBehaviour.GetComponent<SetupDemoEnemy>() : null;
            if (setup != null)
                setup.ResolveEquipmentGenerationContext(ref resolvedLevel, ref result.Gender, ref result.Race);
            if (levelOverride > 0)
                resolvedLevel = Mathf.Clamp(levelOverride, 1, 100);

            if (resolvedLevel > 0)
                result.Level = resolvedLevel;
            else if (!NetworkClient.active && !warnedMissingServerLootLevel)
            {
                warnedMissingServerLootLevel = true;
                Debug.LogWarning("[EnemyLootContext] Server enemy has no requester/spawn level. Using explicit level-1 fallback, not the server placeholder player. Further warnings suppressed.");
            }
            result.Level = Mathf.Clamp(result.Level, 1, 100);
            return result;
        }

        // Only the synchronous enemy loot roll has this context. Do not replace
        // GameManager.PlayerEntity or change any real player's attributes.
        [System.ThreadStatic]
        private static EnemyLootContext? activeEnemyLootContext;

        public struct EnemyLootGenerationScope : System.IDisposable
        {
            private readonly EnemyLootContext? previous;

            internal EnemyLootGenerationScope(EnemyLootContext? previousContext)
            {
                previous = previousContext;
            }

            public void Dispose()
            {
                activeEnemyLootContext = previous;
            }
        }

        public static EnemyLootGenerationScope BeginEnemyLootGeneration(EnemyEntity enemy, int levelOverride)
        {
            var scope = new EnemyLootGenerationScope(activeEnemyLootContext);
            if (NetworkServer.active)
            {
                var manager = GameManager.Instance;
                activeEnemyLootContext = ResolveEnemyLootContext(enemy,
                    manager != null ? manager.PlayerEntity : null, levelOverride);
            }
            return scope;
        }

        public static EnemyLootContext GetLootRollContext(PlayerEntity player)
        {
            if (NetworkServer.active && activeEnemyLootContext.HasValue)
                return activeEnemyLootContext.Value;

            // Non-enemy and single-player rolls keep the original caller's inputs.
            return new EnemyLootContext { Level = player.Level, Gender = player.Gender, Race = player.Race };
        }

        // Save restoration can replace inventory on the same EnemyEntity instance.
        public void RefreshEquipmentAfterRestore()
        {
            equipmentCapturedEntity = null;
            equipmentAppliedEntity = null;
            equipmentCaptureFailed = false;
            CaptureSpawnEquipment();
        }

        private void CaptureSpawnEquipment()
        {
            if (!isServer || equipmentCaptureFailed)
                return;
            DaggerfallEntityBehaviour behaviour = GetComponent<DaggerfallEntityBehaviour>();
            EnemyEntity enemy = behaviour != null ? behaviour.Entity as EnemyEntity : null;
            if (enemy == null || ReferenceEquals(equipmentCapturedEntity, enemy))
                return;
            try
            {
                ulong[] slots = enemy.ItemEquipTable.SerializeEquipTable();
                var items = new List<DaggerfallWorkshop.Game.Serialization.ItemData_v1>();
                var seen = new HashSet<ulong>();
                for (int i = 0; i < slots.Length; i++)
                {
                    var item = enemy.ItemEquipTable.GetItem((DaggerfallWorkshop.Game.Items.EquipSlots)i);
                    if (item == null || item.IsQuestItem)
                    {
                        slots[i] = 0;
                        continue;
                    }
                    if (seen.Add(item.UID))
                        items.Add(item.GetSaveData());
                }
                int equippedCount = items.Count;
                for (int i = 0; i < enemy.Items.Count; i++)
                {
                    var item = enemy.Items.GetItem(i);
                    if (item != null && !item.IsQuestItem && seen.Add(item.UID))
                        items.Add(item.GetSaveData());
                }
                var snapshot = new SpawnEquipmentData
                {
                    items = items.ToArray(), slots = slots,
                    armor = (sbyte[])enemy.ArmorValues.Clone(), fullInventory = true
                };
                FullSerializer.fsData data;
                var result = new FullSerializer.fsSerializer().TrySerialize(typeof(SpawnEquipmentData), snapshot, out data);
                if (result.Failed)
                    throw new System.InvalidOperationException(result.ToString());
                string json = FullSerializer.fsJsonPrinter.CompressedJson(data);
                // Mirror 57 strings have a 32 KiB UTF-8 limit.
                // Preserve the existing equipment sync if a mod supplies an unusually
                // large inventory. Its remaining loot still uses the corpse sync path.
                if (System.Text.Encoding.UTF8.GetByteCount(json) >= 32768)
                {
                    items.RemoveRange(equippedCount, items.Count - equippedCount);
                    snapshot.items = items.ToArray();
                    snapshot.fullInventory = false;
                    result = new FullSerializer.fsSerializer().TrySerialize(typeof(SpawnEquipmentData), snapshot, out data);
                    if (result.Failed)
                        throw new System.InvalidOperationException(result.ToString());
                    json = FullSerializer.fsJsonPrinter.CompressedJson(data);
                    Debug.LogWarning("[EnemyEquipmentSync] Full spawn inventory exceeds Mirror's string limit; retaining equipment-only sync for '" + name + "'.");
                }
                if (System.Text.Encoding.UTF8.GetByteCount(json) >= 32768)
                    throw new System.InvalidOperationException("Spawn equipment exceeds Mirror's string limit.");
                syncedSpawnEquipment = json;
                equipmentCapturedEntity = enemy;
            }
            catch (System.Exception e)
            {
                equipmentCaptureFailed = true;
                Debug.LogError("[EnemyEquipmentSync] Cannot capture '" + name + "': " + e);
            }
        }

        private void ApplySpawnEquipment()
        {
            if (!isClientOnly || string.IsNullOrEmpty(syncedSpawnEquipment))
                return;
            DaggerfallEntityBehaviour behaviour = GetComponent<DaggerfallEntityBehaviour>();
            EnemyEntity enemy = behaviour != null ? behaviour.Entity as EnemyEntity : null;
            if (enemy == null || (ReferenceEquals(equipmentAppliedEntity, enemy) && equipmentAppliedPayload == syncedSpawnEquipment))
                return;
            // A delayed initial snapshot must not refill an enemy after its inventory
            // has already been transferred to a corpse.
            if (behaviour.CorpseLootContainer != null)
                return;
            // Remember failures too, so a missing/incompatible mod doesn't log every frame.
            equipmentAppliedEntity = enemy;
            equipmentAppliedPayload = syncedSpawnEquipment;
            try
            {
                object boxed = null;
                var result = new FullSerializer.fsSerializer().TryDeserialize(
                    FullSerializer.fsJsonParser.Parse(syncedSpawnEquipment), typeof(SpawnEquipmentData), ref boxed);
                if (result.Failed)
                    throw new System.InvalidOperationException(result.ToString());
                var snapshot = (SpawnEquipmentData)boxed;
                ulong[] previous = enemy.ItemEquipTable.SerializeEquipTable();
                if (snapshot.items == null || snapshot.slots == null || snapshot.slots.Length != previous.Length ||
                    snapshot.armor == null || snapshot.armor.Length != enemy.ArmorValues.Length)
                    throw new System.InvalidOperationException("Invalid equipment snapshot.");

                // UIDs are process-local. Remap received equipment before inserting,
                // so it cannot replace a local quest item or unrelated inventory item.
                var ids = new Dictionary<ulong, ulong>();
                foreach (var item in snapshot.items)
                {
                    if (item == null || item.isQuestItem || item.uid == 0 || ids.ContainsKey(item.uid))
                        throw new System.InvalidOperationException("Invalid equipped item.");
                    ulong old = item.uid;
                    item.uid = DaggerfallUnity.NextUID;
                    ids.Add(old, item.uid);
                }
                for (int i = 0; i < snapshot.slots.Length; i++)
                {
                    ulong mapped;
                    if (snapshot.slots[i] != 0 && !ids.TryGetValue(snapshot.slots[i], out mapped))
                        throw new System.InvalidOperationException("Missing equipped item.");
                    snapshot.slots[i] = snapshot.slots[i] == 0 ? 0 : ids[snapshot.slots[i]];
                }
                var incoming = new DaggerfallWorkshop.Game.Items.ItemCollection();
                incoming.DeserializeItems(snapshot.items);

                // Replace rolled equipment while preserving locally bound quest items.
                for (int i = 0; i < previous.Length; i++)
                {
                    var old = enemy.ItemEquipTable.GetItem((DaggerfallWorkshop.Game.Items.EquipSlots)i);
                    if (old == null) continue;
                    if (old.IsQuestItem)
                    {
                        if (snapshot.slots[i] == 0)
                            snapshot.slots[i] = old.UID;
                        else
                            old.EquipSlot = DaggerfallWorkshop.Game.Items.EquipSlots.None;
                        continue;
                    }
                    enemy.Items.RemoveItem(old);
                }
                if (snapshot.fullInventory)
                {
                    // Local random loot was rolled during SetEnemyCareer too. Replace
                    // it with the server's ordinary inventory, not a second loot roll.
                    for (int i = enemy.Items.Count - 1; i >= 0; i--)
                    {
                        var oldItem = enemy.Items.GetItem(i);
                        if (oldItem != null && !oldItem.IsQuestItem)
                            enemy.Items.RemoveItem(oldItem);
                    }
                }
                for (int i = 0; i < incoming.Count; i++)
                    enemy.Items.AddItem(incoming.GetItem(i), noStack: true);
                enemy.ItemEquipTable.DeserializeEquipTable(snapshot.slots, enemy.Items);
                enemy.ArmorValues = snapshot.armor;
            }
            catch (System.Exception e)
            {
                Debug.LogError("[EnemyEquipmentSync] Cannot apply '" + name + "': " + e);
            }
        }

        [SyncVar] public MobileTypes EnemyType = MobileTypes.SkeletalWarrior;
        [SyncVar] public MobileReactions EnemyReaction = MobileReactions.Passive;
        [SyncVar] public MobileGender EnemyGender = MobileGender.Unspecified;
        [SyncVar] public bool AlliedToPlayer = false;

        // Daedra Seducer transformation is a single retained network event.
        // Any player can request it; the server publishes it to every observer.
        [SyncVar(hook = nameof(OnSeducerTransformationStartedChanged))]
        private bool syncedSeducerTransformationStarted = false;

        public bool SeducerTransformationStarted => syncedSeducerTransformationStarted;

        public void RequestSeducerTransformation()
        {
            if (EnemyType != MobileTypes.DaedraSeducer)
                return;

            // If this peer already received the retained event, this doubles as the
            // vanilla retry path when Hurt or another state interrupts transformation.
            if (syncedSeducerTransformationStarted)
            {
                ApplySyncedSeducerTransformation();
                return;
            }

            // Listen host can commit directly. Pure clients use an authority-free command
            // so the player who triggers the transformation does not need to own the enemy.
            if (isServer)
                ServerStartSeducerTransformation();
            else if (isClient)
                CmdRequestSeducerTransformation();
        }

        [Command(requiresAuthority = false)]
        private void CmdRequestSeducerTransformation(NetworkConnectionToClient sender = null)
        {
            if (sender == null || sender.identity == null ||
                sender.identity.GetComponent<PlayerMultiplayer>() == null)
                return;

            ServerStartSeducerTransformation();
        }

        [Server]
        private void ServerStartSeducerTransformation()
        {
            if (syncedSeducerTransformationStarted || EnemyType != MobileTypes.DaedraSeducer)
                return;

            syncedSeducerTransformationStarted = true;
            ApplySyncedSeducerTransformation();
        }

        private void OnSeducerTransformationStartedChanged(bool previous, bool current)
        {
            if (current)
                ApplySyncedSeducerTransformation();
        }

        private void ApplySyncedSeducerTransformation()
        {
            if (!syncedSeducerTransformationStarted)
                return;

            MobileUnit mobile = GetMobileBillboardChild();
            if (mobile == null || !mobile.IsSetup ||
                mobile.Enemy.ID != (int)MobileTypes.DaedraSeducer ||
                mobile.SpecialTransformationCompleted ||
                mobile.EnemyState == MobileStates.SeducerTransform1 ||
                mobile.EnemyState == MobileStates.SeducerTransform2)
                return;

            mobile.ChangeEnemyState(MobileStates.SeducerTransform1);
        }

        // Optional team selected by an external spawner. -1 preserves ordinary setup.
        [SyncVar(hook = nameof(OnSpawnTeamOverrideChanged))]
        public int SpawnTeamOverride = -1;

        // Optional visual override for externally supplied/customized foe objects.
        // The gameplay EnemyType/entity remains authoritative; this only preserves a
        // caller-selected MobileUnit visual when it differs from the entity's enemy ID.
        [SyncVar(hook = nameof(OnExternalVisualOverrideChanged))]
        public int ExternalVisualEnemyId = -1;
        [SyncVar(hook = nameof(OnExternalVisualOverrideChanged))]
        public int ExternalVisualMaleTexture = -1;
        [SyncVar(hook = nameof(OnExternalVisualOverrideChanged))]
        public int ExternalVisualFemaleTexture = -1;

        // Bit 0 = HasRangedAttack1, bit 1 = HasRangedAttack2, bit 2 = CastsMagic.
        // -1 means no external MobileUnit combat-visual override.
        [SyncVar(hook = nameof(OnExternalVisualOverrideChanged))]
        public int ExternalVisualRangedFlags = -1;

        // Caller-assigned names for externally supplied foes stay local to the player
        // that created them. Other peers use a normal enemy name so local mod state
        // cannot accidentally manage another player's network actor by object name.
        [SyncVar(hook = nameof(OnExternalSpawnOriginNetIdChanged))]
        public uint ExternalSpawnOriginNetId = 0U;

        [SyncVar(hook = nameof(OnExternalSpawnDisplayNameChanged))]
        public string ExternalSpawnDisplayName = string.Empty;

        uint cachedExternalLifecycleNetId = 0U;
        uint cachedExternalLifecycleOriginNetId = 0U;

        void CacheExternalLifecycleIdentity()
        {
            if (ExternalSpawnOriginNetId != 0U)
                cachedExternalLifecycleOriginNetId = ExternalSpawnOriginNetId;

            NetworkIdentity identity = GetComponent<NetworkIdentity>();
            if (identity != null && identity.netId != 0U)
                cachedExternalLifecycleNetId = identity.netId;
        }

        void OnExternalSpawnOriginNetIdChanged(uint previous, uint current)
        {
            CacheExternalLifecycleIdentity();
            ApplyExternalSpawnDisplayName();
        }

        void OnExternalVisualOverrideChanged(int previous, int current)
        {
            ApplyExternalVisualOverridesToCurrentMobile();
        }

        public void ReapplyExternalVisualOverrides()
        {
            if (ExternalVisualEnemyId < 0 &&
                ExternalVisualMaleTexture < 0 &&
                ExternalVisualFemaleTexture < 0 &&
                ExternalVisualRangedFlags < 0)
                return;

            ApplyExternalVisualOverridesToCurrentMobile();
        }

        // Host-side object-first callers can customize the MobileUnit after the enemy has
        // already been network-spawned. Reapply late SyncVar updates directly to the existing
        // billboard so observers do not keep the original enemy type's sprite/attack frames.
        void ApplyExternalVisualOverridesToCurrentMobile()
        {
            if (DaggerfallUnity.Instance == null)
                return;

            MobileUnit dfMobile = GetMobileBillboardChild();
            if (dfMobile == null || !dfMobile.IsSetup)
                return;

            MobileEnemy visualMobileEnemy = dfMobile.Enemy;
            MobileTeams currentTeam = visualMobileEnemy.Team;

            if (ExternalVisualEnemyId >= 0 &&
                GameObjectHelper.EnemyDict.TryGetValue(ExternalVisualEnemyId, out MobileEnemy externalVisual))
            {
                visualMobileEnemy = externalVisual;
                visualMobileEnemy.Gender = EnemyGender;
                visualMobileEnemy.Reactions = EnemyReaction;
                visualMobileEnemy.Team = currentTeam;
            }

            if (ExternalVisualMaleTexture >= 0)
                visualMobileEnemy.MaleTexture = ExternalVisualMaleTexture;
            if (ExternalVisualFemaleTexture >= 0)
                visualMobileEnemy.FemaleTexture = ExternalVisualFemaleTexture;

            if (ExternalVisualRangedFlags >= 0)
            {
                visualMobileEnemy.HasRangedAttack1 = (ExternalVisualRangedFlags & 1) != 0;
                visualMobileEnemy.HasRangedAttack2 = (ExternalVisualRangedFlags & 2) != 0;
                visualMobileEnemy.CastsMagic = (ExternalVisualRangedFlags & 4) != 0;
            }

            dfMobile.SetEnemy(
                DaggerfallUnity.Instance,
                visualMobileEnemy,
                EnemyReaction,
                ClassicSpawnDistanceType);
            clientVisualSettingsApplied = true;
            ApplySyncedSeducerTransformation();

            if (ExternalVisualRangedFlags >= 0)
            {
                EnemyMotor motor = GetComponent<EnemyMotor>();
                if (motor != null)
                {
                    motor.hasBowAttack =
                        visualMobileEnemy.HasRangedAttack1 &&
                        (!visualMobileEnemy.CastsMagic || visualMobileEnemy.HasRangedAttack2);
                }
            }

            EnemySounds enemySounds = GetComponent<EnemySounds>();
            if (enemySounds != null)
            {
                enemySounds.MoveSound = (SoundClips)dfMobile.Enemy.MoveSound;
                enemySounds.BarkSound = (SoundClips)dfMobile.Enemy.BarkSound;
                enemySounds.AttackSound = (SoundClips)dfMobile.Enemy.AttackSound;
            }
        }

        void OnExternalSpawnDisplayNameChanged(string previous, string current)
        {
            ApplyExternalSpawnDisplayName();

            if (!string.IsNullOrEmpty(current))
            {
                global::ExternalFoeLifetimeDiagnostics diag = global::ExternalFoeLifetimeDiagnostics.Attach(
                    gameObject,
                    isServer ? "SERVER_EXTERNAL_SYNC_NAME" : "CLIENT_AUTHORITATIVE_EXTERNAL",
                    ExternalSpawnOriginNetId);
                if (diag != null)
                    diag.Mark("EXTERNAL_DISPLAY_NAME_SYNC");
            }
        }

        uint GetExternalSpawnLocalPeerNetId()
        {
            try
            {
                if (NetworkServer.active && NetworkServer.localConnection != null &&
                    NetworkServer.localConnection.identity != null)
                    return NetworkServer.localConnection.identity.netId;
            }
            catch { }

            try
            {
                if (NetworkClient.active && NetworkClient.localPlayer != null)
                    return NetworkClient.localPlayer.netId;
            }
            catch { }

            return PlayerMultiplayer.GetLocalPlayerNetIdSafe();
        }

        string GetExternalSpawnNeutralName()
        {
            return $"DaggerfallEnemy [{EnemyType}]";
        }

        void ApplyExternalSpawnDisplayName()
        {
            if (string.IsNullOrEmpty(ExternalSpawnDisplayName))
                return;

            uint localPeerNetId = GetExternalSpawnLocalPeerNetId();
            gameObject.name = localPeerNetId == ExternalSpawnOriginNetId
                ? ExternalSpawnDisplayName
                : GetExternalSpawnNeutralName();
        }

        void OnDestroy()
        {
            if (ShouldLogGuardState) LogGuardState("local-destroy");
            // Host/server destroys are already authoritative and Mirror propagates them.
            // This relay is only for a pure client whose local mod directly destroys
            // an externally supplied foe that originated from that same client.
            if (NetworkServer.active ||
                !NetworkClient.active ||
                !NetworkClient.isConnected ||
                !NetworkClient.ready)
                return;

            uint originNetId = ExternalSpawnOriginNetId != 0U
                ? ExternalSpawnOriginNetId
                : cachedExternalLifecycleOriginNetId;

            NetworkIdentity identity = GetComponent<NetworkIdentity>();
            uint enemyNetId =
                identity != null && identity.netId != 0U
                    ? identity.netId
                    : cachedExternalLifecycleNetId;

            if (originNetId == 0U || enemyNetId == 0U ||
                string.IsNullOrEmpty(ExternalSpawnDisplayName))
                return;

            NetworkIdentity localPlayerIdentity = NetworkClient.localPlayer;
            uint localPlayerNetId =
                localPlayerIdentity != null ? localPlayerIdentity.netId : 0U;

            if (localPlayerNetId == 0U || originNetId != localPlayerNetId)
                return;

            // Mirror removes server-driven despawns from NetworkClient.spawned before
            // Unity invokes OnDestroy(). If this entry is still present, the object was
            // destroyed locally and Mirror never sent that destruction to the server.
            if (!NetworkClient.spawned.ContainsKey(enemyNetId))
                return;

            PlayerMultiplayer player = PlayerMultiplayer.GetLocalPlayerForCommand(
                "external foe local destroy");
            if (player == null || !player.isLocalPlayer)
                return;

            // The local object is already being destroyed outside Mirror. Remove its
            // stale registry entry now; the server's later DestroyMessage can safely no-op.
            NetworkClient.spawned.Remove(enemyNetId);

            Debug.Log(
                $"[ExternalFoeMP] Origin client locally destroyed external foe " +
                $"netId={enemyNetId}; requesting authoritative server destroy.");

            player.CmdDestroyOriginExternalFoe(enemyNetId);
        }

        // The standard CreateFoe/FoeSpawner path supplies AlliedToPlayer without
        // an explicit SpawnTeamOverride. Both forms of spawn allegiance use the
        // same authoritative provocation mechanism. Do not include an ordinary
        // enemy that has merely been pacified, or managed crime guards.
        private bool HasSpawnAllegianceToBreak()
        {
            return !IsManagedCityGuard &&
                (SpawnTeamOverride == (int)MobileTeams.PlayerAlly ||
                (SpawnTeamOverride < 0 && AlliedToPlayer));
        }

        // Called by EnemyMotor on actual provocation, not a received hostility
        // snapshot. Ordinary and explicitly allied spawns can both retaliate.
        public void HandleSpawnAllyProvocation(DaggerfallEntityBehaviour attacker)
        {
            if (!HasSpawnAllegianceToBreak() || attacker == null) return;
            bool localPlayer = GameManager.Instance != null && attacker == GameManager.Instance.PlayerEntityBehaviour;
            bool networkPlayer = attacker.GetComponentInParent<PlayerMultiplayer>() != null;
            if (!localPlayer && !networkPlayer) return;
            if (!NetworkServer.active && !NetworkClient.active) return;
            if (isServer)
                BreakSpawnAllegiance();
            else if (isClient && localPlayer)
            {
                // Combat may be reported by a non-owner, just like hostility/pacify.
                // Keep the local team coherent immediately; the host publishes it.
                BreakSpawnAllegiance();
                CmdProvokeSpawnAlly();
            }
        }

        void BreakSpawnAllegiance()
        {
            var behaviour = GetComponent<DaggerfallEntityBehaviour>();
            var entity = behaviour != null ? behaviour.Entity as EnemyEntity : null;
            MobileEnemy defaults;
            if (entity == null || !GameObjectHelper.EnemyDict.TryGetValue(entity.MobileEnemy.ID, out defaults)) return;
            if (defaults.Team == MobileTeams.PlayerAlly) return;
            SpawnTeamOverride = (int)defaults.Team;
            AlliedToPlayer = false;
            ApplySpawnTeamOverride();
            var motor = GetComponent<EnemyMotor>();
            if (motor != null) motor.IsHostile = true;
            ApplyBackingHostilityReaction(true);
            if (isServer) SyncedMotorIsHostile = true;
            Debug.Log($"[SpawnAllegiance] Player provoked '{name}'; team={defaults.Team}, allied=false, net={netId}, server={isServer}.");
        }

        [Command(requiresAuthority = false)]
        void CmdProvokeSpawnAlly(NetworkConnectionToClient sender = null)
        {
            if (!HasSpawnAllegianceToBreak() || sender == null || sender.identity == null) return;
            var player = sender.identity.GetComponent<PlayerMultiplayer>();
            var position = sender.identity.GetComponent<PositionMultiplayer>();
            var world = GetComponent<EnemyWorldPosition>();
            if (player == null || position == null || world == null || !world.initialized) return;
            double dx = ((double)position.x - world.worldX) / 40.0;
            double dz = ((double)position.z - world.worldZ) / 40.0;
            if (dx * dx + dz * dz > 200.0 * 200.0 ||
                Mathf.Abs(sender.identity.transform.position.y - transform.position.y) > 100f) return;
            BreakSpawnAllegiance();
            var attacker = sender.identity.GetComponent<DaggerfallEntityBehaviour>();
            var motor = GetComponent<EnemyMotor>();
            if (motor != null && attacker != null) motor.MakeEnemyHostileToAttacker(attacker);
        }

        void OnSpawnTeamOverrideChanged(int previous, int current)
        {
            ApplySpawnTeamOverride();
        }

        public void ApplySpawnTeamOverride()
        {
            if (SpawnTeamOverride < 0 || !System.Enum.IsDefined(typeof(MobileTeams), SpawnTeamOverride))
                return;
            var behaviour = GetComponent<DaggerfallEntityBehaviour>();
            var enemy = behaviour != null ? behaviour.Entity as EnemyEntity : null;
            if (enemy == null) return;
            MobileTeams team = (MobileTeams)SpawnTeamOverride;
            MobileEnemy mobile = enemy.MobileEnemy;
            mobile.Team = team;
            enemy.SetMobileEnemy(mobile);
            enemy.Team = team;
        }
        [SyncVar] public byte ClassicSpawnDistanceType = 0;

        // Server-authored city-watch encounter membership. Empty means this enemy
        // is not part of the MP crime guard system; "|" is a retained passive guard.
        // Delimited player netIds are independent of the guard's simulation owner.
        [SyncVar(hook = nameof(OnGuardTargetsChanged))]
        private string guardTargets = string.Empty;
        public bool IsManagedCityGuard => !string.IsNullOrEmpty(guardTargets);
        public bool HasGuardTargets => IsManagedCityGuard && guardTargets.Length > 1;
        public uint GuardMembershipRevision { get; private set; }
        // Etiquette success is not a resolved encounter. Retain the guard until
        // that player's court/respawn resolution (or disconnect) clears it.
        public bool CanRetireGuardEncounter => IsManagedCityGuard && !HasGuardTargets &&
            pacifiedGuardPlayers.Count == 0 && !SyncedMotorIsHostile;

        // Rev8 diagnostics only. Include CityWatch copies before their managed
        // membership SyncVar arrives, so initialization ordering is visible.
        private uint guardDiagnosticNetId;
        public bool ShouldLogGuardState => (NetworkClient.active || NetworkServer.active) &&
            (IsManagedCityGuard || EnemyType == MobileTypes.Knight_CityWatch);

        public void LogGuardState(string phase, string detail = "")
        {
            if (!ShouldLogGuardState) return;
            if (netId != 0) guardDiagnosticNetId = netId;
            var motor = GetComponent<EnemyMotor>();
            var behaviour = GetComponent<DaggerfallEntityBehaviour>();
            var enemy = behaviour != null ? behaviour.Entity as EnemyEntity : null;
            var senses = GetComponent<EnemySenses>();
            var world = GetComponent<EnemyWorldPosition>();
            var localIdentity = NetworkClient.active ? NetworkClient.localPlayer : null;
            var owner = isServer && netIdentity != null ? netIdentity.connectionToClient : null;
            Debug.Log($"[GUARDS][State] phase={phase} guard={guardDiagnosticNetId} instance={GetInstanceID()} frame={Time.frameCount} server={isServer} client={isClient} authority={hasAuthority} localPlayer={(localIdentity != null ? localIdentity.netId.ToString() : "none")} ownerConn={(owner != null ? owner.connectionId.ToString() : "none")} requester={(world != null ? world.requesterNetId.ToString() : "none")} managed={IsManagedCityGuard} targets='{guardTargets}' synced={SyncedMotorIsHostile} motor={(motor != null ? motor.IsHostile.ToString() : "none")} reaction={EnemyReaction} entityReaction={(enemy != null ? enemy.MobileEnemy.Reactions.ToString() : "none")} hp={(enemy != null ? enemy.CurrentHealth.ToString() : "none")} targetNetId={(senses != null ? senses.targetNetId.ToString() : "none")} initialSettings={receivedInitialServerSettings} pendingOwnerChange={hasPendingOwnerHostilityBeforeInitialSettings} pendingOwnerValue={pendingOwnerHostilityBeforeInitialSettings} {detail}");
        }

        private EnemyMotor guardMotor;
        public bool HasGuardTarget(uint playerId)
        {
            return IsManagedCityGuard && guardTargets.Contains(GuardHostility.PlayerToken(playerId));
        }

        public bool IsGuardHostileTo(uint playerId)
        {
            if (!HasGuardTarget(playerId)) return false;
            if (guardMotor == null) guardMotor = GetComponent<EnemyMotor>();
            return guardMotor != null ? guardMotor.IsHostile : SyncedMotorIsHostile;
        }

        [Server]
        public void ServerAddGuardTarget(uint playerId, string reason = "unspecified")
        {
            pacifiedGuardPlayers.Remove(playerId);
            string previous = guardTargets;
            if (!IsManagedCityGuard) guardTargets = "|";
            if (!HasGuardTarget(playerId))
                guardTargets += GuardHostility.PlayerToken(playerId).Substring(1);
            // A new crime or direct provocation can awaken an existing passive guard.
            // Do not force this value every frame: normal mod/DFU hostility writes
            // retain the original synchronization path.
            if (previous != guardTargets || !IsGuardHostileTo(playerId) || !SyncedMotorIsHostile)
            {
                GuardMembershipRevision++;
                Debug.Log($"[GUARDS][Membership] add player={playerId} guard={netId} reason={reason} old={previous} new={guardTargets}");
                SetGuardHostility(true);
                RefreshGuardTargetSelection();
            }
        }

        [Server]
        public void ServerRemoveGuardTarget(uint playerId)
        {
            pacifiedGuardPlayers.Remove(playerId);
            guardPacificationAttempts.Remove(playerId);
            guardPacificationPending.Remove(playerId);
            if (!HasGuardTarget(playerId)) return;
            string previous = guardTargets;
            guardTargets = guardTargets.Replace(GuardHostility.PlayerToken(playerId), "|");
            GuardMembershipRevision++;
            Debug.Log($"[GUARDS][Membership] remove player={playerId} guard={netId} old={previous} new={guardTargets}");
            // A remaining target is not a reason to override a mod's passive state.
            if (!HasGuardTargets) SetGuardHostility(false);
            RefreshGuardTargetSelection();
        }

        [Server]
        private void SetGuardHostility(bool hostile)
        {
            SyncedMotorIsHostile = hostile;
            ApplyHostilityStateLocally(hostile, "city-watch-targets", false);
            LogGuardState("server-membership-applied");
            Debug.Log($"[GUARDS][Targets] guard={netId} targets={guardTargets} hostile={hostile}");
        }

        void OnGuardTargetsChanged(string previous, string current)
        {
            if (ShouldLogGuardState) LogGuardState("membership-hook", $"old='{previous}' new='{current}'");
            if (!isServer && IsManagedCityGuard) RefreshGuardTargetSelection();
        }

        void RefreshGuardTargetSelection()
        {
            // A changed target list invalidates local request deduplication. The
            // server still guarantees only one language attempt per membership.
            guardPacificationRequested.Clear();
            var senses = GetComponent<EnemySenses>();
            if (senses != null) senses.RefreshGuardTargets();
        }

        // Server-only: a wave/reinforcement must not immediately undo a language
        // success. An actual attack, court resolution or full respawn resets it.
        private readonly HashSet<uint> pacifiedGuardPlayers = new HashSet<uint>();
        public bool WasGuardPacifiedBy(uint playerId) => pacifiedGuardPlayers.Contains(playerId);

        [Server]
        private void ServerPacifyGuardTarget(uint playerId)
        {
            ServerRemoveGuardTarget(playerId);
            pacifiedGuardPlayers.Add(playerId);
        }

        private readonly HashSet<uint> guardPacificationRequested = new HashSet<uint>();
        private readonly HashSet<uint> guardPacificationAttempts = new HashSet<uint>();
        private readonly Dictionary<uint, uint> guardPacificationPending = new Dictionary<uint, uint>();
        private uint nextGuardPacificationTicket;

        // Invoked only by the existing simulator's actual detection path. The
        // target's own client evaluates the unmodified DFU formula and skills.
        public void RequestGuardPacification(PlayerMultiplayer target)
        {
            if (target == null || !IsGuardHostileTo(target.netId) ||
                !guardPacificationRequested.Add(target.netId)) return;
            if (isServer) ServerRequestGuardPacification(target);
            else if (isClient && hasAuthority) CmdRequestGuardPacification(target.netId);
        }

        [Command(requiresAuthority = true)]
        private void CmdRequestGuardPacification(uint playerId, NetworkConnectionToClient sender = null)
        {
            if (!IsManagedCityGuard || sender == null || netIdentity.connectionToClient != sender) return;
            NetworkIdentity identity;
            PlayerMultiplayer target = NetworkServer.spawned.TryGetValue(playerId, out identity) && identity != null
                ? identity.GetComponent<PlayerMultiplayer>() : null;
            if (target == null)
            {
                var local = PlayerMultiplayer.GetLocalPlayer();
                if (local != null && local.netId == playerId) target = local;
            }
            ServerRequestGuardPacification(target);
        }

        [Server]
        private void ServerRequestGuardPacification(PlayerMultiplayer target)
        {
            if (target == null || !IsGuardHostileTo(target.netId) ||
                target.LifeState != PlayerMultiplayer.MultiplayerLifeState.Alive ||
                !GuardHostility.SharesGuardLocation(this, target) ||
                GetComponent<QuestResourceBehaviour>() != null ||
                !guardPacificationAttempts.Add(target.netId)) return;
            if (target.isLocalPlayer && NetworkClient.active)
            {
                if (TryLocalGuardPacification()) ServerPacifyGuardTarget(target.netId);
                return;
            }
            if (target.connectionToClient == null) return;
            uint ticket = ++nextGuardPacificationTicket;
            guardPacificationPending[target.netId] = ticket;
            TargetTryGuardPacification(target.connectionToClient, ticket);
        }

        [TargetRpc]
        private void TargetTryGuardPacification(NetworkConnection connection, uint ticket)
        {
            bool success = TryLocalGuardPacification();
            CmdReportGuardPacification(ticket, success);
        }

        [Command(requiresAuthority = false)]
        private void CmdReportGuardPacification(uint ticket, bool success, NetworkConnectionToClient sender = null)
        {
            if (!IsManagedCityGuard || sender == null || sender.identity == null) return;
            var target = sender.identity.GetComponent<PlayerMultiplayer>();
            if (target == null || !guardPacificationPending.TryGetValue(target.netId, out uint pending) || pending != ticket) return;
            guardPacificationPending.Remove(target.netId);
            if (success && HasGuardTarget(target.netId)) ServerPacifyGuardTarget(target.netId);
        }

        private bool TryLocalGuardPacification()
        {
            var behaviour = GetComponent<DaggerfallEntityBehaviour>();
            var enemy = behaviour != null ? behaviour.Entity as EnemyEntity : null;
            var player = GameManager.Instance.PlayerEntity;
            if (enemy == null || player == null || GetComponent<QuestResourceBehaviour>() != null) return false;
            DFCareer.Skills languageSkill = enemy.GetLanguageSkill();
            if (languageSkill == DFCareer.Skills.None) return false;
            if (FormulaHelper.CalculateEnemyPacification(player, languageSkill))
            {
                var enemyName = TextManager.Instance.GetLocalizedEnemyName(enemy.MobileEnemy.ID);
                var languageSkillName = DaggerfallUnity.Instance.TextProvider.GetSkillName(languageSkill);
                DaggerfallUI.AddHUDText(TextManager.Instance.GetLocalizedText("languagePacified").Replace("%e", enemyName).Replace("%s", languageSkillName), 5);
                player.TallySkill(languageSkill, 3);
                return true;
            }
            if (languageSkill != DFCareer.Skills.Etiquette && languageSkill != DFCareer.Skills.Streetwise)
                player.TallySkill(languageSkill, 1);
            return false;
        }

        private float nextGuardProvocationReport;

        public void ReportGuardProvocation(DaggerfallEntityBehaviour attacker)
        {
            if (!IsManagedCityGuard || attacker == null) return;
            PlayerMultiplayer player = GuardHostility.ResolvePlayer(attacker);
            if (player == null) return;
            // Even if this guard already targets the attacker, nearby guards may
            // have arrived since the previous attack and should be able to join.
            if (isServer) GuardHostility.ServerProvokeNearbyGuards(this, player);
            else if (isClient && player.isLocalPlayer && Time.unscaledTime >= nextGuardProvocationReport)
            {
                nextGuardProvocationReport = Time.unscaledTime + 0.25f;
                CmdProvokeCityGuard();
            }
        }

        [Command(requiresAuthority = false)]
        void CmdProvokeCityGuard(NetworkConnectionToClient sender = null)
        {
            if (!IsManagedCityGuard || sender == null || sender.identity == null) return;
            var player = sender.identity.GetComponent<PlayerMultiplayer>();
            // Actual attack is local in DFU; accept the sender's own provocation only.
            GuardHostility.ServerProvokeNearbyGuards(this, player);
        }

// Live hostility sync + inspector/debug visibility
[SyncVar(hook = nameof(OnSyncedHostilityChanged))]
public bool SyncedMotorIsHostile = false;
public bool SpawnedMotorIsHostile = false;
public bool CurrentMotorIsHostile = false;
public bool LastAppliedMotorIsHostile = false;

private bool lastObservedIsHostile = false;
private bool suppressLocalHostilityReport = false;
private float nextAllowedHostilityReportTime = 0f;
private bool hasPendingOwnerHostilityBeforeInitialSettings = false;
private bool pendingOwnerHostilityBeforeInitialSettings = false;

[SyncVar(hook = nameof(OnSyncedYChanged))]
public float syncedInitialY;

// Server-authored spawn health baseline.
// This is set by the host before NetworkServer.Spawn() for networked enemies, especially CreateFoe wave spawns.
// Clients apply this as both CurrentHealth and MaxHealth as soon as the object starts, before UI/combat can keep a local roll.
[SyncVar(hook = nameof(OnSyncedSpawnHealthChanged))]
public int SyncedSpawnHealth = 0;

// Requester/player level used when rolling class/human enemy health.
// Monsters still use their own fixed mobile enemy level/health.
[SyncVar] public int SpawnScalingLevel = 0;

private static int activeDungeonSpawnScalingLevel = 0;

public static int PushDungeonSpawnScalingLevel(int level)
{
    int previous = activeDungeonSpawnScalingLevel;
    activeDungeonSpawnScalingLevel = level > 0 ? Mathf.Clamp(level, 1, 100) : 0;
    return previous;
}

public static void RestoreDungeonSpawnScalingLevel(int previous)
{
    activeDungeonSpawnScalingLevel = previous > 0 ? Mathf.Clamp(previous, 1, 100) : 0;
}

private int GetEffectiveSpawnScalingLevel()
{
    if (SpawnScalingLevel > 0)
        return Mathf.Clamp(SpawnScalingLevel, 1, 100);

    if (activeDungeonSpawnScalingLevel > 0)
        return Mathf.Clamp(activeDungeonSpawnScalingLevel, 1, 100);

    return 0;
}

private void OnSyncedYChanged(float oldY, float newY)
{
    transform.position = new Vector3(transform.position.x, newY, transform.position.z);

    EnemyMotor motor = GetComponent<EnemyMotor>();
    if (motor != null)
        motor.LastGroundedY = newY;

    Debug.Log($"[SetupDemoEnemy] Y corrected to syncedInitialY: {newY}");
}


private void OnSyncedSpawnHealthChanged(int oldValue, int newValue)
{
    if (newValue <= 0)
        return;

    QueueAuthoritativeSpawnHealthApply(newValue, isServer ? "syncvar-host" : "syncvar-client");
}

public void ServerCaptureAuthoritativeSpawnHealth()
{
    if (!isServer)
        return;

    if (!TryGetComponent(out DaggerfallEntityBehaviour entityBehaviour) || !(entityBehaviour.Entity is EnemyEntity enemyEntity))
    {
        Debug.LogWarning($"[SpawnHealthDbg][WaveServerCaptureMissingEntity] enemy='{gameObject.name}'");
        return;
    }

    int authoritativeHealth = enemyEntity.CurrentHealth;
    if (authoritativeHealth <= 0)
        authoritativeHealth = enemyEntity.MaxHealth;

    if (authoritativeHealth <= 0)
    {
        MobileEnemy me = enemyEntity.MobileEnemy;
        authoritativeHealth = Mathf.Max(me.MinHealth, me.MaxHealth);
    }

    if (authoritativeHealth <= 0)
    {
        Debug.LogWarning($"[SpawnHealthDbg][WaveServerCaptureInvalid] enemy='{gameObject.name}' cur={enemyEntity.CurrentHealth} max={enemyEntity.MaxHealth}");
        return;
    }

    SyncedSpawnHealth = authoritativeHealth;
    entityBehaviour.ApplyAuthoritativeSpawnHealthAndMax(authoritativeHealth);

    MobileEnemy after = enemyEntity.MobileEnemy;
    Debug.Log($"[SpawnHealthDbg][WaveServerCapture] enemy='{gameObject.name}' syncedSpawnHealth={SyncedSpawnHealth} cur={enemyEntity.CurrentHealth} min={after.MinHealth} max={after.MaxHealth}");
}

private void ApplySyncedSpawnHealthAsMax(int authoritativeHealth, string reason)
{
    if (authoritativeHealth <= 0)
        return;

    if (!TryGetComponent(out DaggerfallEntityBehaviour entityBehaviour) || !(entityBehaviour.Entity is EnemyEntity enemyEntity))
    {
        Debug.Log($"[SpawnHealthDbg][SyncedSpawnHealthDeferred] enemy='{gameObject.name}' reason={reason} hp={authoritativeHealth} entity=missing");
        return;
    }

    entityBehaviour.ApplyAuthoritativeSpawnHealthAndMax(authoritativeHealth);

    MobileEnemy after = enemyEntity.MobileEnemy;
    Debug.Log($"[SpawnHealthDbg][SyncedSpawnHealthApplied] enemy='{gameObject.name}' reason={reason} hp={authoritativeHealth} cur={enemyEntity.CurrentHealth} min={after.MinHealth} max={after.MaxHealth}");
}






private void OnSyncedHostilityChanged(bool oldValue, bool newValue)
{
    if (ShouldLogGuardState) LogGuardState("hostility-hook", $"old={oldValue} new={newValue}");
    // The server already owns/applies its live EnemyMotor state. The hook is for
    // pure client copies consuming the server-published state; applying it again
    // on a listen host can incorrectly retarget a remote-owned enemy to the host.
    if (!isClient || isServer)
        return;

    Debug.Log($"[SetupDemoEnemy][HostilitySync] SyncVar changed on {(isServer ? "host" : "client")} enemy='{gameObject.name}' old={oldValue} new={newValue}");
    ApplyHostilityStateLocally(newValue, "syncvar");
}

private void ApplyHostilityStateLocally(bool makeHostile, string reason, bool assignLocalPlayerAsAttacker = true)
{
    if (IsManagedCityGuard)
        assignLocalPlayerAsAttacker = false;
    EnemyMotor motor = GetComponent<EnemyMotor>();
    if (motor == null)
        return;

    if (ShouldLogGuardState) LogGuardState("apply-hostility-before", $"reason={reason} requested={makeHostile}");
    suppressLocalHostilityReport = true;
    try
    {
        if (makeHostile)
        {
            var playerAttacker = GameManager.Instance != null ? GameManager.Instance.PlayerEntityBehaviour : null;
            // A spawner's hostile reaction is not evidence the local player hit
            // it. Player allies can attack OTHER hostile teams. An ordinary ally
            // with no explicit team override must also retain its allegiance here.
            // Observers must retain the synchronized state even outside the enemy's building.
            // A rejected local target must never discard that state.
            motor.IsHostile = true;
            if (assignLocalPlayerAsAttacker && playerAttacker != null && SpawnTeamOverride < 0 && !AlliedToPlayer &&
                EnemyWorldPosition.CanInteract(gameObject, playerAttacker.gameObject))
                motor.MakeEnemyHostileToAttacker(playerAttacker);
        }
        else
        {
            motor.IsHostile = false;
        }

        ApplyBackingHostilityReaction(makeHostile);
        if (IsManagedCityGuard && !makeHostile)
        {
            var senses = GetComponent<EnemySenses>();
            if (senses != null) senses.RefreshGuardTargets();
        }

        LastAppliedMotorIsHostile = motor.IsHostile;
        CurrentMotorIsHostile = motor.IsHostile;
        Debug.Log($"[SetupDemoEnemy][HostilitySync] Applied locally enemy='{gameObject.name}' reason={reason} current={motor.IsHostile}");
    }
    finally
    {
        suppressLocalHostilityReport = false;
        lastObservedIsHostile = motor != null && motor.IsHostile;
        nextAllowedHostilityReportTime = Time.time + 0.15f;
    }
    if (ShouldLogGuardState) LogGuardState("apply-hostility-after", $"reason={reason} requested={makeHostile}");
}

private void ApplyBackingHostilityReaction(bool makeHostile)
{
    MobileReactions reaction = makeHostile ? MobileReactions.Hostile : MobileReactions.Passive;

    // Publish the matching reaction for late join/settings repair only on the server.
    if (isServer)
        EnemyReaction = reaction;

    // EnemyMotor.Start() and later motor re-enables read MobileEnemy.Reactions.
    // Keep that backing value aligned so an accepted passive state cannot bounce
    // straight back to the spawn-time hostile reaction.
    DaggerfallEntityBehaviour behaviour = GetComponent<DaggerfallEntityBehaviour>();
    if (behaviour != null && behaviour.Entity is EnemyEntity enemyEntity)
    {
        MobileEnemy mobileEnemy = enemyEntity.MobileEnemy;
        mobileEnemy.Reactions = reaction;
        enemyEntity.SetMobileEnemy(mobileEnemy);
    }
}

private IEnumerator InitHostilitySyncState()
{
    float timeout = 2f;
    float elapsed = 0f;
    while (elapsed < timeout)
    {
        EnemyMotor motor = GetComponent<EnemyMotor>();
        if (motor != null)
        {
            if (ShouldLogGuardState) LogGuardState("init-hostility-before");
            CurrentMotorIsHostile = motor.IsHostile;
            lastObservedIsHostile = motor.IsHostile;

            if (isServer)
            {
                SpawnedMotorIsHostile = motor.IsHostile;
                SyncedMotorIsHostile = motor.IsHostile;
                LastAppliedMotorIsHostile = motor.IsHostile;
                Debug.Log($"[SetupDemoEnemy][HostilitySync] Init on server enemy='{gameObject.name}' spawned={motor.IsHostile}");
            }
            else
            {
                ApplyHostilityStateLocally(SyncedMotorIsHostile, "init");
            }
            if (ShouldLogGuardState) LogGuardState("init-hostility-after");
            yield break;
        }

        yield return null;
        elapsed += Time.deltaTime;
    }
}

[Command(requiresAuthority = false)]
private void CmdReportHostilityState(bool isHostile, NetworkConnectionToClient sender = null)
{
    if (!isServer) return;

    // Any player can legitimately trigger language-based pacification when this enemy
    // attacks them, even when another client currently owns movement simulation.
    // Keep this authority-free and accept the reporting client just like the original
    // multiplayer behaviour. The server still applies the state before publishing it.
    if (sender == null)
    {
        Debug.LogWarning($"[SetupDemoEnemy][HostilitySync] Rejected report without sender enemy='{gameObject.name}' requested={isHostile}");
        return;
    }

    // Apply the accepted state to the server motor and its backing reaction before
    // publishing the SyncVar. Otherwise Update() sees the old server motor value and
    // immediately mirrors that stale value back over the owner's report.
    if (ShouldLogGuardState) LogGuardState("server-received-hostility-report", $"requested={isHostile} senderConn={sender.connectionId} senderPlayer={(sender.identity != null ? sender.identity.netId.ToString() : "none")}");
    ApplyHostilityStateLocally(isHostile, "client-report-server", false);

    if (SyncedMotorIsHostile != isHostile)
    {
        Debug.Log($"[SetupDemoEnemy][HostilitySync] Client reported change enemy='{gameObject.name}' old={SyncedMotorIsHostile} new={isHostile} sender={sender.connectionId}");
        SyncedMotorIsHostile = isHostile;
    }
    if (ShouldLogGuardState) LogGuardState("server-received-hostility-report-after");
}

public void ApplyInitialSyncedHostility(bool isHostile)
{
    // The full settings RPC carries a spawn-time snapshot which can already be stale
    // if language pacification happened while settings were in flight. The live SyncVar
    // is canonical unless the movement owner already observed a newer local transition
    // before the settings payload rebuilt the enemy entity.
    bool syncedState = SyncedMotorIsHostile;
    bool stateToApply = hasPendingOwnerHostilityBeforeInitialSettings
        ? pendingOwnerHostilityBeforeInitialSettings
        : syncedState;

    if (ShouldLogGuardState) LogGuardState("initial-settings-hostility", $"rpc={isHostile} selected={stateToApply}");
    SpawnedMotorIsHostile = syncedState;
    ApplyHostilityStateLocally(
        stateToApply,
        hasPendingOwnerHostilityBeforeInitialSettings ? "initial-preserved-owner-change" : "initial-syncvar");

    if (hasPendingOwnerHostilityBeforeInitialSettings && isClientOnly && hasAuthority)
    {
        hasPendingOwnerHostilityBeforeInitialSettings = false;
        CmdReportHostilityState(stateToApply);
    }

    if (isHostile != stateToApply)
        Debug.Log($"[SetupDemoEnemy][HostilitySync] Ignored stale initial RPC hostility enemy='{gameObject.name}' rpc={isHostile} applied={stateToApply} syncVar={syncedState}");
}

        DaggerfallEntityBehaviour entityBehaviour;
        private bool receivedInitialServerSettings = false;
        private bool clientVisualSettingsApplied = false;
        private bool hasPendingAuthoritativeSpawnHealth = false;
        private int pendingAuthoritativeSpawnHealth = 0;
        private Coroutine pendingAuthoritativeHealthCoroutine = null;

        // One-shot host-authoritative health repair.
        // This is intentionally not a continuous sync. The server sends current/max once after spawn,
        // and the client applies/queues it to repair build-only cases where local enemy setup starts at 0 HP.
        private bool serverSentOneShotSpawnHealthRepair = false;
        private bool hasPendingOneShotAuthoritativeHealthRepair = false;
        private int pendingOneShotAuthoritativeCurrentHealth = 0;
        private int pendingOneShotAuthoritativeMaxHealth = 0;
        private float pendingOneShotAuthoritativeHealthValidUntil = 0f;
        private Coroutine pendingOneShotAuthoritativeHealthCoroutine = null;

        public GameObject LightAura;

        void Awake()
        {
            // Must have an entity behaviour
            entityBehaviour = GetComponent<DaggerfallEntityBehaviour>();
            if (!entityBehaviour)
                gameObject.AddComponent<DaggerfallEntityBehaviour>();
        }
		
		
		
				
[SyncVar(hook = nameof(OnDungeonEnemyChanged))]
public bool isDungeonEnemy = false;

        public bool HasReceivedInitialServerSettings()
        {
            return receivedInitialServerSettings;
        }

        public void MarkInitialServerSettingsApplied()
        {
            receivedInitialServerSettings = true;
            clientVisualSettingsApplied = true;
            ApplySpawnTeamOverride();
            if (ShouldLogGuardState) LogGuardState("initial-settings-complete");
        }

        // Called immediately before the full settings payload recreates the local
        // EnemyEntity. This captures language/pacify changes that happened during
        // spawn setup so the older payload cannot erase them before they are reported.
        public void CaptureOwnerHostilityBeforeInitialSettings()
        {
            if (!isClientOnly || !hasAuthority || receivedInitialServerSettings)
                return;

            EnemyMotor motor = GetComponent<EnemyMotor>();
            if (motor == null)
                return;

            if (motor.IsHostile == lastObservedIsHostile)
            {
                hasPendingOwnerHostilityBeforeInitialSettings = false;
                return;
            }

            hasPendingOwnerHostilityBeforeInitialSettings = true;
            pendingOwnerHostilityBeforeInitialSettings = motor.IsHostile;
            if (ShouldLogGuardState) LogGuardState("capture-pre-settings-owner-change");
            Debug.Log($"[SetupDemoEnemy][HostilitySync] Preserved pre-settings owner change enemy='{gameObject.name}' old={lastObservedIsHostile} new={motor.IsHostile}");
        }

        public void SetPendingAuthoritativeSpawnHealth(int value)
        {
            if (value <= 0)
                return;

            hasPendingAuthoritativeSpawnHealth = true;
            pendingAuthoritativeSpawnHealth = value;
        }

        private void QueueAuthoritativeSpawnHealthApply(int value, string reason)
        {
            if (value <= 0)
                return;

            SetPendingAuthoritativeSpawnHealth(value);

            if (pendingAuthoritativeHealthCoroutine == null && isActiveAndEnabled)
                pendingAuthoritativeHealthCoroutine = StartCoroutine(ApplyPendingAuthoritativeHealthWhenReady(reason));
        }

        private IEnumerator ApplyPendingAuthoritativeHealthWhenReady(string reason)
        {
            float timeout = 20f;
            float elapsed = 0f;

            while (elapsed < timeout && hasPendingAuthoritativeSpawnHealth)
            {
                if (entityBehaviour == null)
                    entityBehaviour = GetComponent<DaggerfallEntityBehaviour>();

                if (entityBehaviour != null && entityBehaviour.Entity is EnemyEntity)
                {
                    int hp = pendingAuthoritativeSpawnHealth;
                    ApplySyncedSpawnHealthAsMax(hp, reason + "-queued");
                    hasPendingAuthoritativeSpawnHealth = false;
                    pendingAuthoritativeSpawnHealth = 0;
                    pendingAuthoritativeHealthCoroutine = null;
                    yield break;
                }

                yield return null;
                elapsed += Time.deltaTime;
            }

            if (hasPendingAuthoritativeSpawnHealth)
            {
                Debug.LogWarning($"[SpawnHealthDbg][PendingHealthTimeout] enemy='{gameObject.name}' reason={reason} hp={pendingAuthoritativeSpawnHealth} entityReady={(entityBehaviour != null && entityBehaviour.Entity is EnemyEntity)}");
            }

            pendingAuthoritativeHealthCoroutine = null;
        }

private void OnDungeonEnemyChanged(bool oldValue, bool newValue)
{
    Debug.Log($"[SetupDemoEnemy] isDungeonEnemy changed: {oldValue} → {newValue}");

  /*  if (newValue)
        StartCoroutine(DelayedMoveToDungeon());*/
}

/*private IEnumerator DelayedMoveToDungeon()
{
    yield return new WaitForSeconds(0.5f); // Short delay to ensure setup
    MoveToDungeon();
}*/



private IEnumerator ServerSendOneShotSpawnHealthRepair()
{
    if (!isServer || serverSentOneShotSpawnHealthRepair)
        yield break;

    serverSentOneShotSpawnHealthRepair = true;

    // Let RDB/dungeon enemy setup, parent moves, and normal spawn SyncVars/RPCs run first.
    yield return new WaitForSeconds(1.0f);

    float elapsed = 0f;
    const float timeout = 2.0f;

    while (elapsed < timeout)
    {
        DaggerfallEntityBehaviour serverEntityBehaviour = GetComponent<DaggerfallEntityBehaviour>();
        if (serverEntityBehaviour != null && serverEntityBehaviour.Entity is EnemyEntity enemyEntity)
        {
            MobileEnemy mobileEnemy = enemyEntity.MobileEnemy;
            int authoritativeMax = Mathf.Max(enemyEntity.MaxHealth, mobileEnemy.MaxHealth, enemyEntity.CurrentHealth, serverEntityBehaviour.currentHealth);
            int authoritativeCurrent = Mathf.Max(enemyEntity.CurrentHealth, serverEntityBehaviour.currentHealth);

            if (authoritativeMax > 0)
            {
                // If the server side somehow has a max but no current during the spawn window, prefer max.
                // In the reported bug the host sees the correct non-zero current, so this should normally send 16/16, 12/12, etc.
                if (authoritativeCurrent <= 0)
                    authoritativeCurrent = authoritativeMax;

                authoritativeCurrent = Mathf.Clamp(authoritativeCurrent, 0, authoritativeMax);

                Debug.Log($"[SpawnHealthDbg][ServerOneShotRepairSend] enemy='{gameObject.name}' netId={(TryGetComponent(out NetworkIdentity ni) ? ni.netId.ToString() : "none")} cur={authoritativeCurrent} max={authoritativeMax} isDungeon={isDungeonEnemy}");
                RpcOneShotAuthoritativeHealthRepair(authoritativeCurrent, authoritativeMax);
                yield break;
            }
        }

        yield return new WaitForSeconds(0.1f);
        elapsed += 0.1f;
    }

    Debug.LogWarning($"[SpawnHealthDbg][ServerOneShotRepairNoEntity] enemy='{gameObject.name}' netId={(TryGetComponent(out NetworkIdentity missingNi) ? missingNi.netId.ToString() : "none")} could not read authoritative health.");
}

[ClientRpc]
public void RpcOneShotAuthoritativeHealthRepair(int authoritativeCurrent, int authoritativeMax)
{
    if (authoritativeMax <= 0)
        return;

    authoritativeMax = Mathf.Max(authoritativeMax, authoritativeCurrent, 1);
    authoritativeCurrent = Mathf.Clamp(authoritativeCurrent, 0, authoritativeMax);

    // Host already owns the authoritative value; this repair is for remote clients.
    if (isServer)
        return;

    hasPendingOneShotAuthoritativeHealthRepair = true;
    pendingOneShotAuthoritativeCurrentHealth = authoritativeCurrent;
    pendingOneShotAuthoritativeMaxHealth = authoritativeMax;
    pendingOneShotAuthoritativeHealthValidUntil = Time.time + 5.0f;

    Debug.Log($"[SpawnHealthDbg][ClientOneShotRepairReceived] enemy='{gameObject.name}' netId={(TryGetComponent(out NetworkIdentity ni) ? ni.netId.ToString() : "none")} cur={authoritativeCurrent} max={authoritativeMax}");

    if (!TryApplyPendingOneShotAuthoritativeHealthRepair("rpc-received"))
    {
        if (pendingOneShotAuthoritativeHealthCoroutine == null && isActiveAndEnabled)
            pendingOneShotAuthoritativeHealthCoroutine = StartCoroutine(ApplyPendingOneShotAuthoritativeHealthRepairWhenReady());
    }
}

private bool TryApplyPendingOneShotAuthoritativeHealthRepair(string reason)
{
    if (!hasPendingOneShotAuthoritativeHealthRepair)
        return true;

    if (Time.time > pendingOneShotAuthoritativeHealthValidUntil)
    {
        Debug.LogWarning($"[SpawnHealthDbg][ClientOneShotRepairExpired] enemy='{gameObject.name}' reason={reason} cur={pendingOneShotAuthoritativeCurrentHealth} max={pendingOneShotAuthoritativeMaxHealth}");
        hasPendingOneShotAuthoritativeHealthRepair = false;
        pendingOneShotAuthoritativeCurrentHealth = 0;
        pendingOneShotAuthoritativeMaxHealth = 0;
        return true;
    }

    if (entityBehaviour == null)
        entityBehaviour = GetComponent<DaggerfallEntityBehaviour>();

    if (entityBehaviour == null || !(entityBehaviour.Entity is EnemyEntity))
    {
        Debug.Log($"[SpawnHealthDbg][ClientOneShotRepairDeferred] enemy='{gameObject.name}' reason={reason} cur={pendingOneShotAuthoritativeCurrentHealth} max={pendingOneShotAuthoritativeMaxHealth} entityReady=false");
        return false;
    }

    int current = pendingOneShotAuthoritativeCurrentHealth;
    int max = Mathf.Max(pendingOneShotAuthoritativeMaxHealth, current, 1);
    current = Mathf.Clamp(current, 0, max);

    entityBehaviour.ApplyAuthoritativeHealthCurrentAndMax(current, max);

    if (entityBehaviour.Entity is EnemyEntity enemyAfter)
    {
        MobileEnemy mobileAfter = enemyAfter.MobileEnemy;
        Debug.Log($"[SpawnHealthDbg][ClientOneShotRepairApplied] enemy='{gameObject.name}' reason={reason} cur={enemyAfter.CurrentHealth} min={mobileAfter.MinHealth} max={mobileAfter.MaxHealth}");
    }

    // Consume the network repair. This is intentionally one-shot, not a permanent health override.
    hasPendingOneShotAuthoritativeHealthRepair = false;
    pendingOneShotAuthoritativeCurrentHealth = 0;
    pendingOneShotAuthoritativeMaxHealth = 0;
    return true;
}

private IEnumerator ApplyPendingOneShotAuthoritativeHealthRepairWhenReady()
{
    while (hasPendingOneShotAuthoritativeHealthRepair && Time.time <= pendingOneShotAuthoritativeHealthValidUntil)
    {
        if (TryApplyPendingOneShotAuthoritativeHealthRepair("queued"))
        {
            pendingOneShotAuthoritativeHealthCoroutine = null;
            yield break;
        }

        yield return null;
    }

    if (hasPendingOneShotAuthoritativeHealthRepair)
        TryApplyPendingOneShotAuthoritativeHealthRepair("queued-timeout");

    pendingOneShotAuthoritativeHealthCoroutine = null;
}



public override void OnStartServer()
{
    base.OnStartServer();
    CaptureSpawnEquipment();

    // Late-join fix:
    // If this enemy was spawned by normal DFU/GameObjectHelper code, its DaggerfallEntity/MobileUnit
    // can already be correct while the SetupDemoEnemy SyncVars are still prefab/default values.
    // Mirror only sends SyncVars to late joiners, not your original local setup calls, so copy the
    // authoritative EnemyEntity data into SyncVars before clients spawn this object.
    DaggerfallEntityBehaviour serverEntityBehaviour = GetComponent<DaggerfallEntityBehaviour>();
    if (serverEntityBehaviour != null && serverEntityBehaviour.Entity is EnemyEntity enemyEntity)
    {
        MobileEnemy mobileEnemy = enemyEntity.MobileEnemy;

        MobileEnemy enemyDefinition;
        if (!EnemyBasics.GetEnemy((MobileTypes)mobileEnemy.ID, out enemyDefinition))
        {
            Debug.LogError($"[SetupDemoEnemy] ERROR: Unknown enemy ID {mobileEnemy.ID}!");
            return;
        }

        // Preserve the ally flag supplied by normal CreateFoe callers when
        // there is no explicit team override. The backing MobileEnemy.Team and
        // Entity.Team must agree on both host and clients before provocation.
        mobileEnemy.Team = SpawnTeamOverride >= 0 && System.Enum.IsDefined(typeof(MobileTeams), SpawnTeamOverride)
            ? (MobileTeams)SpawnTeamOverride
            : (AlliedToPlayer && !IsManagedCityGuard ? MobileTeams.PlayerAlly : enemyDefinition.Team);
        enemyEntity.SetMobileEnemy(mobileEnemy);
        if (SpawnTeamOverride < 0 && AlliedToPlayer && !IsManagedCityGuard)
            enemyEntity.Team = MobileTeams.PlayerAlly;

        EnemyType = (MobileTypes)mobileEnemy.ID;
        EnemyGender = mobileEnemy.Gender;
        EnemyReaction = mobileEnemy.Reactions;

        Debug.Log($"[SetupDemoEnemy] (Server) Published enemy SyncVars: Type={EnemyType}, Gender={EnemyGender}, Reaction={EnemyReaction}, ID={mobileEnemy.ID}");
    }

    ApplySpawnTeamOverride();

    // Safety net for any server spawn path that did not manually capture HP before NetworkServer.Spawn().
    // For correct initial spawn payloads, prefer calling ServerCaptureAuthoritativeSpawnHealth() before spawn.
    ServerCaptureAuthoritativeSpawnHealth();

    if (ShouldLogGuardState) LogGuardState("server-start");
    StartCoroutine(InitHostilitySyncState());
    StartCoroutine(ServerSendOneShotSpawnHealthRepair());
}


		
		
public override void OnStartClient()
{
    base.OnStartClient();
    if (ShouldLogGuardState) LogGuardState("client-start");
    if (IsManagedCityGuard && !isServer) ApplyHostilityStateLocally(SyncedMotorIsHostile, "city-watch-start", false);
    CacheExternalLifecycleIdentity();
    ApplyExternalSpawnDisplayName();

    if (!string.IsNullOrEmpty(ExternalSpawnDisplayName))
    {
        EnemyWorldPosition diagWorld = GetComponent<EnemyWorldPosition>();
        global::ExternalFoeLifetimeDiagnostics diag = global::ExternalFoeLifetimeDiagnostics.Attach(
            gameObject,
            isServer ? "HOST_CLIENT_EXTERNAL_COPY" : "CLIENT_AUTHORITATIVE_EXTERNAL",
            diagWorld != null ? diagWorld.requesterNetId : 0U);
        if (diag != null)
            diag.Mark("SETUP_ON_START_CLIENT");
    }

    Debug.Log($"[OnStartClient] SetupDemoEnemy started on client: {gameObject.name}");

    if (TryGetComponent(out DaggerfallEntityBehaviour startEntityBehaviour) && startEntityBehaviour.Entity is EnemyEntity startEnemyEntity)
    {
        MobileEnemy startMobileEnemy = startEnemyEntity.MobileEnemy;
        Debug.Log($"[SpawnHealthDbg][ClientOnStart] enemy='{gameObject.name}' netId={(TryGetComponent(out NetworkIdentity ni) ? ni.netId.ToString() : "none")} cur={startEnemyEntity.CurrentHealth} min={startMobileEnemy.MinHealth} max={startMobileEnemy.MaxHealth} gender={EnemyGender} reaction={EnemyReaction}");
    }

    // Apply host-authored spawn health immediately on clients.
    // This removes the local random max/current roll before the normal full settings RPC arrives.
    if (!isServer && SyncedSpawnHealth > 0)
        QueueAuthoritativeSpawnHealthApply(SyncedSpawnHealth, "OnStartClient");

    if (isServer)
        return;

    StartCoroutine(ApplySpawnSyncVarsAsVisualFallback());
    StartCoroutine(InitHostilitySyncState());
    StartCoroutine(RequestEnemySettingsWithRetry());
    StartCoroutine(WaitForEnemyEntity());

    // ✅ Move enemy under "Dungeon" parent if necessary
   /* if (isDungeonEnemy)
        MoveToDungeon();*/
}





public bool IsClientEnemyVisualReadyForAnimation()
{
    if (!clientVisualSettingsApplied)
        return false;

    MobileUnit mobile = GetMobileBillboardChild();
    if (mobile == null || !mobile.IsSetup)
        return false;

    return entityBehaviour != null && entityBehaviour.Entity is EnemyEntity;
}

private IEnumerator ApplySpawnSyncVarsAsVisualFallback()
{
    // This runs for late joiners before the full server settings RPC returns.
    // It prevents DaggerfallMobileUnit from staying in its prefab/default state
    // (e.g. Rat with zero frames) long enough to crash on attack animation RPCs.
    float timeout = 20.0f;
    float elapsed = 0f;

    while (elapsed < timeout && !clientVisualSettingsApplied)
    {
        if (DaggerfallUnity.Instance != null && GameManager.Instance != null && GetMobileBillboardChild() != null)
        {
            if (SyncedSpawnHealth > 0)
                SetPendingAuthoritativeSpawnHealth(SyncedSpawnHealth);

            ApplyEnemySettings(EnemyType, EnemyReaction, EnemyGender, ClassicSpawnDistanceType, AlliedToPlayer);
            clientVisualSettingsApplied = true;

            if (SyncedSpawnHealth > 0)
                ApplySyncedSpawnHealthAsMax(SyncedSpawnHealth, "spawn-syncvar-visual-fallback");

            Debug.Log($"[SetupDemoEnemy][LateJoinVisualFallback] Applied spawn SyncVars locally: enemy='{gameObject.name}' type={EnemyType} reaction={EnemyReaction} gender={EnemyGender}");
            yield break;
        }

        yield return null;
        elapsed += Time.deltaTime;
    }

    if (!clientVisualSettingsApplied)
        Debug.LogWarning($"[SetupDemoEnemy][LateJoinVisualFallback] Could not apply visual setup before timeout for enemy='{gameObject.name}' type={EnemyType}");
}

private PlayerMultiplayer FindLocalPlayerMultiplayerForCommand()
{
    if (PlayerMultiplayer.localPlayer != null && PlayerMultiplayer.localPlayer.isLocalPlayer)
        return PlayerMultiplayer.localPlayer;

    PlayerMultiplayer[] players = FindObjectsOfType<PlayerMultiplayer>();
    for (int i = 0; i < players.Length; i++)
    {
        if (players[i] != null && players[i].isLocalPlayer)
            return players[i];
    }

    return null;
}

private IEnumerator RequestEnemySettingsWithRetry()
{
    NetworkIdentity enemyNetIdentity = GetComponent<NetworkIdentity>();
    if (enemyNetIdentity == null)
    {
        Debug.LogError("[RequestEnemySettingsWithRetry] Enemy NetworkIdentity is NULL!");
        yield break;
    }

    PlayerMultiplayer playerMultiplayer = null;
    float waitForLocalPlayerTimeout = 20f;
    float elapsed = 0f;

    while (elapsed < waitForLocalPlayerTimeout)
    {
        playerMultiplayer = FindLocalPlayerMultiplayerForCommand();
        if (playerMultiplayer != null && NetworkClient.ready && enemyNetIdentity.netId != 0)
            break;

        yield return null;
        elapsed += Time.deltaTime;
    }

    if (playerMultiplayer == null || !playerMultiplayer.isLocalPlayer)
    {
        Debug.LogError($"[RequestEnemySettingsWithRetry] No local PlayerMultiplayer found for enemy='{gameObject.name}'. Cannot send Command.");
        yield break;
    }

    int attempts = 0;
    while (!receivedInitialServerSettings)
    {
        if (enemyNetIdentity == null || enemyNetIdentity.netId == 0)
        {
            yield return null;
            continue;
        }

        attempts++;
        Debug.Log($"[RequestEnemySettingsWithRetry] Requesting full settings for enemy='{gameObject.name}' netId={enemyNetIdentity.netId} (Attempt {attempts})...");
        playerMultiplayer.CmdRequestApplyEnemySettings(enemyNetIdentity.netId);

        float delay = attempts < 60 ? 0.25f : 1.0f;
        yield return new WaitForSeconds(delay);

        if (attempts == 60 && !receivedInitialServerSettings)
        {
            Debug.LogWarning($"[RequestEnemySettingsWithRetry] Still waiting for full settings for enemy='{gameObject.name}' netId={enemyNetIdentity.netId}. Continuing slow retry instead of giving up.");
        }
    }

    Debug.Log($"[RequestEnemySettingsWithRetry] Received full settings for enemy='{gameObject.name}'.");
}

private IEnumerator WaitForEnemyEntity()
{
    float waitTime = 0f;
    float maxWait = 1.5f; // Maximum time to wait for enemy setup

    while (waitTime < maxWait)
    {
        yield return new WaitForSeconds(0.2f); // Check every 0.2 seconds
        waitTime += 0.2f;

        DaggerfallEntityBehaviour entityBehaviour = GetComponent<DaggerfallEntityBehaviour>();
        if (entityBehaviour != null && entityBehaviour.Entity is EnemyEntity)
        {
            EnemyEntity enemyEntity = entityBehaviour.Entity as EnemyEntity;
            Debug.Log($"[SetupDemoEnemy] (Client) Enemy spawned with Team: {enemyEntity.Team}");
            yield break; // ✅ Exit loop if enemyEntity is found
        }
    }

    Debug.LogError("[SetupDemoEnemy] (Client) Failed to retrieve EnemyEntity after multiple attempts!");
}

/*	
private void MoveToDungeon()
{
    GameObject dungeonParent = GameObject.Find("Dungeon");

    if (dungeonParent && dungeonParent.activeInHierarchy)
    {
        transform.SetParent(dungeonParent.transform);
        Debug.Log($"[SetupDemoEnemy] Moved {name} under 'Dungeon' on client.");
    }
    else
    {
        StartCoroutine(WaitForDungeon());
    }
}*/

private IEnumerator WaitForDungeon()
{
    GameObject dungeonParent;

    // Wait until the Dungeon GameObject is active
    while ((dungeonParent = GameObject.Find("Dungeon")) == null || !dungeonParent.activeInHierarchy)
    {
        Debug.Log($"[SetupDemoEnemy] Waiting for 'Dungeon' to become active...");
        yield return new WaitForSeconds(0.5f); // Check every 0.5 seconds
    }

    // Once active, move the enemy
    transform.SetParent(dungeonParent.transform);
    Debug.Log($"[SetupDemoEnemy] Moved {name} under 'Dungeon' after activation.");
}
	


		

       /* void Start()
        {
            // Disable this game object if missing mobile setup
            MobileUnit dfMobile = GetMobileBillboardChild();
            if (dfMobile == null)
                this.gameObject.SetActive(false);
            if (!dfMobile.IsSetup)
                this.gameObject.SetActive(false);
        }*/


        enum ControllerJustification
        {
            TOP,
            CENTER,
            BOTTOM
        }

        static void AdjustControllerHeight(CharacterController controller, float newHeight, ControllerJustification justification)
        {
            Vector3 newCenter = controller.center;
            switch (justification)
            {
                case ControllerJustification.TOP:
                    newCenter.y -= (newHeight - controller.height) / 2;
                    break;

                case ControllerJustification.BOTTOM:
                    newCenter.y += (newHeight - controller.height) / 2;
                    break;

                case ControllerJustification.CENTER:
                    // do nothing, centered is normal CharacterController behavior
                    break;
            }
            controller.height = newHeight;
            controller.center = newCenter;
        }


        // Preserve equipment/hostility synchronization while per-frame polling is suspended.
        public void TickDormantNetworkObserver(DaggerfallEntityBehaviour behaviour, EnemyMotor motor)
        {
            if (enabled || !gameObject.activeInHierarchy || behaviour == null) return;
            EnemyEntity enemy = behaviour.Entity as EnemyEntity;
            // The regular paths already regard an unchanged entity/payload as complete.
            // Test those cached values before entering serialization/component lookup paths.
            if (isServer && !equipmentCaptureFailed && enemy != null &&
                !ReferenceEquals(equipmentCapturedEntity, enemy)) CaptureSpawnEquipment();
            if (isClientOnly && !string.IsNullOrEmpty(syncedSpawnEquipment) && enemy != null &&
                (!ReferenceEquals(equipmentAppliedEntity, enemy) || equipmentAppliedPayload != syncedSpawnEquipment))
                ApplySpawnEquipment();
            RefreshNetworkHostility(motor);
        }

        private void Update()
        {
            CaptureSpawnEquipment();
            ApplySpawnEquipment();
            RefreshNetworkHostility(GetComponent<EnemyMotor>());
        }

        private void RefreshNetworkHostility(EnemyMotor motor)
        {
            if (motor == null) return;
            CurrentMotorIsHostile = motor.IsHostile;

            if (isServer)
            {
                if (SyncedMotorIsHostile != motor.IsHostile)
                {
                    Debug.Log($"[SetupDemoEnemy][HostilitySync] Server mirror enemy='{gameObject.name}' old={SyncedMotorIsHostile} new={motor.IsHostile}");
                    if (ShouldLogGuardState) LogGuardState("server-mirror", $"requested={motor.IsHostile}");
                    ApplyBackingHostilityReaction(motor.IsHostile);
                    SyncedMotorIsHostile = motor.IsHostile;
                }

                lastObservedIsHostile = motor.IsHostile;
            }
            else if (isClientOnly)
            {
                if (suppressLocalHostilityReport)
                    return;

                if (!receivedInitialServerSettings)
                {
                    // Before full settings arrive, only the movement owner has a valid
                    // gameplay motor. Non-owner copies can still show prefab/default
                    // hostility here, so never publish those setup values.
                    if (hasAuthority)
                    {
                        hasPendingOwnerHostilityBeforeInitialSettings = motor.IsHostile != lastObservedIsHostile;
                        if (hasPendingOwnerHostilityBeforeInitialSettings)
                            pendingOwnerHostilityBeforeInitialSettings = motor.IsHostile;
                    }
                    return;
                }

                if (motor.IsHostile != lastObservedIsHostile)
                {
                    if (Time.time < nextAllowedHostilityReportTime)
                        return;

                    Debug.Log($"[SetupDemoEnemy][HostilitySync] Client local change enemy='{gameObject.name}' old={lastObservedIsHostile} new={motor.IsHostile}");
                    lastObservedIsHostile = motor.IsHostile;
                    if (ShouldLogGuardState) LogGuardState("client-send-hostility-report", $"requested={motor.IsHostile}");
                    CmdReportHostilityState(motor.IsHostile);
                }
            }
        }

        /// <summary>
        /// Sets up enemy based on current settings.
        /// </summary>
        public void ApplyEnemySettings(MobileGender gender)
        {
            DaggerfallUnity dfUnity = DaggerfallUnity.Instance;
            Dictionary<int, MobileEnemy> enemyDict = GameObjectHelper.EnemyDict;

            if (!enemyDict.TryGetValue((int)EnemyType, out MobileEnemy mobileEnemy))
                return;

            if (AlliedToPlayer)
                mobileEnemy.Team = MobileTeams.PlayerAlly;
            if (SpawnTeamOverride >= 0 && System.Enum.IsDefined(typeof(MobileTeams), SpawnTeamOverride))
                mobileEnemy.Team = (MobileTeams)SpawnTeamOverride;

            mobileEnemy.Gender = gender;
            mobileEnemy.Reactions = EnemyReaction;

            // Externally supplied foes can have a caller-selected visual that differs
            // from their gameplay entity type. Keep entity setup on mobileEnemy, while
            // feeding the optional visual template only to MobileUnit.SetEnemy().
            MobileEnemy visualMobileEnemy = mobileEnemy;
            if (ExternalVisualEnemyId >= 0 &&
                enemyDict.TryGetValue(ExternalVisualEnemyId, out MobileEnemy externalVisual))
            {
                visualMobileEnemy = externalVisual;
                visualMobileEnemy.Gender = gender;
                visualMobileEnemy.Reactions = EnemyReaction;
                visualMobileEnemy.Team = mobileEnemy.Team;
            }

            if (ExternalVisualMaleTexture >= 0)
                visualMobileEnemy.MaleTexture = ExternalVisualMaleTexture;
            if (ExternalVisualFemaleTexture >= 0)
                visualMobileEnemy.FemaleTexture = ExternalVisualFemaleTexture;

            if (ExternalVisualRangedFlags >= 0)
            {
                visualMobileEnemy.HasRangedAttack1 = (ExternalVisualRangedFlags & 1) != 0;
                visualMobileEnemy.HasRangedAttack2 = (ExternalVisualRangedFlags & 2) != 0;
                visualMobileEnemy.CastsMagic = (ExternalVisualRangedFlags & 4) != 0;
            }

            // Find mobile unit in children
            MobileUnit dfMobile = GetMobileBillboardChild();
            if (dfMobile != null)
            {
                // Setup mobile billboard
                Vector2 size = Vector2.one;
                dfMobile.SetEnemy(dfUnity, visualMobileEnemy, EnemyReaction, ClassicSpawnDistanceType);
                clientVisualSettingsApplied = true;

                if (ExternalVisualRangedFlags >= 0)
                {
                    EnemyMotor motor = GetComponent<EnemyMotor>();
                    if (motor != null)
                    {
                        motor.hasBowAttack =
                            visualMobileEnemy.HasRangedAttack1 &&
                            (!visualMobileEnemy.CastsMagic || visualMobileEnemy.HasRangedAttack2);
                    }
                }

                // Setup controller
                CharacterController controller = GetComponent<CharacterController>();
                if (controller)
                {
                    // Set base height from sprite
                    size = dfMobile.GetSize();
                    controller.height = size.y;

                    // Reduce height of flying creatures as their wing animation makes them taller than desired
                    // This helps them get through doors while aiming for player eye height
                    if (dfMobile.Enemy.Behaviour == MobileBehaviour.Flying)
                        // (in frame 0 wings are in high position, assume body is  the lower half)
                        AdjustControllerHeight(controller, controller.height / 2, ControllerJustification.BOTTOM);

                    // Limit minimum controller height
                    // Stops very short characters like rats from being walked upon
                    if (controller.height < 1.6f)
                        AdjustControllerHeight(controller, 1.6f, ControllerJustification.BOTTOM);

                    controller.gameObject.layer = LayerMask.NameToLayer("Enemies");
                }

                // Setup sounds
                EnemySounds enemySounds = GetComponent<Game.EnemySounds>();
                if (enemySounds)
                {
                    enemySounds.MoveSound = (SoundClips)dfMobile.Enemy.MoveSound;
                    enemySounds.BarkSound = (SoundClips)dfMobile.Enemy.BarkSound;
                    enemySounds.AttackSound = (SoundClips)dfMobile.Enemy.AttackSound;
                }

                MeshRenderer meshRenderer = dfMobile.GetComponent<MeshRenderer>();
                if (meshRenderer)
                {
                    if (dfMobile.Enemy.Behaviour == MobileBehaviour.Spectral)
                    {
                        meshRenderer.material.shader = Shader.Find(MaterialReader._DaggerfallGhostShaderName);
                        meshRenderer.material.SetFloat("_Cutoff", 0.1f);
                    }
                    if (dfMobile.Enemy.NoShadow)
                    {
                        meshRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    }
                    if (dfMobile.Enemy.GlowColor != null)
                    {
                        meshRenderer.receiveShadows = false;
                        GameObject enemyLightGameObject = Instantiate(LightAura);
                        enemyLightGameObject.transform.parent = dfMobile.transform;
                        enemyLightGameObject.transform.localPosition = new Vector3(0, 0.3f, 0.2f);
                        Light enemyLight = enemyLightGameObject.GetComponent<Light>();
                        enemyLight.color = (Color)dfMobile.Enemy.GlowColor;
                        enemyLight.shadows = DaggerfallUnity.Settings.DungeonLightShadows ? LightShadows.Soft : LightShadows.None;
                    }
                }

                // Setup entity
                int effectiveSpawnScalingLevel = GetEffectiveSpawnScalingLevel();
                if (NetworkServer.active && SpawnScalingLevel <= 0 && effectiveSpawnScalingLevel > 0)
                    SpawnScalingLevel = effectiveSpawnScalingLevel;

                if (entityBehaviour)
                {
                    EnemyEntity entity = new EnemyEntity(entityBehaviour);
                    entityBehaviour.Entity = entity;

                    // Enemies are initially added to same world context as player
                    entity.WorldContext = GameManager.Instance.PlayerEnterExit.WorldContext;

                    int enemyIndex = (int)EnemyType;
                    if (enemyIndex >= 0 && enemyIndex <= 42)
                    {
                        entityBehaviour.EntityType = EntityTypes.EnemyMonster;
                        entity.SetEnemyCareer(mobileEnemy, entityBehaviour.EntityType, effectiveSpawnScalingLevel);
                    }
                    else if (enemyIndex >= 128 && enemyIndex <= 146)
                    {
                        entityBehaviour.EntityType = EntityTypes.EnemyClass;
                        entity.SetEnemyCareer(mobileEnemy, entityBehaviour.EntityType, effectiveSpawnScalingLevel);
                    }
                    else if (DaggerfallEntity.GetCustomCareerTemplate(enemyIndex) != null)
                    {
                        if (DaggerfallEntity.IsClassEnemyId(enemyIndex))
                        {
                            entityBehaviour.EntityType = EntityTypes.EnemyClass;
                        }
                        else
                        {
                            entityBehaviour.EntityType = EntityTypes.EnemyMonster;
                        }
                        entity.SetEnemyCareer(mobileEnemy, entityBehaviour.EntityType, effectiveSpawnScalingLevel);
                    }
                    else
                    {
                        entityBehaviour.EntityType = EntityTypes.None;
                    }
                }


                if (entityBehaviour != null && entityBehaviour.Entity is EnemyEntity appliedEnemy && hasPendingAuthoritativeSpawnHealth)
                {
                    MobileEnemy authoritativeMobile = appliedEnemy.MobileEnemy;
                    authoritativeMobile.MaxHealth = pendingAuthoritativeSpawnHealth;
                    if (authoritativeMobile.MinHealth > authoritativeMobile.MaxHealth)
                        authoritativeMobile.MinHealth = authoritativeMobile.MaxHealth;
                    appliedEnemy.SetMobileEnemy(authoritativeMobile);
                    appliedEnemy.MaxHealth = pendingAuthoritativeSpawnHealth;
                    appliedEnemy.CurrentHealth = pendingAuthoritativeSpawnHealth;
                    entityBehaviour.ApplyAuthoritativeSpawnHealthAndMax(pendingAuthoritativeSpawnHealth);
                    hasPendingAuthoritativeSpawnHealth = false;
                    pendingAuthoritativeSpawnHealth = 0;
                }

                if (entityBehaviour != null && entityBehaviour.Entity is EnemyEntity appliedEnemyEntity)
                {
                    MobileEnemy appliedMobileEnemy = appliedEnemyEntity.MobileEnemy;
                    Debug.Log($"[SpawnHealthDbg][ApplyEnemySettings] enemy='{gameObject.name}' cur={appliedEnemyEntity.CurrentHealth} min={appliedMobileEnemy.MinHealth} max={appliedMobileEnemy.MaxHealth} gender={EnemyGender} reaction={EnemyReaction}");
                }

                // If the one-shot repair arrived before this ApplyEnemySettings call recreated Entity,
                // consume it here so late visual/entity setup cannot leave the client at 0/max HP.
                if (hasPendingOneShotAuthoritativeHealthRepair)
                    TryApplyPendingOneShotAuthoritativeHealthRepair("after-apply-settings");

                ApplySpawnEquipment();

                // Add special behaviour for Daedra Seducer mobiles once.
                if (dfMobile.Enemy.ID == (int)MobileTypes.DaedraSeducer &&
                    dfMobile.GetComponent<DaedraSeducerMobileBehaviour>() == null)
                {
                    dfMobile.gameObject.AddComponent<DaedraSeducerMobileBehaviour>();
                }

                // The SyncVar can arrive before this mobile/entity rebuild finishes (especially
                // for late joiners). Reapply the retained event once the billboard is ready.
                ApplySyncedSeducerTransformation();
            }
        }

        /// <summary>
        /// Change enemy settings and configure in a single call.
        /// </summary>
        /// <param name="enemyType">Enemy type.</param>
public void ApplyEnemySettings(MobileTypes enemyType, MobileReactions enemyReaction, MobileGender gender, byte classicSpawnDistanceType = 0, bool alliedToPlayer = false)
{
    EnemyType = enemyType;
    EnemyReaction = IsManagedCityGuard ? (SyncedMotorIsHostile ? MobileReactions.Hostile : MobileReactions.Passive) : enemyReaction;
    EnemyGender = gender;
    ClassicSpawnDistanceType = classicSpawnDistanceType;
    AlliedToPlayer = alliedToPlayer;

    Debug.Log($"[ApplyEnemySettings] Applied settings: Type={enemyType}, Reaction={enemyReaction}, Gender={gender}, AlliedToPlayer={alliedToPlayer}, SpawnScalingLevel={SpawnScalingLevel}");

    if (ShouldLogGuardState) LogGuardState("apply-enemy-settings-before", $"requestedReaction={enemyReaction}");
    ApplyEnemySettings(gender);
    if (ShouldLogGuardState) LogGuardState("apply-enemy-settings-after", $"requestedReaction={enemyReaction}");
}

// Multiplayer-only extension used by host-authored quest/dungeon foe spawning.
// Keep this separate from the public DFU ApplyEnemySettings() signature so compiled
// DFU mods can continue to call the original five-argument method.
public void ApplyEnemySettingsWithScalingLevel(
    MobileTypes enemyType,
    MobileReactions enemyReaction,
    MobileGender gender,
    byte classicSpawnDistanceType,
    bool alliedToPlayer,
    int spawnScalingLevel)
{
    if (spawnScalingLevel > 0)
        SpawnScalingLevel = Mathf.Clamp(spawnScalingLevel, 1, 100);

    ApplyEnemySettings(enemyType, enemyReaction, gender, classicSpawnDistanceType, alliedToPlayer);
}

        /// <summary>
        /// Change enemy settings and configure in a single call.
        /// </summary>
        public void ApplyEnemySettings(EntityTypes entityType, int careerIndex, MobileGender gender, bool isHostile = true, bool alliedToPlayer = false)
        {
            // Get mobile type based on entity type and career index
            MobileTypes mobileType;

            // For classic enemies, careerIndex is equal to enemyId for monsters, or enemyId - 128 for class enemies (ex: Mage, enemyId=128, careerIndex=0)
            // For custom enemies, we just always store the enemyId in careerIndex, even if class type
            if (careerIndex < 256)
            {                
                if (entityType == EntityTypes.EnemyMonster)
                    mobileType = (MobileTypes)careerIndex;
                else if (entityType == EntityTypes.EnemyClass)
                    mobileType = (MobileTypes)(careerIndex + 128);
                else
                    return;
            }
            else
            {
                mobileType = (MobileTypes)careerIndex;
            }

            MobileReactions enemyReaction = (isHostile) ? MobileReactions.Hostile : MobileReactions.Passive;
            MobileGender enemyGender = gender;

            ApplyEnemySettings(mobileType, enemyReaction, enemyGender, alliedToPlayer: alliedToPlayer);
        }

        public void AlignToGround()
        {
            CharacterController controller = GetComponent<CharacterController>();
            if (controller != null)
                GameObjectHelper.AlignControllerToGround(controller);
        }

        /// <summary>
        /// Finds mobile billboard or custom implementation in children.
        /// </summary>
        /// <returns>Mobile Unit component.</returns>
        public MobileUnit GetMobileBillboardChild()
        {
#if UNITY_EDITOR
            // Get component from prefab in edit mode
            if (!Application.isPlaying)
                return GetComponentInChildren<DaggerfallMobileUnit>();
#endif

            // Get default or custom implementation
            return GetComponent<DaggerfallEnemy>().MobileUnit;
        }
    }
}


