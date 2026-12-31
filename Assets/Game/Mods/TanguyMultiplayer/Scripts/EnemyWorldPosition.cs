using UnityEngine;
using DaggerfallConnect.Arena2;
using DaggerfallConnect.Utility;
using DaggerfallWorkshop.Game;
using Mirror;

public class EnemyWorldPosition : NetworkBehaviour
{
    // Presentation identity is captured at spawn, not inferred from a moving
    // requester later. It does not change world coordinates, parenting or authority.
    [SyncVar] public string PresentationDungeonInstanceId = string.Empty;
    [SyncVar] public PositionMultiplayer.PartyLocationState PresentationLocationState = PositionMultiplayer.PartyLocationState.Unknown;
    [SyncVar] public int PresentationBuildingKey;
    [SyncVar] public int PresentationMapId = -1;
    [SyncVar] public string PresentationRegionName = string.Empty;
    [SyncVar] public string PresentationLocationName = string.Empty;

    [Server]
    public void SetPresentationDungeon(DaggerfallWorkshop.DaggerfallDungeon dungeon)
    {
        if (dungeon == null || string.IsNullOrEmpty(dungeon.DungeonInstanceId)) return;
        PresentationLocationState = PositionMultiplayer.PartyLocationState.DungeonInterior;
        PresentationDungeonInstanceId = dungeon.DungeonInstanceId;
        PresentationBuildingKey = 0;
        PresentationMapId = -1;
        PresentationRegionName = PresentationLocationName = string.Empty;
    }

    private void CapturePresentationContext(PositionMultiplayer source, bool dungeon, bool interior, bool useParent = true)
    {
        if (dungeon)
        {
            PresentationMapId = -1;
            PresentationBuildingKey = 0;
            var parentDungeon = useParent ? GetComponentInParent<DaggerfallWorkshop.DaggerfallDungeon>() : null;
            if (parentDungeon != null && !string.IsNullOrEmpty(parentDungeon.DungeonInstanceId))
            {
                SetPresentationDungeon(parentDungeon);
                return;
            }
            // An already-stamped stationary enemy keeps its own instance identity.
            if (!string.IsNullOrEmpty(PresentationDungeonInstanceId)) return;
            if (source != null && source.EnemyInterestState == PositionMultiplayer.PartyLocationState.DungeonInterior &&
                !string.IsNullOrEmpty(source.EnemyInterestDungeonId))
            {
                PresentationDungeonInstanceId = source.EnemyInterestDungeonId;
                PresentationLocationState = PositionMultiplayer.PartyLocationState.DungeonInterior;
            }
            return;
        }
        PresentationDungeonInstanceId = string.Empty;
        PresentationBuildingKey = 0;
        PresentationMapId = -1;
        PresentationRegionName = PresentationLocationName = string.Empty;
        PresentationLocationState = PositionMultiplayer.PartyLocationState.Unknown;
        if (interior && source != null &&
            source.EnemyInterestState == PositionMultiplayer.PartyLocationState.BuildingInterior &&
            source.EnemyInterestBuildingKey != 0)
        {
            PresentationLocationState = PositionMultiplayer.PartyLocationState.BuildingInterior;
            PresentationBuildingKey = source.EnemyInterestBuildingKey;
            PresentationMapId = source.NpcBuildingRevealMapID;
            PresentationRegionName = source.EnemyInterestRegion;
            PresentationLocationName = source.EnemyInterestLocation;
        }
    }

    // The address is shared across parties and across NPC and owned versions of a house.
    public bool IsBuildingSpawn => isInteriorSpawn && !isDungeonSpawn;
    public bool HasBuildingIdentity => IsBuildingSpawn && PresentationMapId >= 0 && PresentationBuildingKey != 0;

    public bool MatchesPlayerContext(PositionMultiplayer player)
    {
        if (player == null || !player.EnemyInterestLocationKnown) return false;
        bool playerInside = player.EnemyInterestState == PositionMultiplayer.PartyLocationState.BuildingInterior;
        if (!IsBuildingSpawn)
            return !playerInside && (isDungeonSpawn || player.EnemyInterestState != PositionMultiplayer.PartyLocationState.DungeonInterior);
        return HasBuildingIdentity && playerInside && PresentationMapId == player.NpcBuildingRevealMapID &&
            PresentationBuildingKey == player.EnemyInterestBuildingKey;
    }

    public bool MatchesLocalContext()
    {
        var gm = GameManager.Instance;
        var enter = gm != null ? gm.PlayerEnterExit : null;
        if (enter == null) return false;
        if (!IsBuildingSpawn) return !enter.IsPlayerInsideBuilding && (isDungeonSpawn || !enter.IsPlayerInsideDungeon);
        return HasBuildingIdentity && PositionMultiplayer.LocalBuildingMatches(PresentationMapId, PresentationBuildingKey);
    }

    // Shared by sensing and damage paths, including PlayerAdvanced's physical body.
    // Only building boundaries are added here; existing dungeon/quest rules remain.
    public static bool CanInteract(GameObject source, GameObject target)
    {
        if ((!NetworkServer.active && !NetworkClient.active) || source == null || target == null) return true;
        var from = source.GetComponentInParent<EnemyWorldPosition>();
        var to = target.GetComponentInParent<EnemyWorldPosition>();
        if (from != null && to != null)
        {
            if (!from.IsBuildingSpawn && !to.IsBuildingSpawn) return true;
            return from.HasBuildingIdentity && to.HasBuildingIdentity &&
                from.PresentationMapId == to.PresentationMapId && from.PresentationBuildingKey == to.PresentationBuildingKey;
        }
        var world = from != null ? from : to;
        if (world == null) return true;
        var other = from != null ? target : source;
        var player = other.GetComponentInParent<PositionMultiplayer>();
        if (player != null)
        {
            if (player.isLocalPlayer && NetworkClient.active) return world.MatchesLocalContext();
            return world.MatchesPlayerContext(player);
        }
        // Non-network local actors share the locally loaded scene, including PlayerAdvanced.
        return world.MatchesLocalContext();
    }

    [SyncVar] public int worldX;

