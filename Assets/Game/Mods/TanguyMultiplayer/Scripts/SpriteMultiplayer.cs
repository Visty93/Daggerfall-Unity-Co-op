using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game.Entity;
using DaggerfallConnect;
using DaggerfallWorkshop.Utility;
using System.IO;
using Mirror;
using DaggerfallConnect.Arena2;
using DaggerfallWorkshop.Game.Utility;

public class SpriteMultiplayer : MonoBehaviour
{
    [Header("Parameters")]
    public float minDistance = 0.05f;
    // Legacy serialized prefab fields; remote footsteps now select clips by surface/distance.
    public float walkInterval = 0.5f;
    public SoundClips walkSound;
    public SoundClips attackSound;
    public SoundClips bowSound;
    public LayerMask groundLayer;

    [Header("Runtime")]
    public string job;
    public int gender;

    [Header("References")]
    public SetupDemoEnemy demoEnemy;
    public DaggerfallMobileUnit sprite;
    public MobileTypes type;
    public EnemySounds sound;
    public DaggerfallAudioSource aud;

    CharacterController controller;



    bool isAttacking = false;
    Coroutine checkCoroutine = null;

    // Visual-only: retain at most one recent hit during an attack. Never
    // accumulate a queue of hurt reactions or delay real combat input.
    const float RemoteHurtMaxAge = 0.5f;
    float pendingRemoteHurtUntil = -1f;

    // Remote footsteps are presentation only. Never publish sounds or surface state.
    const float RemoteStepDistance = 2.5f; // PlayerFootsteps default walk/run distance.
    const float RemoteGroundTolerance = 0.35f;
    const float RemoteMaxSampleMovement = 8f; // Discard teleports / large interpolation snaps.
    PlayerMultiplayer footstepPlayer;
    PositionMultiplayer footstepCoordinates;
    CharacterController footstepController;
    readonly RaycastHit[] footstepHits = new RaycastHit[32];
    bool footstepSampleValid;
    Vector3 footstepLastPosition;
    Vector3 footstepLastWorldCompensation;
    int footstepMapX, footstepMapY;
    float footstepDistance;
    bool footstepAlternate;
    Transform footstepSupport;
    Vector3 footstepSupportLocalPosition;
    DaggerfallDungeon footstepContextDungeon;
    DaggerfallInterior footstepContextInterior;
    DaggerfallDungeon footstepWaterCacheDungeon;
    int footstepWaterCacheBlock = -1;
    float footstepWaterCacheSurface;
    bool footstepWaterCacheValid;
    bool footstepWasWet;
    int footstepLastWaterBlock = -1;

    // Remote riding audio is separate from the one-shot footstep/attack source.
    // Allocate only for an audible mounted player, never on a dedicated server.
    const float RemoteRidingMinDistance = 1f;
    const float RemoteRidingMaxDistance = 25f;
    PlayerAssets footstepPlayerAssets;
    GameObject remoteRidingAudioObject;
    AudioSource remoteRidingSource;
    AudioSource remoteNeighSource;
    AudioClip remoteSlowHoofClip, remoteNormalHoofClip, remoteCartClip, remoteNeighClip;
    float nextRemoteNeighTime;

    Vector3 baseLocalPosition;
    bool baseLocalPositionCaptured = false;
    MobileTypes lastAppliedType = (MobileTypes)(-999);
    int lastAppliedGender = -999;

    ulong ownVisualSettings;
    uint ownMetalVisual,appliedMetalVisual;
    uint ownCustomSkinVisual;
    bool ownCharacterFace;
    bool ownCharacterSkin;
    int ownSkinRace=-1;
    string ownFaceArchive;
    int ownFaceIndex=-1,faceRevision,appliedFaceRevision=-1,loadedFaceRevision=-1;
    PlayerSpriteFace.Portrait spritePortrait;
    Renderer tintedRenderer;
    Material tintedMaterial;
    MaterialPropertyBlock originalTintBlock, workingTintBlock;
    Texture2D originalDyeTexture, dyedAtlas, failedDyeTexture;
    PlayerSpritePackedAppearance packedAppearance;
    PlayerSpriteNativeFrames nativeAppearance;
    Texture2D nativeDisplayed, nativeFailureSource;
    int nativeDisplayedIndex=-1,nativeMissingViews;
    float nextPortraitRetry;
    static readonly int MainDyeSTProperty=Shader.PropertyToID("_MainTex_ST");
    PlayerSpriteImportedCloth importedCloth;
    MobileUnit reportedAppearanceBridge;
    Material reportedFullAlbedoEmission;
    PlayerAssets.RemoteSpriteArtworkMode lastArtworkMode;
    PlayerSpriteFace.Portrait importedPortrait;
    string importedPortraitArchive;
    int importedPortraitIndex=-1;
    ulong appliedDyeVisual, failedDyeVisual;
    static readonly int MainDyeTextureProperty = Shader.PropertyToID("_MainTex");