    [SyncVar] public Vector3 intendedSpawnPos = Vector3.zero; // CreateFoe suggested spawn position
    [SyncVar] public bool isCreateFoeWaveSpawn = false;             // mark for resnap-on-authority
    // Separate from the one-shot CreateFoe floor-settle marker above.
    // Only a single marker quest foe whose Foe resource is actually restrained
    // may be held at its spawn point while passive. This is cleared permanently
    // by DynamicEnemyAuthority as soon as the foe becomes hostile/released.
    [SyncVar] public bool isFixedQuestFoeRestrained = false;
    [SyncVar] public int worldZ;

    // NEW: who asked for this spawn & whether it was in an interior/dungeon
    [SyncVar] public bool isInteriorSpawn;
    [SyncVar] public uint requesterNetId;
    [SyncVar] public bool worldBakedFromRequester; // optional visibility/debug

    // Dungeon enemies are spawned in an artificial underground Unity space.
    // Their DF world X/Z should be anchored to the dungeon requester/entrance,
    // not calculated from the enemy's underground local X/Z offset.
    [SyncVar] public bool isDungeonSpawn;
    [SyncVar] public bool hasDungeonWorldAnchor;
    [SyncVar] public int dungeonAnchorWorldX;
    [SyncVar] public int dungeonAnchorWorldZ;

    // Once a generated DaggerfallDungeon has stamped imported enemies with its exact
    // entrance anchor, do not allow later requester-position based paths to overwrite
    // that anchor back to a stale tavern/house coordinate. This is metadata only and
    // does not move the enemy or affect authority.
    [SyncVar] public bool dungeonAnchorLocked;

    public DFPosition mapPixel;

    [Header("Debug Spawn Info")]
    public int playerWorldX;
    public int playerWorldZ;
    public Vector3 playerUnityPosition;
    public Vector3 spawnEnemyUnityPosition;

    public bool initialized { get; private set; } = false;

    // Opt-in for retained exterior actors. Their initial placement may span many
    // terrain tiles; it must not be folded into the nearest 819.2-unit frame.
    [SyncVar] public bool PreserveDistantExteriorCoordinates;

    public void SetDistantExteriorCoordinates(int x, int z)
    {
        PreserveDistantExteriorCoordinates = true;
        worldX = x;
        worldZ = z;
        mapPixel = MapsFile.WorldCoordToMapPixel(x, z);
        lastUnityPos = transform.position;
        initialized = true;
    }

    // Track last known Unity position so we can update DF coords incrementally.
    // This avoids problems when enemies are hard-teleported after spawn (quest wave reposition, root reparent, etc.).
    private Vector3 lastUnityPos;

    // Treat sudden large deltas as a teleport and re-bake world coords from the requester/closest player.
    // This prevents DF world coords from being "wrong" after a server-side reposition.
    private const float TeleportRebakeThresholdUnity = 12f;

    // (duplicate block removed)

    // Correct conversion: 1 Unity unit = 40 Daggerfall meters
    private const float UnityToWorldUnit = 40f;

    // For client-owned exterior enemies, the server's Unity transform can pass through
    // intermediate 0<->819 seam frames because NetworkTransform interpolates raw Unity
    // coordinates. Never rebake logical DF worldX/worldZ from that server-side observer
    // transform. The owning client computes the DF position in its own local terrain
    // frame and publishes it here.
    private const float OwnerWorldPublishInterval = 0.10f;
    private float nextOwnerWorldPublishTime = 0f;

    // Fast-travel guard for ordinary, client-owned exterior foes.
    // Keep the existing owner-relative world calculation and 819.2u frame wrapping;
    // reject discontinuities instead of allowing the old enemy to inherit the new GPS.
    // The limits are per accepted publish, not total distance travelled over a session.
    // 800 DF units = 20 Unity metres; 4000 DF units = 100 Unity metres.
    // Normal movement during a 0.1s publish period is far smaller than either.
    private const int OwnerPlayerWorldJumpLimitDF = 800;
    private const int OwnerEnemyWorldJumpLimitDF = 4000;

    // A publisher anchor is scoped to ONE authority period and is advanced ONLY on
    // a plausible publication. After fast travel it stays at the original location
    // until ownership changes; transient seam/frame mismatches can settle and retry.
    private bool ownerPublisherHasReference;
    private int ownerPublisherPlayerX, ownerPublisherPlayerZ;
    private int ownerPublisherEnemyX, ownerPublisherEnemyZ;
    private float nextOwnerPublisherWarningAt;

    // Defense in depth: discard discontinuous (including in-flight) owner commands
    // on the server too. Never use the interpolated server transform for this check.
    private NetworkConnectionToClient serverPublisherOwner;
    private bool serverPublisherHasReference;
    private float nextServerPublisherWarningAt;

    private static long WorldDistanceSquared(int x1, int z1, int x2, int z2)
    {
        long dx = (long)x1 - x2;
        long dz = (long)z1 - z2;
        return dx * dx + dz * dz;
    }

    private static bool ExceedsWorldJump(int x1, int z1, int x2, int z2, int limit)
    {
        return WorldDistanceSquared(x1, z1, x2, z2) > (long)limit * limit;
    }

    private void ResetOwnerPublicationReference()
    {
        ownerPublisherHasReference = false;
        nextOwnerWorldPublishTime = 0f;
        nextOwnerPublisherWarningAt = 0f;
    }

    public override void OnStartAuthority()
    {
        base.OnStartAuthority();
        ResetOwnerPublicationReference();
    }

    public override void OnStopAuthority()
    {
        base.OnStopAuthority();
        ResetOwnerPublicationReference();
    }

    // One exterior map-pixel terrain frame is 32768 DF units = 819.2 Unity units.
    // When baking DF coords from Unity offsets, normalize to the nearest terrain frame
    // so 817 units across a seam is treated like -2 units, not a 32700+ DF-unit jump.
    private const float TerrainFrameUnitySize = 819.2f;
    private const float TerrainFrameHalfUnitySize = TerrainFrameUnitySize * 0.5f;

    private float NormalizeTerrainFrameDelta(float delta)
    {
        // Dungeons use their own anchored/local coordinate space and must never use
        // exterior terrain-frame wrapping. Building interiors are different: a network
        // enemy can be detached to scene root while preserving a Unity pose from the
        // neighbouring floating-origin frame. Normalize that whole +/-819.2 offset before
        // it is converted into a fake +/-32768 DF-unit world jump.
        if (isDungeonSpawn)
            return delta;

        while (delta > TerrainFrameHalfUnitySize)
            delta -= TerrainFrameUnitySize;

        while (delta < -TerrainFrameHalfUnitySize)
            delta += TerrainFrameUnitySize;

        return delta;
    }

    private Vector3 NormalizeExteriorUnityOffset(Vector3 offset)
    {
        offset.x = NormalizeTerrainFrameDelta(offset.x);
        offset.z = NormalizeTerrainFrameDelta(offset.z);
        return offset;
    }

    private bool IsRemoteClientOwnedOnServer()
    {
        if (!isServer)
            return false;

        NetworkIdentity ni = GetComponent<NetworkIdentity>();
        if (ni == null || ni.connectionToClient == null)
            return false;

        NetworkConnectionToClient hostConnection = NetworkServer.localConnection as NetworkConnectionToClient;
        return hostConnection == null || ni.connectionToClient != hostConnection;
    }

    private DynamicEnemyAuthority boundActorAuthority;
    private uint BoundActorOwner()
    {
        if (boundActorAuthority == null)
            boundActorAuthority = GetComponent<DynamicEnemyAuthority>();
        return boundActorAuthority != null ? boundActorAuthority.PersistentOwnerPlayerNetId : 0;
    }

    public bool TryCaptureLocalActorContext(out bool dungeon, out bool interior, out int baseX,
        out int baseZ, out int offsetX, out int offsetZ)
    {
        dungeon = interior = false;
        baseX = baseZ = offsetX = offsetZ = 0;
        GameManager gm = GameManager.Instance;
        if (gm == null || gm.PlayerEnterExit == null || gm.PlayerObject == null || gm.PlayerGPS == null)
            return false;
        dungeon = gm.PlayerEnterExit.IsPlayerInsideDungeon;
        interior = dungeon || gm.PlayerEnterExit.IsPlayerInsideBuilding;
        baseX = gm.PlayerGPS.WorldX;
        baseZ = gm.PlayerGPS.WorldZ;
        if (dungeon)
        {
            var currentDungeon = gm.PlayerEnterExit.Dungeon;
            if (currentDungeon == null || !currentDungeon.HasDungeonWorldAnchor) return false;
            baseX = currentDungeon.DungeonAnchorWorldX;
            baseZ = currentDungeon.DungeonAnchorWorldZ;
        }
        Vector3 offset = transform.position - gm.PlayerObject.transform.position;
        if (!interior)
        {
            offset.x -= Mathf.Round(offset.x / TerrainFrameUnitySize) * TerrainFrameUnitySize;
            offset.z -= Mathf.Round(offset.z / TerrainFrameUnitySize) * TerrainFrameUnitySize;
        }
        offsetX = dungeon ? 0 : Mathf.RoundToInt(offset.x * UnityToWorldUnit);
        offsetZ = dungeon ? 0 : Mathf.RoundToInt(offset.z * UnityToWorldUnit);
        return true;
    }

    [Command(requiresAuthority = true)]
    public void CmdPublishBoundActorContext(bool dungeon, bool interior, int baseX, int baseZ,
        int offsetX, int offsetZ, NetworkConnectionToClient sender = null)
    {
        ApplyBoundActorContext(dungeon, interior, baseX, baseZ, offsetX, offsetZ, sender);
    }

    [Server]
    public bool ApplyBoundActorContext(bool dungeon, bool interior, int baseX, int baseZ,
        int offsetX, int offsetZ, NetworkConnectionToClient sender)
    {
        uint owner = BoundActorOwner();
        if (owner == 0 || sender == null || sender.identity == null ||
            sender.identity.netId != owner || sender.identity.GetComponent<PlayerMultiplayer>() == null)
            return false;

        interior = interior || dungeon;
        bool changed = isDungeonSpawn != dungeon || isInteriorSpawn != interior || requesterNetId != owner ||
            (dungeon && (!hasDungeonWorldAnchor || dungeonAnchorWorldX != baseX || dungeonAnchorWorldZ != baseZ));
        isDungeonSpawn = dungeon;
        isInteriorSpawn = interior;
        requesterNetId = owner;
        hasDungeonWorldAnchor = dungeon;
        dungeonAnchorLocked = dungeon;
        dungeonAnchorWorldX = dungeon ? baseX : 0;
        dungeonAnchorWorldZ = dungeon ? baseZ : 0;
        playerWorldX = baseX;
        playerWorldZ = baseZ;
        worldX = baseX + (dungeon ? 0 : offsetX);
        worldZ = baseZ + (dungeon ? 0 : offsetZ);
        worldBakedFromRequester = true;
        mapPixel = MapsFile.WorldCoordToMapPixel(worldX, worldZ);
        lastUnityPos = transform.position;
        playerUnityPosition = sender.identity.transform.position;
        spawnEnemyUnityPosition = transform.position;
        // Bound companions can travel with their owner. Their context is explicitly
        // updated by the validated owner, unlike stationary dungeon enemies.
        PresentationDungeonInstanceId = string.Empty;
        PresentationLocationState = PositionMultiplayer.PartyLocationState.Unknown;
        CapturePresentationContext(sender.identity.GetComponent<PositionMultiplayer>(), dungeon, interior, false);
        if (changed)
            Debug.Log($"[MPBoundActorContext] enemy='{name}' net={netId} owner={owner} dungeon={dungeon} interior={interior} world={worldX}/{worldZ}", this);
        return true;
    }

    void Update()
    {
        PublishAuthorityWorldPositionIfNeeded();
    }