    public void SetOwnVisualSettings(ulong value,bool face,string archive,int faceIndex,bool skin,int race,uint metal,uint customSkin)
    {
        value = PlayerVisualOptions.ValidateVisual(value);
        if (face != ownCharacterFace || (face &&
            (ownFaceArchive != archive || ownFaceIndex != faceIndex)))
        {
            ownCharacterFace=face;
            ownFaceArchive=archive;
            ownFaceIndex=faceIndex;
            faceRevision++;
            loadedFaceRevision=-1;
            spritePortrait=null;
            nextPortraitRetry=0f;
            failedDyeTexture=null;
            PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST62 received face="+face+" archive="+archive+
                " index="+faceIndex+" race="+race);
        }
        customSkin=PlayerVisualOptions.ValidateCustomSkinVisual(customSkin);
        if(skin!=ownCharacterSkin || (skin&&race!=ownSkinRace) || ownCustomSkinVisual!=customSkin)
        {
            ownCharacterSkin=skin;
            ownSkinRace=race;
            ownCustomSkinVisual=customSkin;
            int previousFaceRevision=faceRevision;
            faceRevision++;
            // Skin sliders recolor the cached atlas, not the portrait itself.
            if(loadedFaceRevision==previousFaceRevision)loadedFaceRevision=faceRevision;
            failedDyeTexture=null;
        }
        metal=PlayerVisualOptions.ValidateMetalVisual(metal);
        if(metal!=ownMetalVisual)
        {
            ownMetalVisual=metal;
            failedDyeTexture=null;
        }
        if (value == ownVisualSettings) return;
        ulong previous = ownVisualSettings;
        ownVisualSettings = value;
        if ((previous & 63UL) != (value & 63UL) && HasUsableProfile() &&
            !horseMounted && !IsLycanthropeVisualActive && !downedVisualActive)
            ApplyCurrentProfile();
    }

    PlayerSpriteFace.Portrait ResolveRequestedPortrait(bool imported)
    {
        if(!ownCharacterFace)return null;
        if(loadedFaceRevision!=faceRevision||
            (spritePortrait==null&&Time.realtimeSinceStartup>=nextPortraitRetry))
        {
            bool first=loadedFaceRevision!=faceRevision;
            var previous=spritePortrait;
            spritePortrait=PlayerSpriteFace.LoadStock(ownFaceArchive,ownFaceIndex);
            if(spritePortrait==null&&!imported)
                spritePortrait=PlayerSpriteFace.Load(ownFaceArchive,ownFaceIndex);
            loadedFaceRevision=faceRevision;
            nextPortraitRetry=Time.realtimeSinceStartup+2f;
            if(previous!=spritePortrait)appliedFaceRevision=-1;
            if(first||(previous==null&&spritePortrait!=null))
                PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST62 portrait "+ownFaceArchive+" "+ownFaceIndex+
                    " loaded="+(spritePortrait!=null)+" calibrated="+(spritePortrait!=null&&spritePortrait.HalfSpec!=null));
        }
        return imported&&spritePortrait!=null&&spritePortrait.HalfSpec==null?null:spritePortrait;
    }

    MobileUnit ResolveVisibleMobile()
    {
        var proxy=sprite as VanillaEnhancedMultiplayerMobileProxy;
        if(proxy==null)return sprite;
        DaggerfallEnemy enemy=VanillaEnhancedMultiplayerCompat.FindPlayerDaggerfallEnemy(
            GetComponentInParent<NetworkIdentity>(),this,proxy);
        MobileUnit actual=enemy!=null ? enemy.MobileUnit : null;
        return actual==proxy ? null : actual;
    }

    void LateUpdate()
    {
        if (Mirror.DfuDedicatedServerOptions.Requested ||
            SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
        {
            RestoreSpriteTint();
            return;
        }
        var artwork=PlayerAssets.RemoteSpriteArtwork;
        if(lastArtworkMode!=artwork)
        {
            lastArtworkMode=artwork;
            nativeFailureSource=null;
            RestoreSpriteTint();
            loadedFaceRevision=-1;
            spritePortrait=null;
            failedDyeTexture=null;
        }
        if(artwork==PlayerAssets.RemoteSpriteArtworkMode.OriginalClass)
        {
            RestoreSpriteTint();
            return;
        }
        bool stockArt=artwork==PlayerAssets.RemoteSpriteArtworkMode.VanillaCustom;
        if(stockArt)
        {
            PlayerMultiplayer viewerTarget=GetComponentInParent<PlayerMultiplayer>();
            if(viewerTarget==null||viewerTarget.isLocalPlayer||!HasUsableProfile())
            {
                RestoreSpriteTint();
                return;
            }
        }
        // The VE animation bridge is a disabled DaggerfallMobileUnit proxy.
        // Enemy and animation calls are forwarded, but MobileUnit.Summary is
        // non-virtual: the proxy's imported-texture summary is not the
        // visible unit's summary. Resolve the real unit for appearance only.
        var proxy = sprite as VanillaEnhancedMultiplayerMobileProxy;
        MobileUnit appearanceUnit = ResolveVisibleMobile();
        Renderer renderer = appearanceUnit != null ? appearanceUnit.GetComponent<Renderer>() : null;
        Material material = renderer != null ? renderer.sharedMaterial : null;
        Texture2D source = material != null ? material.mainTexture as Texture2D : null;
        if (horseMounted || IsLycanthropeVisualActive ||
            downedVisualActive || renderer == null || material == null || source == null ||
            (!stockArt && !PlayerVisualOptions.HasAnyDye(ownVisualSettings) && !ownCharacterFace && !ownCharacterSkin && ownMetalVisual==0) ||
            lastAppliedGender < 0)
        {
            RestoreSpriteTint();
            return;
        }

        int archive = PlayerSpriteDye.ArchiveFor(appearanceUnit.Enemy, lastAppliedGender);
        var imported = appearanceUnit.Summary.ImportedTextures;
        if (proxy != null && reportedAppearanceBridge != appearanceUnit)
        {
            reportedAppearanceBridge = appearanceUnit;
            PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST55 real mobile: " + appearanceUnit.GetType().FullName +
                ", archive " + archive + ", imported=" + imported.HasImportedTextures +
                ", texture=" + source.name + " (" + source.width + "x" + source.height + ")" +
                ", _MainTex=" + material.HasProperty(MainDyeTextureProperty) + ".");
        }
        if(imported.HasImportedTextures&&imported.IsEmissive&&
            material.HasProperty("_EmissionMap")&&material.GetTexture("_EmissionMap")==source&&
            reportedFullAlbedoEmission!=material)
        {
            reportedFullAlbedoEmission=material;
            PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST60 archive "+archive+
                " uses the actual albedo as its full-frame emission map ("+source.name+").");
        }
        // Reuse the actual imported texture, with the original TEST53
        // cloth path and TEST56's guarded source-grid projections.
        if (imported.HasImportedTextures)
        {
            RestoreVanillaSpriteTint();
            if (!PlayerSpriteDye.IsSupportedArchive(archive))
            {
                if (importedCloth != null) importedCloth.Reset();
                return;
            }
            if (paperdollVisualActive || !renderer.enabled || renderer.forceRenderingOff ||
                !renderer.gameObject.activeInHierarchy ||
                (!stockArt&&!renderer.isVisible))
            {
                // Don't bind GPU appearance or bake offscreen replacements.
                // Retain the completed fallback cache for the next visible pose.
                if (importedCloth != null) importedCloth.Pause();
                return;
            }
            if (ownCharacterFace && (importedPortraitArchive!=ownFaceArchive || importedPortraitIndex!=ownFaceIndex))
            {
                importedPortrait=PlayerSpriteFace.LoadStock(ownFaceArchive,ownFaceIndex);
                importedPortraitArchive=ownFaceArchive; importedPortraitIndex=ownFaceIndex;
            }
            Color32? importedSkin=PlayerSpriteSkin.ResolveTone(ownCharacterSkin,ownSkinRace,ownCustomSkinVisual);
            float importedStrength=ownCustomSkinVisual==0 ? 1f : PlayerVisualOptions.VisualSkinStrength(ownCustomSkinVisual);
            uint importedMetal=PlayerSpriteMetalMasks.Supports(archive) ? ownMetalVisual : 0u;
            bool ve=appearanceUnit.GetType().FullName=="VillainVariety.VillainVarietyMobileUnit";
            if (importedCloth == null) importedCloth = new PlayerSpriteImportedCloth();
            importedCloth.Apply(renderer, material, source, imported.Albedo, appearanceUnit.Summary.AnimStateRecord,
                archive, ownVisualSettings, importedMetal, importedSkin, importedStrength,
                ownCharacterFace ? importedPortrait : null, ve, stockArt);
            return;
        }
        if (importedCloth != null) importedCloth.Reset();
        // An unknown replacement's atlas must not receive vanilla masks.
        if (proxy != null && !stockArt)
        {
            RestoreVanillaSpriteTint();
            return;
        }
        Color32? skinTone=PlayerSpriteSkin.Supports(archive) ?
            PlayerSpriteSkin.ResolveTone(ownCharacterSkin,ownSkinRace,ownCustomSkinVisual):null;
        float skinStrength=ownCustomSkinVisual==0?1f:PlayerVisualOptions.VisualSkinStrength(ownCustomSkinVisual);
        uint metalVisual=PlayerSpriteMetalMasks.Supports(archive) ? ownMetalVisual : 0u;
        if(!skinTone.HasValue && !ownCharacterFace && !PlayerVisualOptions.HasAnyDye(ownVisualSettings) && metalVisual==0)
        {
            RestoreSpriteTint();
            return;
        }
        // Only DFU's ordinary vanilla-human atlas; never substitute a texture
        // replacement, dragon, mount, corpse, paperdoll, or shared material.
        if (!PlayerSpriteDye.IsSupportedArchive(archive) ||
            !material.name.StartsWith("TEXTURE." + archive.ToString("000") + " [Atlas]", System.StringComparison.Ordinal) ||
            !material.HasProperty(MainDyeTextureProperty))
        {
            RestoreSpriteTint();
            return;
        }

        // Keep a valid dyed atlas while the ordinary sprite is merely hidden by
        // distance culling or the paperdoll hotkey. No new dye work when hidden.
        if (paperdollVisualActive || !renderer.enabled || renderer.forceRenderingOff)
        {
            if (tintedRenderer != null && (tintedRenderer != renderer || originalDyeTexture != source))
                RestoreSpriteTint();
            return;
        }

        var requestedPortrait=ResolveRequestedPortrait(false);
        bool nativeWanted=requestedPortrait!=null&&requestedPortrait.HalfSpec!=null&&nativeFailureSource!=source;
        if(nativeAppearance!=null&&!nativeWanted)RestoreVanillaSpriteTint();
        if (failedDyeTexture == source && failedDyeVisual == ownVisualSettings) return;
        if (tintedRenderer != renderer || tintedMaterial != material || originalDyeTexture != source)
        {
            RestoreSpriteTint();
            tintedRenderer = renderer;
            tintedMaterial = material;
            originalDyeTexture = source;
            if (originalTintBlock == null) originalTintBlock = new MaterialPropertyBlock();
            renderer.GetPropertyBlock(originalTintBlock);
            // Another system already controls this renderer's albedo.
            if (originalTintBlock.GetTexture(MainDyeTextureProperty) != null)
            {
                failedDyeTexture = source; failedDyeVisual = ownVisualSettings;
                RestoreSpriteTint();
                return;
            }
        }

        if(nativeWanted)
        {
            try
            {
                if(dyedAtlas!=null)
                {
                    RestoreVanillaSpriteTint();
                    // Next LateUpdate will capture the restored renderer and
                    // construct the native cache. No shared material changes.
                    return;
                }
                if(nativeAppearance==null)
                {
                    var layout=appearanceUnit.Summary;
                    nativeAppearance=new PlayerSpriteNativeFrames(source,archive,layout.AtlasRects,layout.AtlasIndices);
                }
                if(workingTintBlock==null)workingTintBlock=new MaterialPropertyBlock();
                renderer.GetPropertyBlock(workingTintBlock);
                var current=workingTintBlock.GetTexture(MainDyeTextureProperty);
                if(current!=null&&current!=nativeDisplayed)
                {
                    RestoreVanillaSpriteTint();
                    nativeFailureSource=source;
                    return;
                }
                if(appliedDyeVisual!=ownVisualSettings||appliedMetalVisual!=metalVisual||appliedFaceRevision!=faceRevision)
                {
                    if(nativeDisplayed!=null&&current==nativeDisplayed)
                        renderer.SetPropertyBlock(originalTintBlock==null||originalTintBlock.isEmpty?null:originalTintBlock);
                    nativeDisplayed=null;nativeDisplayedIndex=-1;
                    nativeAppearance.ClearFrames();
                    appliedDyeVisual=ownVisualSettings;appliedMetalVisual=metalVisual;appliedFaceRevision=faceRevision;
                }
                var mf=renderer.GetComponent<MeshFilter>();
                PlayerSpriteNativeFrames.View view;
                if(mf==null||!nativeAppearance.TryGetView(mf.sharedMesh,ownVisualSettings,requestedPortrait,
                    skinTone,metalVisual,skinStrength,out view))
                {
                    // A temporarily missing quad must not show a stale pose.
                    if(nativeDisplayed!=null)
                    {
                        renderer.GetPropertyBlock(workingTintBlock);
                        if(workingTintBlock.GetTexture(MainDyeTextureProperty)==nativeDisplayed)
                            renderer.SetPropertyBlock(originalTintBlock==null||originalTintBlock.isEmpty?null:originalTintBlock);
                    }
                    nativeDisplayed=null;nativeDisplayedIndex=-1;
                    if(++nativeMissingViews>=12)
                        throw new System.InvalidOperationException("No matching stock mesh UV after 12 rendered updates.");
                    return;
                }
                nativeMissingViews=0;
                renderer.GetPropertyBlock(workingTintBlock);
                if(nativeDisplayedIndex!=view.Index||nativeDisplayed!=view.Texture||
                    workingTintBlock.GetTexture(MainDyeTextureProperty)!=view.Texture)
                {
                    workingTintBlock.SetTexture(MainDyeTextureProperty,view.Texture);
                    workingTintBlock.SetVector(MainDyeSTProperty,view.ScaleOffset);
                    renderer.SetPropertyBlock(workingTintBlock);
                    nativeDisplayed=view.Texture;nativeDisplayedIndex=view.Index;
                }
                return;
            }
            catch(System.Exception ex)
            {
                nativeFailureSource=source;
                RestoreVanillaSpriteTint();
                Debug.LogWarning("[PlayerAppearance] TEST62 native face fallback: "+ex.Message);
                return; // the existing packed path remains available next tick
            }
        }

        if (appliedDyeVisual == ownVisualSettings && appliedMetalVisual==metalVisual && appliedFaceRevision==faceRevision && dyedAtlas != null) return;
        try
        {
            if (packedAppearance == null)
            {
                var layout = appearanceUnit.Summary;
                packedAppearance = new PlayerSpritePackedAppearance(
                    source, archive, layout.AtlasRects, layout.AtlasIndices);
            }
            Texture2D result = packedAppearance.Apply(dyedAtlas, ownVisualSettings,
                requestedPortrait, skinTone, metalVisual, skinStrength);
            if (result==null)
            {
                failedDyeTexture=source; failedDyeVisual=ownVisualSettings;
                RestoreSpriteTint();
                return;
            }
            dyedAtlas=result;
            if (workingTintBlock == null) workingTintBlock = new MaterialPropertyBlock();
            renderer.GetPropertyBlock(workingTintBlock);
            workingTintBlock.SetTexture(MainDyeTextureProperty, dyedAtlas);
            renderer.SetPropertyBlock(workingTintBlock);
            appliedDyeVisual = ownVisualSettings;
            appliedMetalVisual=metalVisual;
            appliedFaceRevision=faceRevision;
        }
        catch (System.Exception ex)
        {
            failedDyeTexture = source; failedDyeVisual = ownVisualSettings;
            RestoreSpriteTint();
            Debug.LogWarning("[PlayerAppearance] Precolored atlas unavailable for archive " + archive + ": " + ex.Message);
        }
    }

    void RestoreSpriteTint()
    {
        if (importedCloth != null) importedCloth.Reset();
        RestoreVanillaSpriteTint();
    }

    void RestoreVanillaSpriteTint()
    {
        if(tintedRenderer!=null&&(dyedAtlas!=null||nativeDisplayed!=null))
        {
            if(workingTintBlock==null)workingTintBlock=new MaterialPropertyBlock();
            tintedRenderer.GetPropertyBlock(workingTintBlock);
            var active=workingTintBlock.GetTexture(MainDyeTextureProperty);
            if((dyedAtlas!=null&&active==dyedAtlas)||(nativeDisplayed!=null&&active==nativeDisplayed))
                tintedRenderer.SetPropertyBlock(originalTintBlock==null||originalTintBlock.isEmpty?null:originalTintBlock);
        }
        if(nativeAppearance!=null)nativeAppearance.Dispose();
        nativeAppearance=null;nativeDisplayed=null;nativeDisplayedIndex=-1;nativeMissingViews=0;
        if (dyedAtlas != null) Destroy(dyedAtlas);
        dyedAtlas = null;
        originalDyeTexture = null;
        packedAppearance = null;
        tintedRenderer = null;
        tintedMaterial = null;
        appliedDyeVisual = 0UL;
        appliedMetalVisual=0u;
        appliedFaceRevision=-1;
    }

    bool horseMounted = false;
    int lastMountedArchive = -1;
    bool warnedMissingMountedArchive = false;
    bool mountedIdleFrozen = false;

    // Cosmetic-only multiplayer lycanthrope state.
    // 0 = normal player, 1 = werewolf, 2 = wereboar.
    // This never changes the real local PlayerEntity or TransportManager state.
    int lycanthropeVisualState = 0;
    bool lycanthropeIdleFrozen = false;

    // Cosmetic only. No network, physics, controller or authority changes here.
    bool paperdollVisualActive;
    public bool IsMountedVisualActive { get { return horseMounted; } }
    public bool IsDownedVisualActive { get { return downedVisualActive; } }

    public void SetPaperdollVisualActive(bool active)
    {
        if (paperdollVisualActive == active)
            return;
        paperdollVisualActive = active;
        // Preserve normal corpse suppression. This only touches the existing
        // DaggerfallMobileUnit renderers; the new paperdoll is a sibling visual.
        if (hideMobileUnitWhileDowned && downedVisualActive)
            SetMobileUnitRenderersVisible(false);
        else
            SetMobileUnitRenderersVisible(!active);
    }

    public bool IsLycanthropeVisualActive
    {
        get { return lycanthropeVisualState == 1 || lycanthropeVisualState == 2; }
    }

    [Header("Downed Visual")]
    public bool useCorpseVisualWhenDowned = true;
    public bool hideMobileUnitWhileDowned = true;
    public Vector3 corpseLocalOffset = Vector3.zero;

    [Tooltip("Parent corpse visual to PlayerMultiplayer root instead of the SpriteMultiplayer child. This keeps corpse height based on the network player ground/root position.")]
    public bool parentCorpseVisualToPlayerRoot = true;

    [Tooltip("Fixed local Y offset for the downed corpse under the PlayerMultiplayer root. Remote player roots are already around ground/feet level, while the corpse billboard pivot appears too high at 0.")]
    public float corpseGroundYOffset = -0.50f;

    GameObject downedCorpseVisual = null;
    Billboard downedCorpseBillboard = null;
    bool downedVisualActive = false;

    void Awake()
    {
        CaptureBaseLocalPosition();
    }

    void Start()
    {
        controller = GetComponent<CharacterController>();
        CaptureBaseLocalPosition();

        // Do not apply a default/empty profile in Start(). PlayerAssets will call
        // RefreshProfile() once the remote SyncVars contain a stable real character.
        if (HasUsableProfile())
            ApplyCurrentProfile();
    }

    void OnEnable()
    {
        CaptureBaseLocalPosition();
        if (checkCoroutine == null)
            checkCoroutine = StartCoroutine(Check());
    }

    void OnDisable()
    {
        pendingRemoteHurtUntil = -1f;
        RestoreSpriteTint();
        ResetRemoteFootsteps();
        footstepWaterCacheDungeon = null;
        footstepWaterCacheBlock = -1;
        if (checkCoroutine != null)
        {
            StopCoroutine(checkCoroutine);
            checkCoroutine = null;
        }
    }

    // Check() uses scaled time. Stop audio even when a pause freezes that coroutine.
    void Update()
    {
        TryPlayPendingRemoteHurt();
        if (remoteRidingAudioObject != null && GameManager.IsGamePaused)
            StopRemoteRidingAudio();
    }

    void OnDestroy()
    {
        RestoreSpriteTint();
        if (remoteRidingAudioObject != null)
            Destroy(remoteRidingAudioObject);
    }

    private void CaptureBaseLocalPosition()
    {
        if (baseLocalPositionCaptured)
            return;

        baseLocalPosition = transform.localPosition;
        baseLocalPositionCaptured = true;
    }

    private void RestoreBaseLocalPosition()
    {
        if (baseLocalPositionCaptured)
            transform.localPosition = baseLocalPosition;
    }

    private bool HasUsableProfile()
    {
        return !string.IsNullOrEmpty(job);
    }

    /// <summary>
    /// Return a frame-aware visual Y correction for the NORMAL animated remote
    /// player billboard, using the active mobile quad size and animation offset.
    /// The collision proxy applies it in LateUpdate. No gameplay transforms move.
    /// </summary>
    public float GetAnimatedSpriteGroundLift(float playerRootControllerHeight)
    {
        if (playerRootControllerHeight <= 0f || !isActiveAndEnabled ||
            !HasUsableProfile() || sprite == null || !sprite.IsSetup ||
            paperdollVisualActive || downedVisualActive ||
            horseMounted || IsLycanthropeVisualActive)
            return 0f;

        // Calculate from the CURRENT rendered mobile quad, not the class's
        // idle/base controller height. The latter is often taller than the
        // active mage animation and over-lifted remote players by ~0.16m.
        // DaggerfallMobileUnit uses a +/-0.5 unit-high quad scaled by its
        // localScale.y. Non-idle animation also changes its localPosition.y.
        // Aim the bottom of that quad at ground level, given the remote player
        // root's controller bottom usually sits ~0.06 units above the terrain.
        // The correction is applied to the visual parent only, never to
        // network/player physics or the DaggerfallMobileUnit's animation.
        const float RootControllerGroundClearance = 0.06f;
        float currentQuadHeight = Mathf.Abs(sprite.transform.localScale.y);
        if (currentQuadHeight < 0.01f)
            return 0f;

        float quadBottomRelativeToVisual =
            sprite.transform.localPosition.y - currentQuadHeight * 0.5f;
        float targetBottomRelativeToVisual =
            -playerRootControllerHeight * 0.5f - RootControllerGroundClearance;
        return targetBottomRelativeToVisual - quadBottomRelativeToVisual;
    }

    public void RefreshProfile(string newJob, int newGender)
    {
        if (string.IsNullOrEmpty(newJob))
            return;

        job = newJob;
        gender = newGender;

        // MP visual priority: transformed beast > mounted rider > normal class.
        if (IsLycanthropeVisualActive)
            ApplyLycanthropeVisual();
        else if (horseMounted)
            ApplyMountedVisual();
        else
            ApplyCurrentProfile();
    }

    public void SetLycanthropeVisualState(int state)
    {
        state = Mathf.Clamp(state, 0, 2);
        if (lycanthropeVisualState == state)
        {
            // Initial SyncVars can arrive before the remote profile is ready. Re-apply once
            // PlayerAssets explicitly calls us after enabling/configuring the remote visual.
            if (!downedVisualActive && HasUsableProfile())
            {
                if (IsLycanthropeVisualActive)
                    ApplyLycanthropeVisual();
            }
            else if (downedVisualActive)
            {
                ApplyDownedCorpseVisual();
            }
            return;
        }

        pendingRemoteHurtUntil = -1f;
        lycanthropeVisualState = state;
        lycanthropeIdleFrozen = false;

        if (sprite != null)
            sprite.FreezeAnims = false;

        // While downed, rebuild only the corpse material. Revive will restore the correct
        // alive beast/mount/class visual using the latest synchronized states.
        if (downedVisualActive)
        {
            ApplyDownedCorpseVisual();
            return;
        }

        if (!HasUsableProfile())
            return;

        if (IsLycanthropeVisualActive)
            ApplyLycanthropeVisual();
        else if (horseMounted)
            ApplyMountedVisual();
        else
            ApplyCurrentProfile(true);
    }

    public void SetMountedState(bool mounted)
    {
        if (horseMounted == mounted)
            return;

        pendingRemoteHurtUntil = -1f;
        horseMounted = mounted;
        if (!mounted)
            StopRemoteRidingAudio();

        // While downed, only remember the transport state. Revive restores the
        // appropriate alive visual after the corpse presentation has been removed.
        if (downedVisualActive || !HasUsableProfile())
            return;

        // A transformed player can still be on a horse in DFU. The horse state remains
        // synchronized, but it must not replace the remote werewolf/wereboar sprite.
        if (IsLycanthropeVisualActive)
            ApplyLycanthropeVisual();
        else if (horseMounted)
            ApplyMountedVisual();
        else
            ApplyCurrentProfile(true);
    }

    private void ApplyLycanthropeVisual()
    {
        if (!IsLycanthropeVisualActive || sprite == null || DaggerfallUnity.Instance == null)
            return;

        RestoreSpriteTint();
        MobileTypes beastType =
            lycanthropeVisualState == 1 ? MobileTypes.Werewolf : MobileTypes.Wereboar;

        type = beastType;
        lastAppliedType = beastType;
        lastAppliedGender = gender;
        lastMountedArchive = -1;
        mountedIdleFrozen = false;
        lycanthropeIdleFrozen = false;

        sprite.FreezeAnims = false;

        // Reuse DFU's native monster definition. This supplies the correct classic archive,
        // 8-direction movement, primary attack, hurt frames, scaling, mirroring, and corpse.
        if (demoEnemy != null)
            demoEnemy.ApplyEnemySettings(
                beastType,
                MobileReactions.Passive,
                MobileGender.Male,
                0,
                true);

        // Werewolf/wereboar have no dedicated idle set. Start from movement and let Check()
        // freeze the first movement pose while the network player is stationary.
        sprite.ChangeEnemyState(MobileStates.Move);
        sprite.FreezeAnims = true;
        lycanthropeIdleFrozen = true;

        RestoreBaseLocalPosition();
        if (paperdollVisualActive) SetMobileUnitRenderersVisible(false);

        if (downedVisualActive)
            ApplyDownedCorpseVisual();
    }

    // DFU reuses the MobileUnitSummary when changing enemy artwork. Its
    // mobile texture loader ORs the previous IsEmissive flag with the new
    // archive's emission texture, and falls back to the entire albedo when
    // an emission map is missing. A glowing mage can therefore leave the
    // following non-emissive Archer glowing with its unmodified skin colors.
    // Reset just this remote standard mobile's imported metadata immediately
    // before native profile setup. Do not edit DFU, VE, DREAM, the texture
    // cache, source textures, or other NPC mobile units.
    static readonly System.Reflection.FieldInfo MobileSummaryField=
        typeof(MobileUnit).GetField("summary",System.Reflection.BindingFlags.Instance|
            System.Reflection.BindingFlags.NonPublic);

    bool ResetImportedMetadataForProfile(MobileUnit unit,
        out DaggerfallWorkshop.Utility.AssetInjection.MobileBillboardImportedTextures previous)
    {
        previous=default(DaggerfallWorkshop.Utility.AssetInjection.MobileBillboardImportedTextures);
        if(unit==null||unit.GetType()!=typeof(DaggerfallMobileUnit)||
            !NetworkClient.active||Mirror.DfuDedicatedServerOptions.Requested)return false;
        PlayerMultiplayer player=GetComponentInParent<PlayerMultiplayer>();
        if(player==null||player.isLocalPlayer)return false;
        var state=unit.Summary;
        previous=state.ImportedTextures;
        if(!previous.HasImportedTextures&&!previous.IsEmissive&&
            previous.Albedo==null&&previous.EmissionMaps==null)return false;
        if(MobileSummaryField==null||MobileSummaryField.FieldType!=typeof(MobileUnit.MobileUnitSummary))
        {
            Debug.LogWarning("[PlayerAppearance] TEST60 could not find the standard mobile summary; leaving imported metadata unchanged.");
            return false;
        }
        try
        {
            state.ImportedTextures=default(DaggerfallWorkshop.Utility.AssetInjection.MobileBillboardImportedTextures);
            MobileSummaryField.SetValue(unit,state);
            return true;
        }
        catch(System.Exception ex)
        {
            Debug.LogWarning("[PlayerAppearance] TEST60 imported state reset skipped: "+ex.Message);
            return false;
        }
    }

    void ApplyFreshRemoteProfile(MobileTypes newType,MobileGender mobileGender)
    {
        MobileUnit previousUnit=null;
        DaggerfallWorkshop.Utility.AssetInjection.MobileBillboardImportedTextures oldImported=
            default(DaggerfallWorkshop.Utility.AssetInjection.MobileBillboardImportedTextures);
        bool cleared=false;
        int previousId=-1;
        try
        {
            previousUnit=demoEnemy.GetMobileBillboardChild();
            if(previousUnit!=null)
            {
                previousId=previousUnit.Enemy.ID;
                cleared=ResetImportedMetadataForProfile(previousUnit,out oldImported);
            }
        }
        catch(System.Exception ex)
        {
            Debug.LogWarning("[PlayerAppearance] TEST60 imported reset preparation skipped: "+ex.Message);
        }
        try
        {
            demoEnemy.ApplyEnemySettings(newType,MobileReactions.Passive,mobileGender,0,true);
        }
        catch
        {
            // Recover only if setup failed before changing the old identity
            // and before supplying a new imported frame array.
            if(cleared&&previousUnit!=null&&previousUnit.Enemy.ID==previousId)
            {
                try
                {
                    var state=previousUnit.Summary;
                    if(!state.ImportedTextures.HasImportedTextures&&state.ImportedTextures.Albedo==null)
                    {
                        state.ImportedTextures=oldImported;
                        MobileSummaryField.SetValue(previousUnit,state);
                    }
                }
                catch(System.Exception ex)
                {
                    Debug.LogWarning("[PlayerAppearance] TEST60 old imported state recovery skipped: "+ex.Message);
                }
            }
            throw;
        }
        if(cleared)
        {
            try
            {
                MobileUnit actual=demoEnemy.GetMobileBillboardChild();
                if(actual!=null)
                {
                    var current=actual.Summary.ImportedTextures;
                    PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST60 profile "+newType+" "+mobileGender+
                        ": imported="+oldImported.HasImportedTextures+" -> "+current.HasImportedTextures+
                        ", emissive="+oldImported.IsEmissive+" -> "+current.IsEmissive+".");
                }
            }
            catch(System.Exception ex)
            {
                Debug.LogWarning("[PlayerAppearance] TEST60 profile diagnostic skipped: "+ex.Message);
            }
        }
    }

    private void ApplyCurrentProfile(bool force = false)
    {
        if (!HasUsableProfile())
            return;

        if (controller == null)
            controller = GetComponent<CharacterController>();

        int customFamily = (!horseMounted && !IsLycanthropeVisualActive)
            ? PlayerVisualOptions.VisualFamily(ownVisualSettings) : 0;
        MobileTypes newType = customFamily > 0
            ? PlayerVisualOptions.TypeForFamily(customFamily - 1) : GetCorrectType(job);
        int visualGender = customFamily > 0
            ? PlayerVisualOptions.VisualGender(ownVisualSettings, gender) : gender;
        MobileGender mobileGender = (visualGender == 0 ? MobileGender.Male : MobileGender.Female);

        // Avoid re-applying the same enemy settings every time PlayerAssets refreshes.
        // Dismounting uses force=true because the DaggerfallMobileUnit currently contains
        // a mounted visual even though the underlying job/gender did not change.
        if (!force && newType == lastAppliedType && visualGender == lastAppliedGender)
        {
            RestoreBaseLocalPosition();
            return;
        }

        pendingRemoteHurtUntil = -1f;
        RestoreSpriteTint();
        type = newType;
        lastAppliedType = newType;
        lastAppliedGender = visualGender;
        lastMountedArchive = -1;
        mountedIdleFrozen = false;
        lycanthropeIdleFrozen = false;

        if (sprite != null)
            sprite.FreezeAnims = false;

        if (demoEnemy != null)
            ApplyFreshRemoteProfile(type, mobileGender);

        ConfigureFemaleSpellswordBowVisual();
        if (sprite != null)
            sprite.ChangeEnemyState(MobileStates.Idle);

        // Do not run GameObjectHelper.AlignControllerToGround() here. The remote
        // PlayerMultiplayer root already owns the networked ground position. Re-aligning
        // this visual child after a class/sprite change can push mage-style sprites a foot
        // or two below the root on some clients. Keep the prefab's original local offset.
        RestoreBaseLocalPosition();
        if (paperdollVisualActive) SetMobileUnitRenderersVisible(false);

        // If a profile refresh arrives while this remote player is downed, keep the
        // corpse visual active and hidden mobile sprite hidden. The refreshed type/gender
        // will still be used next time the corpse texture is rebuilt.
        if (downedVisualActive)
            ApplyDownedCorpseVisual();
    }


    private void ApplyMountedVisual()
    {
        if (IsLycanthropeVisualActive)
        {
            ApplyLycanthropeVisual();
            return;
        }

        if (!HasUsableProfile() || sprite == null || DaggerfallUnity.Instance == null)
            return;

        RestoreSpriteTint();
        int mountedArchive = GetMountedArchive(job, gender);
        if (mountedArchive <= 0)
        {
            ApplyCurrentProfile(true);
            return;
        }

        // These are original classic Daggerfall mobile archives. DaggerfallMobileUnit
        // needs the raw archive for record sizes/frame counts even when texture
        // replacement artwork is available. Fall back cleanly if this installation
        // does not contain the unused archive.
        if (!MountedArchiveExists(mountedArchive))
        {
            if (!warnedMissingMountedArchive)
            {
                warnedMissingMountedArchive = true;
                Debug.LogWarning(
                    "[SpriteMultiplayer] Mounted archive " + mountedArchive +
                    " was not found in ARENA2. Keeping the normal remote player visual.");
            }

            ApplyCurrentProfile(true);
            return;
        }

        MobileTypes templateType = GetMountedTemplateType(mountedArchive);
        MobileEnemy mountedEnemy;
        if (!GameObjectHelper.EnemyDict.TryGetValue((int)templateType, out mountedEnemy))
        {
            Debug.LogWarning(
                "[SpriteMultiplayer] Could not find mounted visual template " +
                templateType + " for archive " + mountedArchive + ".");
            ApplyCurrentProfile(true);
            return;
        }

        MobileGender mobileGender =
            (gender == 0 ? MobileGender.Male : MobileGender.Female);

        // Use the animation definition from the rider family that the mounted archive
        // was made from, rather than the player's unrelated class animation table.
        // Only the visual DaggerfallMobileUnit is changed; PlayerMultiplayer gameplay,
        // collision, authority, and the real local PlayerAdvanced remain untouched.
        mountedEnemy.Gender = mobileGender;
        mountedEnemy.MaleTexture = mountedArchive;
        mountedEnemy.FemaleTexture = mountedArchive;
        mountedEnemy.Reactions = MobileReactions.Passive;

        // The unused mounted archives do not have the ordinary humanoid idle/ranged/
        // spell record ranges. Mark those states unavailable so DaggerfallMobileUnit
        // uses the movement orientations for Idle instead of requesting missing records.
        mountedEnemy.PrimaryAttackAnimFrames = new int[] { 1, 2, 3, 4, 5, 6, 7, -1, 0 };
        mountedEnemy.ChanceForAttack2 = 0;
        mountedEnemy.ChanceForAttack3 = 0;
        mountedEnemy.ChanceForAttack4 = 0;
        mountedEnemy.ChanceForAttack5 = 0;
        mountedEnemy.HasIdle = false;
        mountedEnemy.HasRangedAttack1 = false;
        mountedEnemy.HasRangedAttack2 = false;
        mountedEnemy.HasSpellAnimation = false;

        sprite.FreezeAnims = false;
        mountedIdleFrozen = false;

        sprite.SetEnemy(
            DaggerfallUnity.Instance,
            mountedEnemy,
            MobileReactions.Passive,
            sprite.ClassicSpawnDistanceType);

        sprite.ChangeEnemyState(MobileStates.Idle);
        lastMountedArchive = mountedArchive;
        RestoreBaseLocalPosition();
    }

    private bool MountedArchiveExists(int archive)
    {
        try
        {
            if (DaggerfallUnity.Instance == null ||
                string.IsNullOrEmpty(DaggerfallUnity.Instance.Arena2Path))
                return false;

            string fileName = string.Format("TEXTURE.{0:000}", archive);
            string path = Path.Combine(DaggerfallUnity.Instance.Arena2Path, fileName);
            return File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private int GetMountedArchive(string currentJob, int currentGender)
    {
        bool female = currentGender != 0;

        switch (currentJob)
        {
            // 487/488 -> 493/494.
            case "Knight":
            case "Warrior":
            case "Barbarian":
            case "Monk":
                return female ? 493 : 494;

            // Ranger/Archer use 481/482 on foot.
            // Female has the exact 481 -> 495 mounted counterpart.
            // There is no known male 482 -> 496 mounted set, so male falls back to 494.
            case "Ranger":
            case "Archer":
                return female ? 495 : 494;

            // Exact Spellsword pair plus closest available magic/light fallback.
            case "Spellsword":
            case "Battlemage":
            case "Nightblade":
            case "Mage":
            case "Sorcerer":
            case "Healer":
            case "Bard":
            case "Thief":
            case "Burglar":
            case "Acrobat":
            case "Rogue":
            case "Assassin":
                return female ? 491 : 492;

            // Unknown/custom classes use the normal MP Thief visual on foot.
            // Use the medium rider family as the closest mounted match.
            default:
                return female ? 493 : 494;
        }
    }

    private MobileTypes GetMountedTemplateType(int mountedArchive)
    {
        switch (mountedArchive)
        {
            // Match the animation definition to the classic mobile family whose
            // texture archive was used to make the mounted set:
            // 477/478 -> 491/492, 487/488 -> 493/494, 481 -> 495.
            case 493:
            case 494:
                return MobileTypes.Warrior;

            case 495:
                return MobileTypes.Ranger;

            case 491:
            case 492:
            default:
                return MobileTypes.Sorcerer;
        }
    }

    public void SetDownedVisual(bool downed)
    {
        if (downedVisualActive == downed)
            return;

        pendingRemoteHurtUntil = -1f;
        downedVisualActive = downed;
        if (downed)
            StopRemoteRidingAudio();

        if (downed)
            ApplyDownedCorpseVisual();
        else
            RestoreAliveVisual();
    }

    private void ApplyDownedCorpseVisual()
    {
        if (!useCorpseVisualWhenDowned)
            return;

        EnsureDownedCorpseVisual();

        if (downedCorpseVisual != null)
            downedCorpseVisual.SetActive(true);

        if (sprite != null)
        {
            // Never carry a mounted animation freeze into the downed/revive lifecycle.
            sprite.FreezeAnims = false;
            mountedIdleFrozen = false;
            lycanthropeIdleFrozen = false;

            // Stop current attack/move animation before hiding the mobile unit.
            sprite.ChangeEnemyState(MobileStates.Idle);
            sprite.enabled = false;
        }

        if (hideMobileUnitWhileDowned)
            SetMobileUnitRenderersVisible(false);

        RestoreBaseLocalPosition();
    }

    private void RestoreAliveVisual()
    {
        if (downedCorpseVisual != null)
            downedCorpseVisual.SetActive(false);

        if (IsLycanthropeVisualActive)
            ApplyLycanthropeVisual();
        else if (horseMounted)
            ApplyMountedVisual();
        else
            ApplyCurrentProfile(true);

        SetMobileUnitRenderersVisible(!paperdollVisualActive);

        if (sprite != null)
        {
            sprite.enabled = true;
            sprite.ChangeEnemyState(MobileStates.Idle);
        }

        RestoreBaseLocalPosition();
    }

    private void EnsureDownedCorpseVisual()
    {
        int archive;
        int record;
        if (!TryGetCurrentCorpseTexture(out archive, out record))
            return;

        Transform corpseParent = GetDownedCorpseParent();
        if (corpseParent == null)
            corpseParent = transform;

        if (downedCorpseVisual == null)
        {
            GameObject prefab = null;
            if (DaggerfallUnity.Instance != null && DaggerfallUnity.Instance.Option_LootContainerPrefab != null)
                prefab = DaggerfallUnity.Instance.Option_LootContainerPrefab.gameObject;

            if (prefab != null)
                downedCorpseVisual = GameObjectHelper.InstantiatePrefab(prefab, "MP Downed Corpse Visual", corpseParent, corpseParent.position);
            else
                downedCorpseVisual = new GameObject("MP Downed Corpse Visual");

            downedCorpseVisual.transform.parent = corpseParent;
            downedCorpseVisual.transform.localRotation = Quaternion.identity;
            downedCorpseVisual.transform.localScale = Vector3.one;

            // This is a visual-only corpse. Do not let it become lootable or block clicks
            // intended for the downed PlayerMultiplayer revive raycast.
            Component lootComponent = downedCorpseVisual.GetComponent("DaggerfallLoot");
            if (lootComponent != null)
                Destroy(lootComponent);

            Collider[] colliders = downedCorpseVisual.GetComponentsInChildren<Collider>(true);
            for (int i = 0; i < colliders.Length; i++)
                Destroy(colliders[i]);

            downedCorpseBillboard = downedCorpseVisual.GetComponentInChildren<Billboard>(true);
            if (downedCorpseBillboard == null)
                downedCorpseBillboard = downedCorpseVisual.AddComponent<Billboard>();
        }
        else if (downedCorpseVisual.transform.parent != corpseParent)
        {
            downedCorpseVisual.transform.parent = corpseParent;
            downedCorpseVisual.transform.localRotation = Quaternion.identity;
            downedCorpseVisual.transform.localScale = Vector3.one;
        }

        if (downedCorpseBillboard != null)
        {
            downedCorpseBillboard.SetMaterial(archive, record);

            Vector3 localPosition = corpseLocalOffset;

            // The visual-only corpse is parented to the PlayerMultiplayer root, whose origin is
            // already near the remote player's feet/ground position. DFU corpse billboards do not
            // need the normal half-height lift here. In fact, even local Y=0 is too high on this
            // prefab, so apply a small negative Y offset instead. This is intentionally fixed and
            // not based on billboard height, because different fake-player mobiles share the same
            // grounded root but have different visual child offsets.
            if (corpseParent != transform)
                localPosition.y += corpseGroundYOffset;

            downedCorpseVisual.transform.localPosition = localPosition;
        }
    }

    private Transform GetDownedCorpseParent()
    {
        if (parentCorpseVisualToPlayerRoot)
        {
            PlayerMultiplayer playerMultiplayer = GetComponentInParent<PlayerMultiplayer>();
            if (playerMultiplayer != null)
                return playerMultiplayer.transform;
        }

        return transform;
    }

    private bool TryGetCurrentCorpseTexture(out int archive, out int record)
    {
        archive = 0;
        record = 0;

        MobileEnemy mobileEnemy;
        if (!GameObjectHelper.EnemyDict.TryGetValue((int)type, out mobileEnemy))
            return false;

        int corpseTexture = mobileEnemy.CorpseTexture;
        if (gender != 0 && mobileEnemy.FemaleCorpseTexture != 0)
            corpseTexture = mobileEnemy.FemaleCorpseTexture;

        if (corpseTexture == 0)
            return false;

        EnemyBasics.ReverseCorpseTexture(corpseTexture, out archive, out record);
        return true;
    }

    private void SetMobileUnitRenderersVisible(bool visible)
    {
        if (sprite == null)
            return;

        Renderer[] renderers = sprite.GetComponentsInChildren<Renderer>(true);
        for (int i = 0; i < renderers.Length; i++)
        {
            Renderer r = renderers[i];
            if (r == null)
                continue;

            if (downedCorpseVisual != null && r.transform.IsChildOf(downedCorpseVisual.transform))
                continue;
            // The paperdoll is a completely separate presentation renderer.
            // Do not hide it if the mobile unit and paperdoll share a parent.
            if (r.gameObject.name == "MP Paperdoll (visual only)")
                continue;

            r.enabled = visible;
        }
    }

    IEnumerator Check()
    {
        yield return new WaitForSeconds(0.1f);
        Vector3 lastPos = transform.position;lastPos.y = 0;
        while(true)
        {
            if (!downedVisualActive && sprite != null && !sprite.IsPlayingOneShot()){
                Vector3 actualPos = transform.position; actualPos.y = 0;
                bool moving = Vector3.Distance(lastPos, actualPos) > minDistance;

                if (moving){
                    // Mounted and werebeast idle both use FreezeAnims. Always release that
                    // frozen first movement pose before the remote player starts moving.
                    if (lastMountedArchive > 0 || IsLycanthropeVisualActive){
                        if (sprite.FreezeAnims)
                            sprite.FreezeAnims = false;
                        mountedIdleFrozen = false;
                        lycanthropeIdleFrozen = false;
                    }

                    sprite.ChangeEnemyState(MobileStates.Move);
                    lastPos = actualPos;
                }else{
                    if (IsLycanthropeVisualActive){
                        // Werewolf/wereboar have no dedicated idle animation. Match the mounted
                        // visual rule: reset to movement pose and freeze the first frame.
                        if (!lycanthropeIdleFrozen || !sprite.FreezeAnims){
                            sprite.FreezeAnims = false;
                            sprite.ChangeEnemyState(MobileStates.Move);
                            sprite.FreezeAnims = true;
                            lycanthropeIdleFrozen = true;
                        }
                        mountedIdleFrozen = false;
                    }else if (lastMountedArchive > 0){
                        // Mounted archives have no true humanoid idle animation.
                        // Reset to the first movement pose once, then freeze that frame
                        // until the remote player actually moves again.
                        if (!mountedIdleFrozen || !sprite.FreezeAnims){
                            sprite.FreezeAnims = false;
                            sprite.ChangeEnemyState(MobileStates.Move);
                            sprite.FreezeAnims = true;
                            mountedIdleFrozen = true;
                        }
                        lycanthropeIdleFrozen = false;
                    }else{
                        // Never allow a special visual freeze to leak into normal on-foot visuals.
                        if (sprite.FreezeAnims)
                            sprite.FreezeAnims = false;
                        mountedIdleFrozen = false;
                        lycanthropeIdleFrozen = false;
                        sprite.ChangeEnemyState(MobileStates.Idle);
                    }
                }
            }

            // Separate from the sprite animation so paperdolls and movement during
            // attack animations use the same local surface-aware audio.
            UpdateRemoteFootsteps();

            // Keep the visual child at the same local offset under its networked root.
            // The old ground-align pass could preserve the wrong offset after a temporary
            // class/profile switch, especially with mage-type visuals.
            RestoreBaseLocalPosition();

            yield return new WaitForSeconds(0.1f);
        }
    }

    private void ResetRemoteFootsteps()
    {
        StopRemoteRidingAudio();
        footstepSampleValid = false;
        footstepDistance = 0f;
        footstepSupport = null;
        footstepWasWet = false;
        footstepLastWaterBlock = -1;
    }

    private void UpdateRemoteFootsteps()
    {
        // On a dedicated server NetworkClient.active is false; no audio/physics work.
        if (!NetworkClient.active || aud == null || downedVisualActive ||
            !HasUsableProfile())
        {
            ResetRemoteFootsteps();
            return;
        }

        if (footstepPlayer == null)
        {
            footstepPlayer = GetComponentInParent<PlayerMultiplayer>();
            if (footstepPlayer != null)
            {
                footstepCoordinates = footstepPlayer.GetComponent<PositionMultiplayer>();
                footstepController = footstepPlayer.GetComponent<CharacterController>();
                footstepPlayerAssets = footstepPlayer.GetComponent<PlayerAssets>();
            }
        }

        GameManager gm = GameManager.Instance;
        if (footstepPlayer == null || footstepPlayer.isLocalPlayer || footstepPlayer.IsDownedForRevive ||
            footstepPlayer.LifeState != PlayerMultiplayer.MultiplayerLifeState.Alive ||
            footstepCoordinates == null || gm == null || gm.PlayerObject == null ||
            gm.PlayerEnterExit == null || gm.StreamingWorld == null ||
            gm.SaveLoadManager == null || gm.SaveLoadManager.LoadInProgress ||
            gm.StreamingWorld.IsRepositioningPlayer || !gm.IsPlayingGame() ||
            !footstepCoordinates.ShouldShowRemoteVisualForCurrentCoordinates() ||
            (footstepCoordinates.visual != null && !footstepCoordinates.visual.activeInHierarchy))
        {
            ResetRemoteFootsteps();
            return;
        }

        Vector3 position = footstepPlayer.transform.position;
        AudioSource source = aud.AudioSource;
        if (source == null || !source.isActiveAndEnabled ||
            (source.spatialBlend > 0f &&
             (position - gm.PlayerObject.transform.position).sqrMagnitude > source.maxDistance * source.maxDistance))
        {
            ResetRemoteFootsteps();
            return;
        }

        PlayerEnterExit enterExit = gm.PlayerEnterExit;
        DaggerfallDungeon dungeon = enterExit.IsPlayerInsideDungeon ? enterExit.Dungeon : null;
        DaggerfallInterior interior = enterExit.IsPlayerInsideBuilding ? enterExit.Interior : null;
        if (!SharesFootstepSpace(gm, position, dungeon, interior))
        {
            ResetRemoteFootsteps();
            return;
        }

        StreamingWorld world = gm.StreamingWorld;
        bool exterior = !enterExit.IsPlayerInside;
        // The listener's loaded geometry is authoritative for the local audio effect.
        // Reset on streaming frame changes rather than count a floating-origin snap as a step.
        if (!footstepSampleValid || footstepContextDungeon != dungeon || footstepContextInterior != interior ||
            (exterior && (footstepMapX != world.MapPixelX || footstepMapY != world.MapPixelY ||
                          (footstepLastWorldCompensation - world.WorldCompensation).sqrMagnitude > 0.0001f)))
        {
            ResetRemoteFootsteps();
            footstepSampleValid = true;
            footstepContextDungeon = dungeon;
            footstepContextInterior = interior;
            footstepMapX = world.MapPixelX;
            footstepMapY = world.MapPixelY;
            footstepLastWorldCompensation = world.WorldCompensation;
            RememberFootstepPosition(position);
            // Establish the support at the first sample, so a moving ship does not
            // look like the passenger is walking merely because its transform moves.
            RaycastHit initialGround;
            if ((dungeon == null || NetworkDungeonGrid.Contains(dungeon, position)) &&
                TryGetFootstepGround(gm, position, out initialGround))
                SetFootstepSupport(initialGround, position);
            return;
        }

        Vector3 rawDelta = position - footstepLastPosition;
        Vector3 previousPosition = footstepSupport != null
            ? footstepSupport.TransformPoint(footstepSupportLocalPosition)
            : footstepLastPosition;
        Vector3 delta = position - previousPosition;
        RememberFootstepPosition(position);

        if (rawDelta.sqrMagnitude > RemoteMaxSampleMovement * RemoteMaxSampleMovement ||
            Mathf.Abs(rawDelta.y) > 4f || delta.sqrMagnitude > RemoteMaxSampleMovement * RemoteMaxSampleMovement)
        {
            ResetRemoteFootsteps();
            return;
        }

        // Riding sequences have their own cadence, not one sound per 2.5m step.
        // Run only after the existing remote location and teleport checks pass.
        UpdateRemoteRidingAudio(gm, exterior, position);

        float horizontalDistance = new Vector2(delta.x, delta.z).magnitude;
        if (horizontalDistance <= minDistance)
        {
            // Keep the partial stride but do not accumulate stationary interpolation jitter.
            return;
        }

        footstepDistance += horizontalDistance;
        if (footstepDistance < RemoteStepDistance)
            return;

        // At most one sound per sample: never replay a backlog after a stall.
        footstepDistance = 0f;
        if (dungeon != null && !NetworkDungeonGrid.Contains(dungeon, position))
        {
            ResetRemoteFootsteps();
            return;
        }
        RaycastHit ground;
        bool hasGroundHit = TryGetFootstepGround(gm, position, out ground);
        if (hasGroundHit)
            SetFootstepSupport(ground, position);
        else
            footstepSupport = null;

        SoundClips first, second;
        bool water;
        if (!TrySelectFootstep(gm, position, dungeon, interior, hasGroundHit, ground,
                               out first, out second, out water))
            return;

        // Like PlayerFootsteps, ordinary footsteps are suppressed while mounted.
        // Exterior water splashes remain additive to the separate riding audio.
        if (horseMounted && (!exterior || !water))
            return;

        SoundClips clip = footstepAlternate ? second : first;
        aud.PlayOneShot((int)clip, 1, 0.7f);
        footstepAlternate = !footstepAlternate;
    }

    private void StopRemoteRidingAudio()
    {
        if (remoteRidingSource != null && remoteRidingSource.isPlaying)
            remoteRidingSource.Stop();
        if (remoteNeighSource != null && remoteNeighSource.isPlaying)
            remoteNeighSource.Stop();
        nextRemoteNeighTime = 0f;
    }

    private AudioSource CreateRemoteRidingSource()
    {
        AudioSource source = remoteRidingAudioObject.AddComponent<AudioSource>();
        source.playOnAwake = false;
        source.spatialBlend = 1f;
        source.rolloffMode = AudioRolloffMode.Linear;
        source.minDistance = RemoteRidingMinDistance;
        source.maxDistance = RemoteRidingMaxDistance;
        source.dopplerLevel = 0f;
        return source;
    }

    private void EnsureRemoteRidingAudio()
    {
        if (remoteRidingAudioObject != null)
            return;

        // Separate child avoids changing which AudioSource DaggerfallAudioSource
        // resolves on its own GameObject. Neither source modifies footsteps/attacks.
        remoteRidingAudioObject = new GameObject("MP Riding Audio");
        remoteRidingAudioObject.transform.SetParent(footstepPlayer.transform, false);
        remoteRidingSource = CreateRemoteRidingSource();
        remoteRidingSource.loop = true;
        remoteNeighSource = CreateRemoteRidingSource();
        remoteNeighSource.loop = false;
        remoteSlowHoofClip = aud.GetAudioClip((int)SoundClips.HorseClop);
        remoteNormalHoofClip = aud.GetAudioClip((int)SoundClips.HorseClop2);
        remoteCartClip = aud.GetAudioClip((int)SoundClips.HorseAndCart);
        remoteNeighClip = aud.GetAudioClip((int)SoundClips.AnimalHorse);
    }

    private void UpdateRemoteRidingAudio(GameManager gm, bool exterior, Vector3 position)
    {
        if (!horseMounted || !exterior || GameManager.IsGamePaused ||
            (position - gm.PlayerObject.transform.position).sqrMagnitude >= RemoteRidingMaxDistance * RemoteRidingMaxDistance)
        {
            StopRemoteRidingAudio();
            return;
        }
        if (footstepPlayerAssets == null)
            footstepPlayerAssets = footstepPlayer.GetComponent<PlayerAssets>();
        if (footstepPlayerAssets == null)
        {
            StopRemoteRidingAudio();
            return;
        }

        EnsureRemoteRidingAudio();
        byte flags = footstepPlayerAssets.MountedAudioFlags;
        bool moving = (flags & PlayerAssets.RidingAudioMoving) != 0;
        bool cart = (flags & PlayerAssets.RidingAudioCart) != 0;
        bool slow = (flags & PlayerAssets.RidingAudioSlow) != 0;
        bool running = (flags & PlayerAssets.RidingAudioRunning) != 0;
        float baseVolume = (gm.TransportManager != null ? gm.TransportManager.RidingVolumeScale : 0.6f)
            * DaggerfallUnity.Settings.SoundVolume;
        remoteRidingSource.volume = baseVolume * (slow ? 0.5f : 1f);
        remoteRidingSource.pitch = running ? 1.2f : 1f;

        if (moving)
        {
            AudioClip clip = cart ? remoteCartClip : (slow ? remoteSlowHoofClip : remoteNormalHoofClip);
            if (remoteRidingSource.clip != clip)
            {
                remoteRidingSource.Stop();
                remoteRidingSource.clip = clip;
            }
            if (clip != null && !remoteRidingSource.isPlaying)
                remoteRidingSource.Play();
        }
        else if (remoteRidingSource.isPlaying)
            remoteRidingSource.Stop();

        // Vanilla neighs even when standing still, including cart mode. Use a
        // separate 3D source so neither the hoof pitch nor slow volume affects it.
        remoteNeighSource.volume = baseVolume;
        if (nextRemoteNeighTime <= 0f)
            nextRemoteNeighTime = Time.time + Random.Range(2f, 40f);
        else if (Time.time >= nextRemoteNeighTime)
        {
            if (remoteNeighClip != null)
                remoteNeighSource.PlayOneShot(remoteNeighClip);
            nextRemoteNeighTime = Time.time + Random.Range(2f, 40f);
        }
    }

    private bool SharesFootstepSpace(GameManager gm, Vector3 position, DaggerfallDungeon dungeon,
                                      DaggerfallInterior interior)
    {
        PositionMultiplayer.PartyLocationState state = footstepCoordinates.PartyCurrentLocationState;
        bool remoteDungeon = state == PositionMultiplayer.PartyLocationState.DungeonInterior;
        bool remoteBuilding = state == PositionMultiplayer.PartyLocationState.BuildingInterior;
        bool known = state != PositionMultiplayer.PartyLocationState.Unknown;

        if (dungeon != null)
        {
            if (known && !remoteDungeon)
                return false;
            string id = footstepCoordinates.PartyDungeonInstanceId;
            if (!string.IsNullOrEmpty(id) && id != dungeon.DungeonInstanceId)
                return false;
            // Cheap vertical rejection during movement sampling. Exact grid bounds and
            // block checks are performed only at initialization / when a step is due.
            return Mathf.Abs(position.y - dungeon.GridPosition.y) <= 145f;
        }

        if (interior != null)
        {
            if (known && !remoteBuilding)
                return false;
            int key = footstepCoordinates.PartyBuildingKey;
            if (key != 0 && key != interior.EntryDoor.buildingKey)
                return false;
            int mapId = footstepCoordinates.NpcBuildingRevealMapID;
            if (mapId >= 0 && gm.PlayerGPS != null && mapId != gm.PlayerGPS.CurrentMapID)
                return false;
            // MP buildings use a separate Y space. With party location sharing off,
            // only the existing visibility/physical ground checks are available.
            return Mathf.Abs(position.y - gm.PlayerObject.transform.position.y) < 80f;
        }

        return !gm.PlayerEnterExit.IsPlayerInside && !remoteDungeon && !remoteBuilding && position.y > -100f;
    }

    private float GetFootstepHalfHeight()
    {
        return footstepController != null
            ? Mathf.Max(0.1f, footstepController.height * 0.5f * Mathf.Abs(footstepController.transform.lossyScale.y))
            : 0.95f;
    }

    private Vector3 GetFootstepRayOrigin(Vector3 position)
    {
        return footstepController != null
            ? footstepController.transform.TransformPoint(footstepController.center)
            : position;
    }

    private bool TryGetFootstepGround(GameManager gm, Vector3 position, out RaycastHit ground)
    {
        ground = default(RaycastHit);
        // Use the physical network root, not the sprite (which has visual Y adjustments).
        Vector3 origin = GetFootstepRayOrigin(position);
        float range = Mathf.Max(2f, GetFootstepHalfHeight() + RemoteGroundTolerance);
        int count = Physics.RaycastNonAlloc(origin, Vector3.down, footstepHits, range,
                                             Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        // A full buffer can omit the closest floor. Fail silently rather than select
        // a random material or allocate a RaycastAll array.
        if (count == footstepHits.Length)
            return false;
        float best = float.MaxValue;
        for (int i = 0; i < count; i++)
        {
            RaycastHit hit = footstepHits[i];
            if (hit.collider == null || hit.distance >= best)
                continue;
            Transform hitTransform = hit.collider.transform;
            if (hitTransform.IsChildOf(gm.PlayerObject.transform) ||
                hit.collider.GetComponentInParent<PlayerMultiplayer>() != null)
                continue;
            // Remote NPC/enemy collision proxies are not floor material either.
            if (hit.collider.GetComponentInParent<DaggerfallEntityBehaviour>() != null)
                continue;
            ground = hit;
            best = hit.distance;
        }
        return ground.collider != null;
    }

    private void RememberFootstepPosition(Vector3 position)
    {
        footstepLastPosition = position;
        if (footstepSupport != null)
            footstepSupportLocalPosition = footstepSupport.InverseTransformPoint(position);
    }

    private void SetFootstepSupport(RaycastHit hit, Vector3 position)
    {
        // Only use close physical surfaces as moving reference frames, not a deep
        // terrain hit below a swimmer or a levitating player.
        footstepSupport = hit.distance <= GetFootstepHalfHeight() + RemoteGroundTolerance
            ? hit.collider.transform : null;
        RememberFootstepPosition(position);
    }

    private static int GetFootstepTerrainTile(DaggerfallTerrain terrain, Vector3 position)
    {
        // Same coordinate conversion and /4 variant removal as StreamingWorld.
        int dim = MapsFile.WorldMapTileDim;
        if (terrain == null || terrain.TileMap == null || terrain.TileMap.Length < dim * dim)
            return -1;
        Vector3 relative = position - terrain.transform.position;
        float size = MapsFile.WorldMapTerrainDim * MeshReader.GlobalScale;
        int x = Mathf.Clamp((int)(dim * relative.x / size), 0, dim - 1);
        int z = Mathf.Clamp((int)(dim * relative.z / size), 0, dim - 1);
        return terrain.TileMap[z * dim + x].r / 4;
    }

    private static bool IsFootstepWaterTile(int tile)
    {
        // PlayerMotor.OnShallowWaterTile plus the full-water tile.
        return tile == 0 || tile == 5 || tile == 6 || tile == 8 || tile == 20 ||
               tile == 21 || tile == 23 || tile == 30 || tile == 31 ||
               (tile >= 33 && tile <= 36) || tile == 49;
    }

    private bool TrySelectFootstep(GameManager gm, Vector3 position, DaggerfallDungeon dungeon,
                                    DaggerfallInterior interior, bool hasHit, RaycastHit ground,
                                    out SoundClips first, out SoundClips second, out bool water)
    {
        first = SoundClips.PlayerFootstepStone1;
        second = SoundClips.PlayerFootstepStone2;
        water = false;
        bool grounded = hasHit && ground.distance <= GetFootstepHalfHeight() + RemoteGroundTolerance;

        if (dungeon != null)
        {
            if (hasHit)
            {
                DaggerfallDungeon hitDungeon = ground.collider.GetComponentInParent<DaggerfallDungeon>();
                if (hitDungeon != null && hitDungeon != dungeon)
                    return false;
            }
            int block = dungeon.GetPlayerBlockIndex(position);
            if (block < 0)
                return false;
            float surface;
            if (block != footstepLastWaterBlock)
                footstepWasWet = false;
            footstepLastWaterBlock = block;
            if (TryGetRemoteDungeonWater(gm, dungeon, block, position, out surface))
            {
                // Match PlayerEnterExit's swimming threshold and PlayerFootsteps' shallow
                // and reset offsets. Swimming does not require floor contact.
                bool swimming = position.y + 50 * MeshReader.GlobalScale - 0.95f < surface;
                bool shallow = position.y - 0.57f < surface ||
                               (footstepWasWet && position.y - 0.95f < surface);
                if (swimming || shallow)
                {
                    first = second = swimming ? SoundClips.SplashSmall : SoundClips.SplashSmallLow;
                    water = true;
                    footstepWasWet = true;
                    return swimming || grounded;
                }
            }
            footstepWasWet = false;
            return grounded;
        }

        footstepWasWet = false;
        if (interior != null)
        {
            if (hasHit)
            {
                DaggerfallInterior hitInterior = ground.collider.GetComponentInParent<DaggerfallInterior>();
                if (hitInterior != null && hitInterior != interior)
                    return false;
            }
            first = SoundClips.PlayerFootstepWood1;
            second = SoundClips.PlayerFootstepWood2;
            return grounded;
        }

        if (!hasHit)
            return false;

        DaggerfallTerrain terrain = ground.collider.GetComponent<DaggerfallTerrain>();
        int tile = GetFootstepTerrainTile(terrain, position);
        if (terrain != null && tile < 0)
            return false; // Terrain is not ready yet.
        if (terrain != null && IsFootstepWaterTile(tile))
        {
            // Vanilla uses SplashSmall for both exterior water walking and swimming.
            first = second = SoundClips.SplashSmall;
            water = true;
            return true;
        }
        if (!grounded)
            return false;
        if (tile == 46 || tile == 47 || tile == 55 || ground.collider.tag == "StaticGeometry")
            return true;

        // Use the actual terrain climate when available, not the listener's map tile.
        int climate = terrain != null ? terrain.MapData.worldClimate :
                      (gm.PlayerGPS != null ? gm.PlayerGPS.CurrentClimateIndex : -1);
        bool snow = climate >= 0 && DaggerfallUnity.Instance.WorldTime.Now.SeasonValue == DaggerfallDateTime.Seasons.Winter &&
                    !WeatherManager.IsSnowFreeClimate(climate);
        first = snow ? SoundClips.PlayerFootstepSnow1 : SoundClips.PlayerFootstepOutside1;
        second = snow ? SoundClips.PlayerFootstepSnow2 : SoundClips.PlayerFootstepOutside2;
        return true;
    }

    private bool TryGetRemoteDungeonWater(GameManager gm, DaggerfallDungeon dungeon, int block,
                                           Vector3 position, out float surface)
    {
        surface = 0f;
        if (block < 0)
            return false;
        DFLocation.DungeonBlock blockData;
        dungeon.GetBlockData(block, out blockData);
        if (blockData.WaterLevel == 10000)
            return false;

        // Offset-aware classic water surface; never use the raw water height at Y=0.
        float baseY = Mathf.Abs(dungeon.PositionY) > 0.01f ? dungeon.PositionY : dungeon.transform.position.y;
        surface = baseY - blockData.WaterLevel * MeshReader.GlobalScale;
        if (!NetworkServer.active || !dungeon.IsNetworkDungeonInstance)
            return true;

        // Host-side generated water can differ slightly from the classic height.
        // Reuse the local PlayerEnterExit cache if both players are in the same block.
        float visualY;
        if (dungeon.GetPlayerBlockIndex(gm.PlayerObject.transform.position) == block &&
            gm.PlayerEnterExit.TryGetDungeonWaterSurfaceWorldY(out visualY))
        {
            surface = visualY;
            return true;
        }

        // Otherwise mirror PlayerEnterExit's visual fallback, with positive AND
        // negative caching per dungeon/block. No repeated renderer scan per step.
        if (footstepWaterCacheDungeon != dungeon || footstepWaterCacheBlock != block)
        {
            footstepWaterCacheDungeon = dungeon;
            footstepWaterCacheBlock = block;
            footstepWaterCacheValid = false;
            float best = float.MaxValue;
            Renderer[] renderers = dungeon.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null)
                    continue;
                Material material = renderer.sharedMaterial;
                if (renderer.gameObject.name.IndexOf("water", System.StringComparison.OrdinalIgnoreCase) < 0 &&
                    (material == null || material.name.IndexOf("water", System.StringComparison.OrdinalIgnoreCase) < 0))
                    continue;
                Bounds bounds = renderer.bounds;
                float dx = Mathf.Max(0f, Mathf.Max(bounds.min.x - position.x, position.x - bounds.max.x));
                float dz = Mathf.Max(0f, Mathf.Max(bounds.min.z - position.z, position.z - bounds.max.z));
                float score = dx * dx + dz * dz;
                if (score < best)
                {
                    best = score;
                    footstepWaterCacheSurface = bounds.center.y;
                    footstepWaterCacheValid = true;
                }
            }
        }
        if (footstepWaterCacheValid)
            surface = footstepWaterCacheSurface;
        return true;
    }

    public void playAttack()
    {
        if (downedVisualActive)
            return;

        if (aud != null)
            aud.PlayOneShot(attackSound);

        if (sprite != null)
        {
            // A stationary mounted player or werebeast can be frozen on the first movement
            // frame. Release that freeze before starting the native primary attack.
            if (lastMountedArchive > 0 || IsLycanthropeVisualActive)
            {
                if (sprite.FreezeAnims)
                    sprite.FreezeAnims = false;
                mountedIdleFrozen = false;
                lycanthropeIdleFrozen = false;
            }

            sprite.ChangeEnemyState(MobileStates.PrimaryAttack);
        }

    }

    public void playBow()
    {
        if (downedVisualActive)
            return;

        if (aud != null)
            aud.PlayOneShot(bowSound);

        // Preserve the actual bow sound, but do not simulate a different action
        // when this selected sprite family has no real bow pose.
        PlayRemoteHumanRangedVisual(false);
    }

    // The existing player-spell cosmetic RPC owns sound, impact and missile
    // presentation. This method only starts the appropriate body animation.
    public void playSpell()
    {
        PlayRemoteHumanRangedVisual(true);
    }

    // Route the selected *visual archive*, not the real character career:
    // custom sprite mode and actual class sprite mode share this mapping.
    // These are the reviewed original motion sets; native RangedAttack1
    // does not necessarily mean a bow (six archive variants show casting).
    private static bool TryGetRemoteHumanRangedState(int archive, bool spell, out MobileStates state)
    {
        state = MobileStates.Idle;
        switch (archive)
        {
            case 475: // Female spellsword: casting (20–24), bow (25–29).
            case 489: // Female battlemage/nightblade.
            case 490: // Male battlemage/nightblade.
                state = spell ? MobileStates.Spell : MobileStates.RangedAttack2;
                return true;
            case 476: // Male spellsword has no bow records.
            case 485: // Mage/healer.
            case 486:
                if (!spell) return false;
                state = MobileStates.Spell;
                return true;
            case 477: // Sorcerer artwork is bow-only, despite the class name.
            case 478:
            case 479: // Rogue/assassin.
            case 480:
            case 481: // Archer/ranger.
            case 482:
            case 483: // Bard/burglar/acrobat/thief.
            case 484:
            case 487: // Monk/barbarian/warrior/knight.
            case 488:
                if (spell) return false;
                state = MobileStates.RangedAttack1;
                return true;
            default:
                return false;
        }
    }

    // The native animation setter assumes the corresponding state table
    // AND its frame sequence exist. Check all five facing records before
    // starting a one-shot, including texture replacement record counts.
    private bool RemoteRangedFramesAvailable(int firstRecord, int[] sequence, bool allowArrowMarker)
    {
        MobileUnit actual=ResolveVisibleMobile();
        if (actual == null || !actual.IsSetup || sequence == null ||
            sequence.Length == 0 || sequence[0] < 0)
            return false;
        int[] counts = actual.Summary.RecordFrames;
        if (counts == null || counts.Length < firstRecord + 5)
            return false;
        int minimum = int.MaxValue;
        var imported=actual.Summary.ImportedTextures;
        bool checkReplacement=sprite is VanillaEnhancedMultiplayerMobileProxy && imported.HasImportedTextures;
        for (int record = firstRecord; record < firstRecord + 5; record++)
        {
            minimum = Mathf.Min(minimum, counts[record]);
            if(checkReplacement)
            {
                if(imported.Albedo==null || record>=imported.Albedo.Length || imported.Albedo[record]==null)
                    return false;
                minimum=Mathf.Min(minimum,imported.Albedo[record].Length);
            }
        }
        if (minimum <= 0)
            return false;
        for (int i = 0; i < sequence.Length; i++)
        {
            int frame = sequence[i];
            if (frame == -1 && allowArrowMarker && i > 0 && i < sequence.Length - 1 &&
                sequence[i + 1] >= 0)
                continue;
            if (frame < 0 || frame >= minimum)
                return false;
            if(checkReplacement)
                for(int r=firstRecord;r<firstRecord+5;r++)
                    if(imported.Albedo[r][frame]==null)return false;
        }
        return true;
    }

    private void ConfigureFemaleSpellswordBowVisual()
    {
        // Classic NPCs share HasRangedAttack2=false for both Spellsword
        // genders because the male archive 476 lacks records 25–29.
        // The female 475 stock archive actually contains a full bow set.
        // Enable the unused native animation ONLY on this remote player's
        // visual mobile instance. Do not edit EnemyBasics, SetupDemoEnemy,
        // entity careers, gameplay flags, mods or any network state.
        MobileUnit actual=ResolveVisibleMobile();
        if (!NetworkClient.active || Mirror.DfuDedicatedServerOptions.Requested ||
            horseMounted || IsLycanthropeVisualActive || downedVisualActive ||
            actual == null || !actual.IsSetup ||
            lastAppliedGender != 1 || actual.Summary.ImportedTextures.HasImportedTextures ||
            sprite is VanillaEnhancedMultiplayerMobileProxy || DaggerfallUnity.Instance == null)
            return;
        PlayerMultiplayer player = GetComponentInParent<PlayerMultiplayer>();
        if (player == null || player.isLocalPlayer)
            return;
        MobileEnemy visualEnemy = sprite.Enemy;
        if (PlayerSpriteDye.ArchiveFor(visualEnemy, lastAppliedGender) != 475 ||
            visualEnemy.HasRangedAttack2 ||
            !RemoteRangedFramesAvailable(25, visualEnemy.RangedAttackAnimFrames, true))
            return;

        // As with the existing mounted visual setup, SetEnemy receives a
        // copy of the visual definition, never the underlying game entity.
        visualEnemy.HasRangedAttack2 = true;
        sprite.SetEnemy(DaggerfallUnity.Instance, visualEnemy, MobileReactions.Passive,
            sprite.ClassicSpawnDistanceType);
    }

    private void PlayRemoteHumanRangedVisual(bool spell)
    {
        // Ordinary visible remote on-foot sprite only. A paperdoll, mounted
        // fallback, beast, corpse, hidden proxy or Dragon Rider replacement
        // must not acquire one of these humanoid one-shot animations.
        if (!CanPlayRemoteHumanHurt() || paperdollVisualActive)
            return;
        MobileUnit actual=ResolveVisibleMobile();
        Renderer renderer = actual!=null ? actual.GetComponent<Renderer>() : null;
        if (renderer == null || !renderer.enabled || renderer.forceRenderingOff ||
            !renderer.gameObject.activeInHierarchy)
            return;

        MobileEnemy visualEnemy = actual.Enemy;
        int archive = PlayerSpriteDye.ArchiveFor(visualEnemy, lastAppliedGender);
        MobileStates state;
        if (!TryGetRemoteHumanRangedState(archive, spell, out state))
            return;

        if (state == MobileStates.Spell)
        {
            if (!visualEnemy.HasSpellAnimation ||
                !RemoteRangedFramesAvailable(20, visualEnemy.SpellAnimFrames, false))
                return;
        }
        else
        {
            bool second = state == MobileStates.RangedAttack2;
            if (!(second ? visualEnemy.HasRangedAttack2 : visualEnemy.HasRangedAttack1) ||
                !RemoteRangedFramesAvailable(second ? 25 : 20, visualEnemy.RangedAttackAnimFrames, true))
                return;
        }

        // Match the existing attack event semantics. A fresh action can
        // replace a hurt pose; the existing pending-hurt logic still defers
        // new hits until the native one-shot has finished (or expires).
        // Leave the native freeze flag untouched, as the old bow path did.
        sprite.ChangeEnemyState(state);
    }

    private bool CanPlayRemoteHumanHurt()
    {
        // Only ordinary on-foot class sprites have verified humanoid hurt records.
        // Mounted/dragon visuals and the existing beast path are not changed here.
        if (!NetworkClient.active || Mirror.DfuDedicatedServerOptions.Requested ||
            !isActiveAndEnabled || !HasUsableProfile() || downedVisualActive ||
            horseMounted || lastMountedArchive > 0 || IsLycanthropeVisualActive || lastAppliedGender<0)
            return false;
        MobileUnit actual=ResolveVisibleMobile();
        return actual!=null && actual.isActiveAndEnabled && actual.IsSetup &&
            PlayerSpriteDye.IsSupportedArchive(PlayerSpriteDye.ArchiveFor(actual.Enemy,lastAppliedGender));
    }

    private void TryPlayPendingRemoteHurt()
    {
        if (pendingRemoteHurtUntil < 0f)
            return;

        if (Time.unscaledTime > pendingRemoteHurtUntil || !CanPlayRemoteHumanHurt())
        {
            pendingRemoteHurtUntil = -1f;
            return;
        }

        // Wait for the native attack/cast animation to complete of its own accord.
        // Repeated damage during Hurt itself must not extend or restart it.
        if (sprite.IsPlayingOneShot())
            return;

        pendingRemoteHurtUntil = -1f;
        StartRemoteHurt();
    }

    private void StartRemoteHurt()
    {
        if (!IsLycanthropeVisualActive && sprite is VanillaEnhancedMultiplayerMobileProxy)
        {
            MobileUnit actual=ResolveVisibleMobile();
            int[] counts=actual!=null ? actual.Summary.RecordFrames : null;
            if(counts==null||counts.Length<15)return;
            var imported=actual.Summary.ImportedTextures;
            for(int r=10;r<15;r++)
            {
                if(counts[r]<=0)return;
                if(imported.HasImportedTextures && (imported.Albedo==null || r>=imported.Albedo.Length ||
                    imported.Albedo[r]==null || imported.Albedo[r].Length==0 ||
                    imported.Albedo[r][0]==null))return;
            }
        }
        if (sprite.FreezeAnims)
            sprite.FreezeAnims = false;

        lycanthropeIdleFrozen = false;
        mountedIdleFrozen = false;
        sprite.ChangeEnemyState(MobileStates.Hurt);
    }

    public void playHurt()
    {
        // Called by the existing health SyncVar hook on nonfatal health loss.
        if (downedVisualActive || sprite == null)
            return;

        // Preserve the old werewolf/wereboar hurt behaviour exactly.
        if (IsLycanthropeVisualActive)
        {
            StartRemoteHurt();
            return;
        }

        if (!CanPlayRemoteHumanHurt())
            return;

        if (sprite.EnemyState == MobileStates.Hurt)
            return;

        // Do not interrupt an attack (or any other non-hurt one-shot).
        // If a fresh hit arrives, replace the pending reaction's expiry.
        if (sprite.IsPlayingOneShot())
        {
            pendingRemoteHurtUntil = Time.unscaledTime + RemoteHurtMaxAge;
            return;
        }

        pendingRemoteHurtUntil = -1f;
        StartRemoteHurt();
    }

    internal static MobileTypes GetCorrectType(string s)
    {
        switch (s){
            case "Spellsword":
                return MobileTypes.Spellsword;
            case "Warrior":
                return MobileTypes.Warrior;
            case "Battlemage":
                return MobileTypes.Battlemage;
            case "Sorcerer":
                return MobileTypes.Sorcerer;
            case "Bard":
                return MobileTypes.Bard;
            case "Mage":
                return MobileTypes.Mage;
            case "Healer":
                return MobileTypes.Healer;
            case "Nightblade":
                return MobileTypes.Nightblade;
            case "Burglar":
                return MobileTypes.Burglar;
            case "Acrobat":
                return MobileTypes.Acrobat;
            case "Rogue":
                return MobileTypes.Rogue;
            case "Assassin":
                return MobileTypes.Assassin;
            case "Archer":
                return MobileTypes.Archer;
            case "Ranger":
                return MobileTypes.Ranger;
            case "Monk":
                return MobileTypes.Monk;
            case "Barbarian":
                return MobileTypes.Barbarian;
            case "Knight":
                return MobileTypes.Knight;

        }
        return MobileTypes.Thief;
    }

}