    private void PublishAuthorityWorldPositionIfNeeded()
    {
        // Only the pure client owner should publish exterior logical world coords.
        // Host-owned enemies are already on the server and use the normal server routine.
        if (!NetworkClient.active || isServer || !hasAuthority)
            return;

        if (BoundActorOwner() != 0 || isInteriorSpawn || isDungeonSpawn)
            return;

        if (Time.unscaledTime < nextOwnerWorldPublishTime)
            return;

        if (GameManager.Instance == null ||
            GameManager.Instance.PlayerObject == null ||
            GameManager.Instance.PlayerGPS == null)
            return;

        // Exterior foe coordinates must not be rebased while the owner is inside
        // a dungeon OR a building. Both transitions can change the player's local
        // Unity frame before the exterior foe is handed to another simulator.
        if (GameManager.Instance.PlayerEnterExit != null &&
            GameManager.Instance.PlayerEnterExit.IsPlayerInside)
            return;

        nextOwnerWorldPublishTime = Time.unscaledTime + OwnerWorldPublishInterval;

        int baseWorldX = GameManager.Instance.PlayerGPS.WorldX;
        int baseWorldZ = GameManager.Instance.PlayerGPS.WorldZ;

        // IMPORTANT: keep the pre-existing seam normalization exactly as before.
        // In particular, +/-819.2 Unity frame changes must NOT become +/-32768 DF.
        Vector3 offset = NormalizeExteriorUnityOffset(transform.position - GameManager.Instance.PlayerObject.transform.position);
        int offsetX = Mathf.RoundToInt(offset.x * UnityToWorldUnit);
        int offsetZ = Mathf.RoundToInt(offset.z * UnityToWorldUnit);
        int proposedX = baseWorldX + offsetX;
        int proposedZ = baseWorldZ + offsetZ;

        // Initial authority snapshot uses the server's SyncVar world coordinate as
        // the enemy anchor. A newly owned enemy must not be freshly baked against a
        // player who has already travelled away before the first owner publication.
        // Do NOT trust the local 'initialized' flag here: it is not a SyncVar.
        int previousWorldX = ownerPublisherHasReference ? ownerPublisherEnemyX : worldX;
        int previousWorldZ = ownerPublisherHasReference ? ownerPublisherEnemyZ : worldZ;
        bool enemyJump = ExceedsWorldJump(proposedX, proposedZ,
            previousWorldX, previousWorldZ, OwnerEnemyWorldJumpLimitDF);
        bool playerJump = ownerPublisherHasReference && ExceedsWorldJump(
            baseWorldX, baseWorldZ, ownerPublisherPlayerX, ownerPublisherPlayerZ,
            OwnerPlayerWorldJumpLimitDF);

        if (enemyJump || playerJump || (!ownerPublisherHasReference &&
            previousWorldX == 0 && previousWorldZ == 0))
        {
            // Do not alter the enemy's world coords or adopt the new GPS as an
            // anchor. A one-frame seam mismatch may recover on the next sample;
            // a genuine fast travel remains rejected until authority transfers.
            if (Time.unscaledTime >= nextOwnerPublisherWarningAt)
            {
                Debug.LogWarning($"[EnemyWorldPosition][OwnerTravelGuard] Skipping owner update enemy='{name}' " +
                    $"net={netId} player={baseWorldX}/{baseWorldZ} " +
                    $"enemyOld={previousWorldX}/{previousWorldZ} proposed={proposedX}/{proposedZ} " +
                    $"playerJump={playerJump} enemyJump={enemyJump}", this);
                nextOwnerPublisherWarningAt = Time.unscaledTime + 3f;
            }
            return;
        }

        // Advance the local continuity anchors only for an accepted position.
        // The server independently validates before changing its authoritative X/Z.
        CmdPublishAuthorityWorldPosition(baseWorldX, baseWorldZ, offsetX, offsetZ);
        ownerPublisherHasReference = true;
        ownerPublisherPlayerX = baseWorldX;
        ownerPublisherPlayerZ = baseWorldZ;
        ownerPublisherEnemyX = proposedX;
        ownerPublisherEnemyZ = proposedZ;
    }

    [Command(requiresAuthority = true)]
    private void CmdPublishAuthorityWorldPosition(int baseWorldX, int baseWorldZ, int offsetX, int offsetZ)
    {
        if (BoundActorOwner() != 0 || isInteriorSpawn || isDungeonSpawn)
            return;

        int proposedX = baseWorldX + offsetX;
        int proposedZ = baseWorldZ + offsetZ;
        NetworkConnectionToClient publishingOwner = netIdentity != null
            ? netIdentity.connectionToClient : null;

        // The owner can change while commands are in flight. Mirror checks Command
        // authority, but also compare against the last accepted owner publication:
        // do not let a fast-travelling client move a stationary foe's DF metadata.
        bool sameOwner = serverPublisherHasReference &&
            publishingOwner != null && publishingOwner == serverPublisherOwner;
        bool ownerMovedTooFar = sameOwner && ExceedsWorldJump(
            baseWorldX, baseWorldZ, playerWorldX, playerWorldZ,
            OwnerPlayerWorldJumpLimitDF);
        bool enemyMovedTooFar = initialized && ExceedsWorldJump(
            proposedX, proposedZ, worldX, worldZ,
            OwnerEnemyWorldJumpLimitDF);
        if (ownerMovedTooFar || enemyMovedTooFar)
        {
            if (Time.unscaledTime >= nextServerPublisherWarningAt)
            {
                Debug.LogWarning($"[EnemyWorldPosition][ServerTravelGuard] Rejected owner coordinates " +
                    $"enemy='{name}' net={netId} old={worldX}/{worldZ} " +
                    $"proposed={proposedX}/{proposedZ} player={baseWorldX}/{baseWorldZ} " +
                    $"ownerJump={ownerMovedTooFar} enemyJump={enemyMovedTooFar}", this);
                nextServerPublisherWarningAt = Time.unscaledTime + 3f;
            }
            return;
        }

        serverPublisherOwner = publishingOwner;
        serverPublisherHasReference = true;
        playerWorldX = baseWorldX;
        playerWorldZ = baseWorldZ;
        playerUnityPosition = Vector3.zero;
        spawnEnemyUnityPosition = transform.position;

        worldX = proposedX;
        worldZ = proposedZ;
        mapPixel = MapsFile.WorldCoordToMapPixel(worldX, worldZ);
        worldBakedFromRequester = true;

        // The server-side transform may be mid-interpolation across the seam. Do not
        // allow UpdateRoutine to convert that raw Unity delta into another rebake.
        lastUnityPos = transform.position;
    }

    // Server-only setter used by host right before Spawn()
    [Server]
    public void SetSpawnContext(bool isInterior, uint requester)
    {
        isInteriorSpawn = isInterior;
        requesterNetId = requester;
        CapturePresentationContext(FindRequesterPosition(), false, isInterior);
        if (isInterior && !HasBuildingIdentity)
            Debug.LogWarning("[InteriorIdentity] Missing building identity at spawn: " + name + " requester=" + requester);
        // worldBakedFromRequester stays false until we actually use requester to bake.
    }

    // Server-only setter for RDB/dungeon enemies.
    // Metadata only: this does NOT move, parent, or resize the enemy.
    // The anchor should normally be the requester player's PositionMultiplayer.x/z
    // at dungeon entry time. Do not apply enemy-player Unity X/Z offsets for dungeons.
    [Server]
    public void SetDungeonSpawnContext(uint requester, int anchorWorldX, int anchorWorldZ, bool hasAnchor)
    {
        isInteriorSpawn = true;
        isDungeonSpawn = true;
        requesterNetId = requester;

        CapturePresentationContext(FindRequesterPosition(), true, true);

        // If DaggerfallDungeon already stamped this imported enemy with an exact entrance
        // anchor, do not let a later path overwrite it with requester PositionMultiplayer.
        // This is the popup/menu timing failure case: the requester can still publish the
        // old tavern/house DF coordinate while the host is paused in a message box.
        if (dungeonAnchorLocked && hasDungeonWorldAnchor)
        {
            if (!hasAnchor || anchorWorldX != dungeonAnchorWorldX || anchorWorldZ != dungeonAnchorWorldZ)
            {
                Debug.LogWarning($"[EnemyWorldPosition][DungeonAnchorLock] Preserved locked dungeon anchor on '{name}'. incomingHasAnchor={hasAnchor} incoming={anchorWorldX}/{anchorWorldZ} kept={dungeonAnchorWorldX}/{dungeonAnchorWorldZ} requester={requester}");

                // Keep worldX/worldZ aligned with the locked anchor if this was already initialized.
                if (initialized)
                    ApplyDungeonAnchorNow(FindRequesterPosition(), "locked-preserve");

                return;
            }
        }

        hasDungeonWorldAnchor = hasAnchor;
        dungeonAnchorWorldX = anchorWorldX;
        dungeonAnchorWorldZ = anchorWorldZ;
        worldBakedFromRequester = requester != 0;

        PositionMultiplayer requesterPos = null;

        // If the caller only knows the requester netId, resolve the DF X/Z anchor here.
        // This is for dungeon quest foes and late-stamped imported dungeon enemies.
        if (!hasDungeonWorldAnchor)
        {
            requesterPos = FindRequesterPosition();
            if (requesterPos != null)
            {
                dungeonAnchorWorldX = requesterPos.x;
                dungeonAnchorWorldZ = requesterPos.z;
                hasDungeonWorldAnchor = true;
                // requesterNetId == 0 is valid host requester in this project.
                worldBakedFromRequester = true;
            }
        }

        // If EnemyWorldPosition already initialized with the old normal requester/closest-player math,
        // repair only the DF X/Z metadata now. Do not touch transform/placement/Y.
        if (initialized && hasDungeonWorldAnchor)
            ApplyDungeonAnchorNow(requesterPos != null ? requesterPos : FindRequesterPosition(), "SetDungeonSpawnContext");
    }

    // Server-only locked setter for enemies imported directly by DaggerfallDungeon.GenerateDungeon().
    // Use this when the dungeon already has the exact exterior entrance anchor. This prevents
    // later requester-position rebakes from replacing it with a stale coordinate while the host
    // is paused by quest/message popups.
    [Server]
    public void SetDungeonSpawnContextLocked(uint requester, int anchorWorldX, int anchorWorldZ, bool hasAnchor, string reason)
    {
        SetDungeonSpawnContext(requester, anchorWorldX, anchorWorldZ, hasAnchor);

        if (hasAnchor)
        {
            dungeonAnchorLocked = true;
            hasDungeonWorldAnchor = true;
            dungeonAnchorWorldX = anchorWorldX;
            dungeonAnchorWorldZ = anchorWorldZ;

            // If this component already initialized before the lock was applied, repair
            // only the DF X/Z metadata now. Do not move the enemy.
            if (initialized)
                ApplyDungeonAnchorNow(FindRequesterPosition(), "locked-" + reason);

            Debug.Log($"[EnemyWorldPosition][DungeonAnchorLock] Locked dungeon anchor on '{name}' requester={requester} anchor={anchorWorldX}/{anchorWorldZ} reason={reason}");
        }
    }

    [Server]
    private void PromoteSetupDungeonFlagIfPresent()
    {
        if (isDungeonSpawn || HasBuildingIdentity)
            return;

        SetupDemoEnemy setup = GetComponent<SetupDemoEnemy>();
        if (setup != null && setup.isDungeonEnemy)
        {
            isInteriorSpawn = true;
            isDungeonSpawn = true;
            Debug.Log($"[EnemyWorldPosition] Promoted SetupDemoEnemy.isDungeonEnemy to dungeon-anchor mode on '{name}' requester={requesterNetId}");
        }
    }

    private bool retainedRuntimeStarted;
    public void ResumeRetainedActorNetworking()
    {
        StopAllCoroutines();
        ResetOwnerPublicationReference();
        serverPublisherHasReference = false;
        serverPublisherOwner = null;
        retainedRuntimeStarted = false;
        initialized = false;
        Start();
    }

    public void ResetRetainedActorToLocal()
    {
        StopAllCoroutines();
        ResetOwnerPublicationReference();
        serverPublisherHasReference = false;
        serverPublisherOwner = null;
        initialized = false;
        lastUnityPos = transform.position;
    }

    void Start()
    {
        if (retainedRuntimeStarted) return;
        if (!isServer)
            return;

        retainedRuntimeStarted = true;

        // Safety: some spawn paths set SetupDemoEnemy.isDungeonEnemy but do not call
        // SetDungeonSpawnContext(). Promote those to dungeon-anchor DF X/Z math.
        // This changes only worldX/worldZ metadata, never transform placement.
        PromoteSetupDungeonFlagIfPresent();

        PositionMultiplayer chosen = FindRequesterPosition();
        if (!IsBuildingSpawn || !HasBuildingIdentity)
            CapturePresentationContext(chosen, isDungeonSpawn, isInteriorSpawn);

        // Dungeon enemies are in artificial underground Unity space. Their X/Z DF coords
        // should start at the dungeon requester/entrance anchor, not at requester + local dungeon offset.
        if (isDungeonSpawn)
        {
            if (!hasDungeonWorldAnchor && chosen != null)
            {
                dungeonAnchorWorldX = chosen.x;
                dungeonAnchorWorldZ = chosen.z;
                hasDungeonWorldAnchor = true;
                worldBakedFromRequester = true;
            }

            if (!hasDungeonWorldAnchor)
            {
                chosen = FindClosestPosition();
                if (chosen != null)
                {
                    dungeonAnchorWorldX = chosen.x;
                    dungeonAnchorWorldZ = chosen.z;
                    hasDungeonWorldAnchor = true;
                    worldBakedFromRequester = false;
                }
            }

            if (hasDungeonWorldAnchor)
            {
                InitializeDungeonFromAnchor(chosen);
                StartCoroutine(UpdateRoutine());
            }
            else
            {
                Debug.LogWarning("[EnemyWorldPosition] No dungeon world anchor or PositionMultiplayer found to bake dungeon enemy world coords.");
            }

            return;
        }

        // Normal exterior/interior/quest enemy path: prefer requester, then closest player,
        // and include the Unity X/Z offset in DF world coordinates.
        if (chosen == null)
            chosen = FindClosestPosition();

        if (chosen != null)
        {
            InitializeFromPlayer(chosen);
            StartCoroutine(UpdateRoutine());
        }
        else
        {
            Debug.LogWarning("[EnemyWorldPosition] No PositionMultiplayer found to bake world coords.");
        }
    }

    private PositionMultiplayer FindRequesterPosition()
    {
        // IMPORTANT: In this multiplayer branch, requesterNetId == 0 is the host player.
        // Do not treat 0 as "missing requester" for dungeon enemies, or host-created
        // dungeons can incorrectly anchor to a remote client via closest-player fallback.
        if (requesterNetId == 0U)
            return FindHostRequesterPosition();

        foreach (var pm in FindObjectsOfType<PositionMultiplayer>())
        {
            if (pm == null)
                continue;

            var ni = pm.GetComponent<NetworkIdentity>();
            if (ni != null && ni.netId == requesterNetId)
            {
                worldBakedFromRequester = true;
                return pm;
            }

            PlayerMultiplayer player = pm.GetComponent<PlayerMultiplayer>();
            if (player != null && player.netId == requesterNetId)
            {
                worldBakedFromRequester = true;
                return pm;
            }
        }

        return null;
    }

    private PositionMultiplayer FindHostRequesterPosition()
    {
        // 1) In host mode, PlayerMultiplayer.localPlayer is the host player's MP object.
        if (PlayerMultiplayer.localPlayer != null)
        {
            PositionMultiplayer pm = PlayerMultiplayer.localPlayer.GetComponent<PositionMultiplayer>();
            if (pm != null)
            {
                worldBakedFromRequester = true;
                return pm;
            }
        }

        // 2) Mirror host-mode local connection identity, when available.
        if (NetworkServer.localConnection != null && NetworkServer.localConnection.identity != null)
        {
            PositionMultiplayer pm = NetworkServer.localConnection.identity.GetComponent<PositionMultiplayer>();
            if (pm != null)
            {
                worldBakedFromRequester = true;
                return pm;
            }
        }

        // 3) Local player object on the server.
        foreach (var pm in FindObjectsOfType<PositionMultiplayer>())
        {
            if (pm == null)
                continue;

            PlayerMultiplayer player = pm.GetComponent<PlayerMultiplayer>();
            if (player != null && player.isLocalPlayer)
            {
                worldBakedFromRequester = true;
                return pm;
            }
        }

        // 4) Explicit netId 0, for branches where host PlayerMultiplayer reports netId 0.
        foreach (var pm in FindObjectsOfType<PositionMultiplayer>())
        {
            if (pm == null)
                continue;

            var ni = pm.GetComponent<NetworkIdentity>();
            if (ni != null && ni.netId == 0U)
            {
                worldBakedFromRequester = true;
                return pm;
            }

            PlayerMultiplayer player = pm.GetComponent<PlayerMultiplayer>();
            if (player != null && player.netId == 0U)
            {
                worldBakedFromRequester = true;
                return pm;
            }
        }

        // 5) Last host-only fallback: PositionMultiplayer closest to the real local PlayerObject.
        // This is only used for requesterNetId == 0. Remote client requesters never use this path.
        if (GameManager.Instance != null && GameManager.Instance.PlayerObject != null)
        {
            Vector3 hostUnityPos = GameManager.Instance.PlayerObject.transform.position;
            PositionMultiplayer best = null;
            float bestDistance = float.MaxValue;

            foreach (var pm in FindObjectsOfType<PositionMultiplayer>())
            {
                if (pm == null)
                    continue;

                float d = Vector3.Distance(hostUnityPos, pm.transform.position);
                if (d < bestDistance)
                {
                    bestDistance = d;
                    best = pm;
                }
            }

            if (best != null)
            {
                worldBakedFromRequester = true;
                return best;
            }
        }

        return null;
    }

    private PositionMultiplayer FindClosestPosition()
    {
        PositionMultiplayer chosen = null;
        float closestDistance = float.MaxValue;

        foreach (var p in FindObjectsOfType<PositionMultiplayer>())
        {
            float d = Vector3.Distance(transform.position, p.transform.position);
            if (d < closestDistance)
            {
                closestDistance = d;
                chosen = p;
            }
        }

        return chosen;
    }

    public void InitializeFromPlayer(PositionMultiplayer position)
    {
        if (initialized || position == null) return;
        InitializeFromPositionSnapshot(position.x, position.z, position.transform.position);
    }

    // Initial bake using a single coherent player frame. The snapshot can be
    // captured by a remote requester before the server's NetworkTransform catches
    // up. Existing callers continue to use InitializeFromPlayer().
    public void InitializeFromPositionSnapshot(int requesterWorldX, int requesterWorldZ, Vector3 requesterUnityPosition)
    {
        if (initialized)
            return;

        playerWorldX = requesterWorldX;
        playerWorldZ = requesterWorldZ;

        playerUnityPosition = requesterUnityPosition;
        spawnEnemyUnityPosition = transform.position;

        Vector3 offset = NormalizeExteriorUnityOffset(spawnEnemyUnityPosition - playerUnityPosition);

        int offsetX = Mathf.RoundToInt(offset.x * UnityToWorldUnit);
        int offsetZ = Mathf.RoundToInt(offset.z * UnityToWorldUnit);

        worldX = playerWorldX + offsetX;
        worldZ = playerWorldZ + offsetZ;

        mapPixel = MapsFile.WorldCoordToMapPixel(worldX, worldZ);

        // Use incremental updates from this point onward. This is resilient to later
        // hard teleports / quest-driven repositioning and does not depend on the
        // original spawn position remaining fixed.
        lastUnityPos = transform.position;

        Debug.Log($"[EnemyWorldPosition] Bake from {(worldBakedFromRequester ? "requester" : "closest")} " +
                  $"X={playerWorldX},Z={playerWorldZ} + d({offsetX},{offsetZ}) => enemy X={worldX},Z={worldZ} mp={mapPixel.X}/{mapPixel.Y} (isInterior={isInteriorSpawn}, requester={requesterNetId})");

        initialized = true;
    }

    public void InitializeDungeonFromAnchor(PositionMultiplayer debugPosition)
    {
        if (initialized)
            return;

        ApplyDungeonAnchorNow(debugPosition, "initial bake");
    }

    [Server]
    private void ApplyDungeonAnchorNow(PositionMultiplayer debugPosition, string reason)
    {
        playerWorldX = dungeonAnchorWorldX;
        playerWorldZ = dungeonAnchorWorldZ;

        playerUnityPosition = debugPosition != null ? debugPosition.transform.position : Vector3.zero;
        spawnEnemyUnityPosition = transform.position;

        // Critical dungeon rule: do NOT add the underground/local Unity X/Z offset.
        // All dungeon enemies start at the dungeon entrance/requester DF X/Z, then only
        // their own actual Unity movement inside the dungeon adjusts worldX/worldZ.
        worldX = dungeonAnchorWorldX;
        worldZ = dungeonAnchorWorldZ;

        mapPixel = MapsFile.WorldCoordToMapPixel(worldX, worldZ);
        lastUnityPos = transform.position;

        Debug.Log($"[EnemyWorldPosition] Dungeon anchor {reason} from {(worldBakedFromRequester ? "requester" : "fallback")} " +
                  $"anchor X={worldX},Z={worldZ} mp={mapPixel.X}/{mapPixel.Y} " +
                  $"enemyUnity={spawnEnemyUnityPosition} requester={requesterNetId}");

        initialized = true;
    }

    public void NoteExternalSeamFrameCorrection()
    {
        lastUnityPos = transform.position;

        // Whole-frame correction is not physical movement. Do not feed it back
        // into DF world coordinates. The owner/server movement paths still publish
        // actual movement and teleport rebakes as before.
    }

    // Corpse capture occurs between periodic world-position ticks, and usually after
    // the enemy GameObject has been disabled (its position coroutine has stopped).
    // Read the final unsampled movement without changing the living actor's SyncVars,
    // authority, teleport/rebase rules or periodic update cadence.
    public bool TryGetFinalCorpseWorldPosition(out double x, out double z)
    {
        x = worldX;
        z = worldZ;
        if (!NetworkServer.active || !isServer || !initialized || isDungeonSpawn ||
            !string.IsNullOrEmpty(PresentationDungeonInstanceId) || BoundActorOwner() != 0 ||
            IsRemoteClientOwnedOnServer())
            return false;

        // Dormant retained actors keep their logical coordinates even if their Unity
        // frame is moved by streaming. Never treat that movement as knockback.
        if (PreserveDistantExteriorCoordinates)
        {
            var authority = GetComponent<DynamicEnemyAuthority>();
            if (authority != null && authority.IsAuthorityDeactivatedForRetention)
                return false;
        }

        Vector3 delta = transform.position - lastUnityPos;
        float distanceSquared = delta.x * delta.x + delta.z * delta.z;
        // Match the existing movement/teleport distinction. Do not invent a final
        // world position for a large jump, seam mismatch or invalid transform.
        if (float.IsNaN(distanceSquared) || float.IsInfinity(distanceSquared) ||
            distanceSquared >= TeleportRebakeThresholdUnity * TeleportRebakeThresholdUnity)
            return false;

        x += (double)delta.x * UnityToWorldUnit;
        z += (double)delta.z * UnityToWorldUnit;
        return true;
    }

    System.Collections.IEnumerator UpdateRoutine()
    {
        while (true)
        {
            yield return new WaitForSeconds(1f);

            if (!initialized)
                continue;

            // A dormant retained actor has no physical movement. Keep its logical
            // position stable while the host streams/rebases distant terrain.
            if (PreserveDistantExteriorCoordinates || (!isInteriorSpawn && !isDungeonSpawn))
            {
                var retentionAuthority = GetComponent<DynamicEnemyAuthority>();
                if (retentionAuthority != null && retentionAuthority.IsAuthorityDeactivatedForRetention)
                {
                    lastUnityPos = transform.position;
                    continue;
                }
            }

            // Bound actors publish all location modes from their owner's frame.
            // Do not add server-side interpolated Unity deltas to those coordinates.
            if (BoundActorOwner() != 0)
            {
                lastUnityPos = transform.position;
                continue;
            }

            // For remote-client-owned exterior enemies, the server transform is an
            // observer/interpolation artifact around terrain seams. The owner publishes
            // worldX/worldZ via CmdPublishAuthorityWorldPosition(), so never rebake or
            // increment logical DF coordinates from this server-side Unity transform.
            if (IsRemoteClientOwnedOnServer() && !isInteriorSpawn && !isDungeonSpawn)
            {
                lastUnityPos = transform.position;
                continue;
            }

            Vector3 cur = transform.position;
            Vector3 delta = cur - lastUnityPos;

            // If the enemy was hard-teleported (common for quest wave spawns), re-bake from requester/closest.
            // IMPORTANT: ignore Y so falling does not trigger a re-bake.
            float jumpXZ2 = delta.x * delta.x + delta.z * delta.z;
            if (jumpXZ2 >= TeleportRebakeThresholdUnity * TeleportRebakeThresholdUnity)
            {
                ReBakeFromRequesterOrClosest();
                lastUnityPos = cur;
                continue;
            }

            // Incremental DF update based on actual movement since last tick.
            int dx = Mathf.RoundToInt(delta.x * UnityToWorldUnit);
            int dz = Mathf.RoundToInt(delta.z * UnityToWorldUnit);

            if (dx != 0 || dz != 0)
            {
                worldX += dx;
                worldZ += dz;
                mapPixel = MapsFile.WorldCoordToMapPixel(worldX, worldZ);
            }

            lastUnityPos = cur;
        }
    }

    // Server-only: re-bake world coords using the requester (if present) or closest player.
    // This is used when a quest spawner teleports the enemy after creation.
    [Server]
    private void ReBakeFromRequesterOrClosest()
    {
        if (BoundActorOwner() != 0)
        {
            lastUnityPos = transform.position;
            return;
        }
        if (IsRemoteClientOwnedOnServer() && !isInteriorSpawn && !isDungeonSpawn)
        {
            lastUnityPos = transform.position;
            return;
        }

        if (isDungeonSpawn)
        {
            PositionMultiplayer requester = FindRequesterPosition();
            if (!hasDungeonWorldAnchor && requester != null)
            {
                dungeonAnchorWorldX = requester.x;
                dungeonAnchorWorldZ = requester.z;
                hasDungeonWorldAnchor = true;
                worldBakedFromRequester = true;
            }

            if (!hasDungeonWorldAnchor)
            {
                PositionMultiplayer closest = FindClosestPosition();
                if (closest == null)
                    return;

                dungeonAnchorWorldX = closest.x;
                dungeonAnchorWorldZ = closest.z;
                hasDungeonWorldAnchor = true;
                requester = closest;
                worldBakedFromRequester = false;
            }

            playerWorldX = dungeonAnchorWorldX;
            playerWorldZ = dungeonAnchorWorldZ;
            playerUnityPosition = requester != null ? requester.transform.position : Vector3.zero;
            spawnEnemyUnityPosition = transform.position;

            // Dungeon re-bake also ignores Unity X/Z offset. This prevents root moves or
            // dungeon-local teleports from converting fake underground offsets into DF distance.
            worldX = dungeonAnchorWorldX;
            worldZ = dungeonAnchorWorldZ;
            mapPixel = MapsFile.WorldCoordToMapPixel(worldX, worldZ);

            Debug.Log($"[EnemyWorldPosition] Dungeon anchor re-bake after teleport " +
                      $"anchor X={worldX},Z={worldZ} mp={mapPixel.X}/{mapPixel.Y} requester={requesterNetId}");
            return;
        }

        PositionMultiplayer chosen = FindRequesterPosition();
        if (chosen == null)
            chosen = FindClosestPosition();

        if (chosen == null)
            return;

        playerWorldX = chosen.x;
        playerWorldZ = chosen.z;
        playerUnityPosition = chosen.transform.position;
        spawnEnemyUnityPosition = transform.position; // debug

        // Exterior terrain seam fix: server copies of client-owned enemies can receive
        // Unity poses in a different 0<->819.2 terrain frame than the requester player.
        // Normalize the player-relative offset before converting it to DF world coords,
        // otherwise a harmless seam wrap becomes a fake 32768 DF-unit jump and the
        // authority/destroy logic thinks the enemy is far away.
        Vector3 offset = NormalizeExteriorUnityOffset(spawnEnemyUnityPosition - playerUnityPosition);
        int offsetX = Mathf.RoundToInt(offset.x * UnityToWorldUnit);
        int offsetZ = Mathf.RoundToInt(offset.z * UnityToWorldUnit);

        int proposedX = playerWorldX + offsetX;
        int proposedZ = playerWorldZ + offsetZ;

        // After a remote owner travels away, the first server-side transform jump
        // during authority handoff must not trigger a requester-based re-bake that
        // moves this old enemy to that requester's new map position. This extra
        // guard is scoped to enemies previously published by a remote owner;
        // normal host-owned quest relocation keeps its existing behavior.
        if (serverPublisherHasReference && ExceedsWorldJump(
            proposedX, proposedZ, worldX, worldZ, OwnerEnemyWorldJumpLimitDF))
        {
            if (Time.unscaledTime >= nextServerPublisherWarningAt)
            {
                Debug.LogWarning($"[EnemyWorldPosition][ServerTravelGuard] Ignored post-handoff " +
                    $"re-bake enemy='{name}' net={netId} kept={worldX}/{worldZ} " +
                    $"proposed={proposedX}/{proposedZ} requester={requesterNetId}", this);
                nextServerPublisherWarningAt = Time.unscaledTime + 3f;
            }
            return;
        }

        worldX = proposedX;
        worldZ = proposedZ;
        mapPixel = MapsFile.WorldCoordToMapPixel(worldX, worldZ);

        Debug.Log($"[EnemyWorldPosition] Re-bake after teleport from {(worldBakedFromRequester ? "requester" : "closest")} " +
                  $"X={playerWorldX},Z={playerWorldZ} + d({offsetX},{offsetZ}) => enemy X={worldX},Z={worldZ} (isInterior={isInteriorSpawn}, requester={requesterNetId})");
    }
}


