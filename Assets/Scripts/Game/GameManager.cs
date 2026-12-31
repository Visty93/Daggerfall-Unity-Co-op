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
using System;
using System.Collections;
using System.Reflection;
using System.Collections.Generic;
using System.Text;
using DaggerfallWorkshop.Game.UserInterface;
using DaggerfallWorkshop.Game.UserInterfaceWindows;
using DaggerfallWorkshop.Game.Serialization;
using DaggerfallWorkshop.Game.Utility;
using DaggerfallWorkshop.Game.Entity;
using DaggerfallWorkshop.Game.Items;
using DaggerfallWorkshop.Utility;
using DaggerfallWorkshop.Game.Questing;
using DaggerfallWorkshop.Game.Guilds;
using DaggerfallWorkshop.Game.MagicAndEffects;
using UnityEngine.Rendering.PostProcessing;

namespace DaggerfallWorkshop.Game
{
    /// <summary>
    /// GameManager singleton class.
    /// </summary>
    public class GameManager : MonoBehaviour
    {
        #region Fields

        /// <summary>
        /// Update every 1/16 of a second. An approximation of classic's update loop, which varies with framerate.
        /// </summary>
        public const float classicUpdateInterval = 0.0625f;

        public bool Verbose = false;
        bool isGamePaused = false;
        float savedTimeScale;
        float classicUpdateTimer = 0;                       // Timer for matching classic's update loop
        bool classicUpdate = false;                         // True when reached a classic update
        float initialQualitySettingsShadowDistance;
        //Texture2D pauseScreenshot;

        Dictionary<Func<bool>, string> preventRestConditions = new Dictionary<Func<bool>, string>();

        GameObject playerObject = null;
        Camera mainCamera = null;
        RetroRenderer retroRenderer = null;
        RetroPresentation retroPresenter = null;
        PlayerMouseLook playerMouseLook = null;
        PlayerHealth playerHealth = null;
        VitalsChangeDetector vitalsChangeDetector = null;
        StartGameBehaviour startGameBehaviour = null;
        PlayerEntity playerEntity = null;
        DaggerfallEntityBehaviour playerEntityBehaviour = null;
        EntityEffectBroker entityEffectBroker = null;
        EntityEffectManager playerEffectManager = null;
        PlayerDeath playerDeath = null;
        PlayerGPS playerGPS  = null;
        PlayerEnterExit playerEnterExit = null;
        WeatherManager weatherManager = null;
        DaggerfallSky skyRig = null;
        WeaponManager weaponManager = null;
        GameObject mainCameraObject = null;
        GameObject interiorParent = null;
        GameObject exteriorParent = null;
        GameObject dungeonParent = null;
        StreamingWorld streamingWorld = null;
        GameObject streamingTarget = null;
        SaveLoadManager saveLoadManager = null;
        PlayerMotor playerMotor = null;
        AcrobatMotor acrobatMotor = null;
        ClimbingMotor climbingMotor = null;
        PlayerSpeedChanger speedChanger = null;
        FrictionMotor frictionMotor = null;
        FloatingOrigin floatingOrigin = null;
        FPSWeapon[] playerWeapons = new FPSWeapon[2];
        FPSSpellCasting playerSpellCasting = null;
        PlayerActivate playerActivate = null;
        CharacterController playerController = null;
        SunlightManager sunlightManager = null;
        ItemHelper itemHelper = null;
        StateManager stateManager = null;
        Automap interiorAutomap = null;
        ExteriorAutomap exteriorAutomap = null;
        QuestMachine questMachine = null;
		TransportManager transportManager = null;
        TalkManager talkManager = null;
        GuildManager guildManager = null;
        QuestListsManager questListsManager = null;
        PostProcessVolume postProcessVolume = null;

        #endregion

        #region Properties

        public bool IsReady { get; private set; }

        public static bool IsGamePaused
        {
            get { return Instance.isGamePaused; }
        }

        public static bool ClassicUpdate
        {
            get { return Instance.classicUpdate; }
        }

        public bool DisableAI { get; set; }

        public StateManager StateManager
        {
            get { return (stateManager != null) ? stateManager : stateManager = new StateManager(StateManager.StateTypes.None); }
            set { stateManager = value; }
        }

        public Camera MainCamera
        {
            get { return (mainCamera) ? mainCamera : mainCamera = GetComponentFromObject<Camera>(MainCameraObject, "MainCamera"); }
            set { mainCamera = value;}
        }

        public RetroRenderer RetroRenderer
        {
            get { return (retroRenderer) ? retroRenderer : retroRenderer = GetMonoBehaviour<RetroRenderer>(false); }
            set { retroRenderer = value; }
        }

        public RetroPresentation RetroPresenter
        {
            get { return (retroPresenter) ? retroPresenter : retroPresenter = GetMonoBehaviour<RetroPresentation>(false); }
            set { retroPresenter = value; }
        }

        public GameObject PlayerObject
        {
            get { return (playerObject) ? playerObject : playerObject = GetGameObjectWithTag("Player"); }
            set { playerObject = value; }
        }

        public PlayerMouseLook PlayerMouseLook
        {
            get { return (playerMouseLook) ? playerMouseLook : playerMouseLook = GetComponentFromObject<PlayerMouseLook>(MainCameraObject, "MainCamera"); }
            set { playerMouseLook = value; }
        }

        public PlayerHealth PlayerHealth
        {
            get { return (playerHealth) ? playerHealth : playerHealth = GetComponentFromObject<PlayerHealth>(PlayerObject, "Player"); }
            set { playerHealth = value; }
        }

        public VitalsChangeDetector VitalsChangeDetector
        {
            get { return (vitalsChangeDetector) ? vitalsChangeDetector : vitalsChangeDetector = GetComponentFromObject<VitalsChangeDetector>(PlayerObject, "Player"); }
            set { vitalsChangeDetector = value; }
        }

        public StartGameBehaviour StartGameBehaviour
        {
            get { return (startGameBehaviour) ? startGameBehaviour : startGameBehaviour = GetMonoBehaviour<StartGameBehaviour>(); }
            set { startGameBehaviour = value; }
        }

        public PlayerEntity PlayerEntity
        {
            get { return (playerEntity != null) ? playerEntity : playerEntity = PlayerEntityBehaviour.Entity as PlayerEntity; }
            set { playerEntity = value; }
        }

        public DaggerfallEntityBehaviour PlayerEntityBehaviour
        {
            get { return (playerEntityBehaviour != null) ? playerEntityBehaviour : playerEntityBehaviour = GetComponentFromObject<DaggerfallEntityBehaviour>(PlayerObject); }
            set { playerEntityBehaviour = value; }
        }

        public EntityEffectManager PlayerEffectManager
        {
            get { return (playerEffectManager != null) ? playerEffectManager : playerEffectManager = GetComponentFromObject<EntityEffectManager>(PlayerObject); }
            set { playerEffectManager = value; }
        }

        public EntityEffectBroker EntityEffectBroker
        {
            get { return (entityEffectBroker != null) ? entityEffectBroker : entityEffectBroker = GetMonoBehaviour<EntityEffectBroker>(); }
            set { entityEffectBroker = value; }
        }

        public PlayerDeath PlayerDeath
        {
            get { return (playerDeath) ? playerDeath : playerDeath = GetComponentFromObject<PlayerDeath>(PlayerObject); }
            set { playerDeath = value; }
        }

        public PlayerGPS PlayerGPS
        {
            get { return (playerGPS) ? playerGPS : playerGPS = GetComponentFromObject<PlayerGPS>(PlayerObject);}
            set { playerGPS = value; }
        }

        public PlayerEnterExit PlayerEnterExit
        {
            get { return (playerEnterExit) ? playerEnterExit: playerEnterExit = GetComponentFromObject<PlayerEnterExit>(PlayerObject); }
            set { playerEnterExit = value; }
        }

        public WeatherManager WeatherManager
        {
            get { return (weatherManager) ? weatherManager : weatherManager = GetMonoBehaviour<WeatherManager>(); }
            set { weatherManager = value; }
        }

        public DaggerfallSky SkyRig
        {
            get { return (skyRig) ? skyRig : skyRig = GetMonoBehaviour<DaggerfallSky>(); }
            set { skyRig = value; }
        }

        public WeaponManager WeaponManager
        {
            get { return (weaponManager) ? weaponManager : weaponManager = GetComponentFromObject<WeaponManager>(PlayerObject); }
            set { weaponManager = value; }
        }

        public GameObject MainCameraObject 
        {
            get { return (mainCameraObject) ? mainCameraObject : mainCameraObject = GetGameObjectWithTag("MainCamera") ; }
            set { mainCameraObject = value; }
        }

        public GameObject InteriorParent
        {
            get { return (interiorParent) ? interiorParent : interiorParent = GetGameObjectWithName("Interior"); }
            set { interiorParent = value; }
        }
        public GameObject ExteriorParent
        {
            get { return (exteriorParent) ? exteriorParent : exteriorParent = GetGameObjectWithName("Exterior"); }
            set { exteriorParent = value; }
        }

        public GameObject DungeonParent
        {
            get { return (dungeonParent) ? dungeonParent : dungeonParent = GetGameObjectWithName("Dungeon"); }
            set { dungeonParent = value; }
        }

        public StreamingWorld StreamingWorld
        {
            get { return (streamingWorld) ? streamingWorld : streamingWorld = GetMonoBehaviour<StreamingWorld>(); }
            set { streamingWorld = value; }
        }

        public GameObject StreamingTarget
        {
            get { return (streamingTarget) ? streamingTarget : streamingTarget = GetGameObjectWithName("StreamingTarget"); }
            set { streamingTarget = value; }
        }

        public SaveLoadManager SaveLoadManager
        {
            get { return (saveLoadManager) ? saveLoadManager : saveLoadManager = GetMonoBehaviour<SaveLoadManager>(); }
            set { saveLoadManager = value; }
        }
        
        public PlayerSpeedChanger SpeedChanger
        {
            get { return (speedChanger) ? speedChanger : speedChanger = GetComponentFromObject<PlayerSpeedChanger>(PlayerObject); }
                set { speedChanger = value; }
        }

        public PlayerMotor PlayerMotor
        {
            get { return (playerMotor) ? playerMotor : playerMotor = GetComponentFromObject<PlayerMotor>(PlayerObject); }
            set { playerMotor = value; }
        }

        public AcrobatMotor AcrobatMotor
        {
            get { return (acrobatMotor) ? acrobatMotor : acrobatMotor = GetComponentFromObject<AcrobatMotor>(PlayerObject); }
            set { acrobatMotor = value; }
        }

        public ClimbingMotor ClimbingMotor
        {
            get { return (climbingMotor) ? climbingMotor : climbingMotor = GetComponentFromObject<ClimbingMotor>(PlayerObject); }
            set { climbingMotor = value; }
        }

        public FrictionMotor FrictionMotor
        {
            get { return (frictionMotor) ? frictionMotor : frictionMotor = GetComponentFromObject<FrictionMotor>(PlayerObject); }
            set { frictionMotor = value; }
        }

        public FloatingOrigin FloatingOrigin
        {
            get { return (floatingOrigin) ? floatingOrigin :  floatingOrigin = GetMonoBehaviour<FloatingOrigin>(); }
            set { floatingOrigin = value; }
        }

        //public FPSWeapon LeftHandWeapon
        //{
        //    get { return (playerWeapons[0]) ? playerWeapons[0] : playerWeapons[0] = GetComponentFromObject<FPSWeapon>(GetGameObjectWithName("Left Hand Weapon") ); }
        //    set { playerWeapons[0] = value; }
        //}

        public FPSWeapon RightHandWeapon
        {
            get { return (playerWeapons[1]) ? playerWeapons[1] : playerWeapons[1] = GetComponentFromObject<FPSWeapon>(GetGameObjectWithName("Right Hand Weapon")); }
            set { playerWeapons[1] = value; }
        }

        public FPSSpellCasting PlayerSpellCasting
        {
            get { return (playerSpellCasting) ? playerSpellCasting : playerSpellCasting = GetComponentFromObject<FPSSpellCasting>(PlayerObject); }
            set { playerSpellCasting = value; }
        }

        public PlayerActivate PlayerActivate
        {
            get { return (playerActivate) ? playerActivate : playerActivate = GetComponentFromObject<PlayerActivate>(PlayerObject); }
            set { playerActivate = value; }
        }

        public CharacterController PlayerController
        {
            get { return (playerController) ? playerController : playerController = GetComponentFromObject<CharacterController>(PlayerObject); }
            set { playerController = value; }
        }

        public SunlightManager SunlightManager
        {
            get { return (sunlightManager) ? sunlightManager : sunlightManager = GetComponentFromObject<SunlightManager>(GetGameObjectWithName("SunLight")); }
            set { sunlightManager = value; }
        }

        public ItemHelper ItemHelper
        {
            get { return (itemHelper != null) ? itemHelper : itemHelper = new ItemHelper(); }
            set { itemHelper = value; }
        }

        public Automap InteriorAutomap
        {
            get { return (interiorAutomap != null) ? interiorAutomap : interiorAutomap = GetComponentFromObject<Automap>(GetGameObjectWithName("InteriorAutomap")); }
            set { interiorAutomap = value; }
        }

        public ExteriorAutomap ExteriorAutomap
        {
            get { return (exteriorAutomap != null) ? exteriorAutomap : exteriorAutomap = GetComponentFromObject<ExteriorAutomap>(GetGameObjectWithName("ExteriorAutomap")); }
            set { exteriorAutomap = value; }
        }

        public QuestMachine QuestMachine
        {
            get { return (questMachine) ? questMachine : questMachine = GetMonoBehaviour<QuestMachine>(); }
            set { questMachine = value; }
        }

        public TransportManager TransportManager
        {
            get { return (transportManager) ? transportManager : transportManager = GetComponentFromObject<TransportManager>(PlayerObject); }
            set { transportManager = value; }
        }

        public TalkManager TalkManager
        {
            get { return (talkManager) ? talkManager : talkManager = GetComponentFromObject<TalkManager>(GetGameObjectWithName("TalkManager")); }
            set { talkManager = value; }
        }

        public GuildManager GuildManager
        {
            get { return (guildManager != null) ? guildManager : guildManager = new GuildManager(); }
            set { guildManager = value; }
        }

        public QuestListsManager QuestListsManager
        {
            get { return (questListsManager != null) ? questListsManager : questListsManager = new QuestListsManager(); }
            set { questListsManager = value; }
        }

        public PostProcessVolume PostProcessVolume
        {
            get { return (postProcessVolume) ? postProcessVolume : postProcessVolume = GetMonoBehaviour<PostProcessVolume>(); }
            set { postProcessVolume = value; }
        }

        public bool IsPlayerOnHUD
        {
            get { return IsHUDTopWindow(); }
        }

        public bool IsPlayerInside 
        {
            get { return PlayerEnterExit.IsPlayerInside;}
        }

        public bool IsPlayerInsideDungeon
        {
            get { return PlayerEnterExit.IsPlayerInsideDungeon; }
        }

        public bool IsPlayerInsideBuilding
        {
            get { return PlayerEnterExit.IsPlayerInsideBuilding; }
        }

        public bool IsPlayerInsideCastle
        {
            get { return PlayerEnterExit.IsPlayerInsideDungeonCastle; }
        }

        #endregion

        #region Singleton

        static GameManager instance = null;

        /// <summary>
        /// Gets or instantiate singleton.
        /// </summary>
        public static GameManager Instance
        {
            get
            {
                if (instance == null)
                {
                    if (!FindSingleton(out instance))
                    {
                        GameObject go = new GameObject();
                        go.name = "GameManager";
                        instance = go.AddComponent<GameManager>();
                    }
                }
                return instance;
            }
        }

        /// <summary>
        /// Checks if singleton instance is available without causing side effects.
        /// </summary>
        public static bool HasInstance
        {
            get
            {
                return (instance != null);
            }
        }

        #endregion

        #region Unity

        void Awake()
        {
            if (!SetupSingleton())
            {
                Destroy(this);
                return;
            }
        }

        void Start()
        {
            // Try to set all properties at startup
            //GetProperties();

            // Cache initial QualitySettings shadow distance
            initialQualitySettingsShadowDistance = QualitySettings.shadowDistance;

            if (Mirror.DfuDedicatedServerOptions.Requested)
            {
                // No local terrain/player simulation while the dedicated bootstrap
                // finishes initializing the game scene.
                if (StreamingWorld != null) StreamingWorld.enabled = false;
                if (PlayerEntity != null) PlayerEntity.Quiesce = true;
                PauseGame(false);
            }
            else
                PauseGame(true);

            // Log welcome message
            Debug.Log("Welcome to Daggerfall Unity " + VersionInfo.DaggerfallUnityVersion);
        }

        void FixedUpdate()
        {
            if (!IsPlayingGame())
            {
                classicUpdate = false;
                return;
            }

            // Update timer that approximates the timing of original Daggerfall's game update loop
            classicUpdateTimer += Time.deltaTime;
            if (classicUpdateTimer >= classicUpdateInterval)
            {
                classicUpdateTimer = 0;
                classicUpdate = true;
            }
            else
                classicUpdate = false;
        }

        void Update()
        {
            if (Mirror.DfuDedicatedServerOptions.Requested)
                return; // Dedicated servers never process local player input.
            // Don't process game manager input messages when game not running
            if (!IsPlayingGame())
                return;

            // Post message to open options dialog on escape during gameplay
            if (InputManager.Instance.ActionComplete(InputManager.Actions.Escape))
            {
                DaggerfallUI.PostMessage(DaggerfallUIMessages.dfuiOpenPauseOptionsDialog);
            }

            // Handle in-game windows
            if (InputManager.Instance.ActionComplete(InputManager.Actions.CharacterSheet))
            {
                DaggerfallUI.PostMessage(DaggerfallUIMessages.dfuiOpenCharacterSheetWindow);
            }
            else if (InputManager.Instance.ActionComplete(InputManager.Actions.Inventory))
            {
                DaggerfallUI.PostMessage(DaggerfallUIMessages.dfuiOpenInventoryWindow);
            }
            else if (InputManager.Instance.ActionComplete(InputManager.Actions.TravelMap))
            {
                DaggerfallUI.PostMessage(DaggerfallUIMessages.dfuiOpenTravelMapWindow);
            }
            else if (InputManager.Instance.ActionComplete(InputManager.Actions.Rest))
            {
                DaggerfallUI.PostMessage(DaggerfallUIMessages.dfuiOpenRestWindow);
            }
            else if (InputManager.Instance.ActionComplete(InputManager.Actions.Transport))
            {
	            DaggerfallUI.PostMessage(DaggerfallUIMessages.dfuiOpenTransportWindow);
            }
            else if (InputManager.Instance.ActionComplete(InputManager.Actions.LogBook))
            {
                DaggerfallUI.PostMessage(DaggerfallUIMessages.dfuiOpenQuestJournalWindow);
            }
            else if (InputManager.Instance.ActionComplete(InputManager.Actions.NoteBook))
            {
                DaggerfallUI.PostMessage(DaggerfallUIMessages.dfuiOpenNotebookWindow);
            }
            else if (InputManager.Instance.ActionComplete(InputManager.Actions.CastSpell))
            {
                DaggerfallUI.PostMessage(DaggerfallUIMessages.dfuiOpenSpellBookWindow);
            }
            else if (InputManager.Instance.ActionComplete(InputManager.Actions.UseMagicItem))
            {
                DaggerfallUI.PostMessage(DaggerfallUIMessages.dfuiOpenUseMagicItemWindow);
            }

            if (InputManager.Instance.ActionComplete(InputManager.Actions.Status))
            {
                DaggerfallUI.PostMessage(DaggerfallUIMessages.dfuiStatusInfo);
            }

            if (InputManager.Instance.ActionComplete(InputManager.Actions.AutoMap))
            {
                DaggerfallUI.PostMessage(DaggerfallUIMessages.dfuiOpenAutomap);
            }

            // Handle quick save and load
            if (InputManager.Instance.ActionStarted(InputManager.Actions.QuickSave))
            {
                if (SaveLoadManager.IsSavingPrevented)
                    DaggerfallUI.MessageBox(TextManager.Instance.GetLocalizedText("cannotSaveNow"));
                else
                    SaveLoadManager.Instance.QuickSave();
            }
            else if (InputManager.Instance.ActionStarted(InputManager.Actions.QuickLoad))
            {
                if (SaveLoadManager.Instance.HasQuickSave(GameManager.Instance.PlayerEntity.Name))
                {
                    GameManager.Instance.SaveLoadManager.PromptQuickLoadGame(GameManager.Instance.PlayerEntity.Name, () =>
                    {
                        SaveLoadManager.Instance.QuickLoad();
                    });
                }
            }
        }

        #endregion

        #region Public Methods

        bool hudDisabledByPause = false;

        /// <summary>
        /// Pauses or unpauses running game. Time scale is set to zero and, optionally, HUD is disabled when game is paused.
        /// </summary>
        /// <param name="pause">True to pause or false to unpause.</param>
        /// <param name="hideHUD">HUD is disabled on screen if true. Ignored when unpausing.</param>
        public void PauseGame(bool pause, bool hideHUD = false)
        {
            if (Mirror.DfuDedicatedServerOptions.Requested)
            {
                // Menu/UI events must not stop physics, coroutines or cleanup.
                isGamePaused = false;
                Time.timeScale = 1f;
                return;
            }
            DaggerfallUI.Instance.ShowVersionText = false;

            if (pause && !isGamePaused)
            {
                savedTimeScale = Time.timeScale;
                Time.timeScale = 0;
                InputManager.Instance.IsPaused = true;
                isGamePaused = true;

                if (hideHUD && DaggerfallUI.Instance.DaggerfallHUD != null)
                {
                    DaggerfallUI.Instance.DaggerfallHUD.Enabled = false;
                    hudDisabledByPause = true;
                }
            }
            else if (!pause && isGamePaused)
            {
                Time.timeScale = savedTimeScale;
                InputManager.Instance.IsPaused = false;
                isGamePaused = false;

                if (hudDisabledByPause && DaggerfallUI.Instance.DaggerfallHUD != null)
                {
                    DaggerfallUI.Instance.DaggerfallHUD.Enabled = true;
                    hudDisabledByPause = false;
                }

                // IME composition will break game input if still enabled once UI exits or game unpaused
                // All windows that use IME restore composition state OnPop, but this tries to soft recover from
                // cases where UI might have crashed or window failed to restore IME state on close
                if (Input.imeCompositionMode == IMECompositionMode.On)
                    Input.imeCompositionMode = IMECompositionMode.Auto;
            }
        }

        /// <summary>
        /// Iterates through conditions if rest is should be prevented
        /// </summary>
        /// <returns>Non-null message string if prevented, null otherwise</returns>
        public string GetPreventedRestMessage()
        {
            if (preventRestConditions != null && preventRestConditions.Count > 0)
            {
                foreach (var kv in preventRestConditions)
                {
                    if (kv.Key())
                        return kv.Value;
                }
            }

            return null;
        }

        /// <summary>
        /// Registers a boolean method that prevents the player from starting or continuing to rest
        /// </summary>
        /// <param name="handler">The delegate returning a boolean whether the player can rest.</param>
        /// <param name="message">The message to be displayed.</param>
        public void RegisterPreventRestCondition(Func<bool> handler, string message)
        {
            // If the message is null, it is assumed by the game that there was no prevention, so we must set it to be the empty string instead
            if (message == null)
                message = "";
            preventRestConditions[handler] = message;
        }

        /// <summary>
        /// Unregisters a boolean method from being used to prevent the player from resting
        /// </summary>
        /// <param name="handler">The delegate returning a boolean whether the player can rest.</param>
        public void UnregisterPreventRestCondition(Func<bool> handler)
        {
            preventRestConditions.Remove(handler);
        }

        /// <summary>
        /// Determines if enemies are nearby. Uses include whether player is able to rest or not.
        /// Based on distance to nearest monster, and if monster can actually sense player.
        /// </summary>
        /// <param name="resting">Is player initiating or continuing rest?</param>
        /// <param name="includingPacified">Include pacified enemies in this test?</param>
        /// <returns>True if enemies are nearby.</returns>
        public bool AreEnemiesNearby(bool resting = false, bool includingPacified = false)
        {
            return CheckEnemiesNearby(resting, includingPacified, null);
        }

        // Only explicit travel/rest checks request diagnostics. Ordinary callers
        // (including per-frame NPC/player updates) retain the original silent API.
        public bool AreEnemiesNearbyWithDiagnostics(string context, bool resting = false, bool includingPacified = false)
        {
            return CheckEnemiesNearby(resting, includingPacified, context);
        }

        private bool CheckEnemiesNearby(bool resting, bool includingPacified, string diagnosticContext)
        {
            const float spawnDistance = 1024 * MeshReader.GlobalScale;
            const float restingDistance = 12f;

            bool networkActive = Mirror.NetworkServer.active || Mirror.NetworkClient.active;
            bool areEnemiesNearby = false;
            bool logBlockers = networkActive && !string.IsNullOrEmpty(diagnosticContext);
            foreach (DaggerfallEntityBehaviour entityBehaviour in ActiveGameObjectDatabase.GetActiveEnemyBehaviours())
            {
                if (entityBehaviour.EntityType == EntityTypes.EnemyMonster || entityBehaviour.EntityType == EntityTypes.EnemyClass)
                {
                    EnemySenses enemySenses = entityBehaviour.GetComponent<EnemySenses>();
                    if (enemySenses)
                    {
                        // Check if enemy can actively target the local player. In multiplayer, enemies
                        // target PlayerMultiplayer objects rather than GameManager.PlayerEntityBehaviour.
                        bool enemyCanSeePlayer = EnemyCanSeeLocalPlayer(enemySenses);
                        bool cachedLocalSight = enemyCanSeePlayer;
                        double distanceSquared = 0;
                        float sightRange = 0;

                        if (networkActive)
                        {
                            EnemyEntity nearbyEnemy = entityBehaviour.Entity as EnemyEntity;
                            if (nearbyEnemy == null || nearbyEnemy.CurrentHealth <= 0)
                                continue;
                            if (!includingPacified && nearbyEnemy.MobileEnemy.ID == (int)MobileTypes.Knight_CityWatch &&
                                GuardHostility.BlocksPlayer(entityBehaviour.GetComponent<SetupDemoEnemy>(), PlayerMultiplayer.GetLocalPlayer()))
                                continue;

                            if (!TryGetMultiplayerEnemyDistanceSquared(entityBehaviour, out distanceSquared))
                                continue;

                            // TargetInSight can survive a suspended senses update or authority change.
                            // Do not let a cached sight flag bypass the actual local sight range.
                            // Use the same mobile data as EnemySenses, including modded sight modifiers.
                            DaggerfallEnemy daggerfallEnemy = entityBehaviour.GetComponent<DaggerfallEnemy>();
                            var mobile = daggerfallEnemy != null ? daggerfallEnemy.MobileUnit : null;
                            float sightModifier = mobile != null ? mobile.Enemy.SightModifier : nearbyEnemy.MobileEnemy.SightModifier;
                            sightRange = Mathf.Max(0f, enemySenses.SightRadius + sightModifier);
                            if (enemyCanSeePlayer && distanceSquared > (double)sightRange * sightRange)
                                enemyCanSeePlayer = false;

                            float localLimit = resting ? restingDistance : spawnDistance;
                            if (!enemyCanSeePlayer && distanceSquared > (double)localLimit * localLimit)
                                continue;
                        }
                        else if (resting && !enemyCanSeePlayer && Vector3.Distance(entityBehaviour.transform.position, PlayerController.transform.position) > restingDistance)
                            continue;

                        // Can enemy see player or is close enough they would be spawned in classic?
                        if (enemyCanSeePlayer || enemySenses.WouldBeSpawnedInClassic)
                        {
                            // Is it hostile or pacified?
                            EnemyMotor enemyMotor = entityBehaviour.GetComponent<EnemyMotor>();
                            EnemyEntity enemyEntity = entityBehaviour.Entity as EnemyEntity;
                            if (networkActive && !includingPacified && enemyMotor == null)
                                continue;
                            if (includingPacified || (enemyMotor.IsHostile && enemyEntity.MobileEnemy.Team != MobileTeams.PlayerAlly))
                            {
                                areEnemiesNearby = true;
                                if (logBlockers)
                                    LogNearbyEnemyBlocker(diagnosticContext, entityBehaviour, enemyEntity, enemySenses,
                                        enemyMotor, cachedLocalSight, enemyCanSeePlayer, distanceSquared,
                                        sightRange, resting ? restingDistance : spawnDistance);
                                break;
                            }
                        }
                    }
                }
            }

            // Also check for enemy spawners that might emit an enemy
            foreach (FoeSpawner spawner in ActiveGameObjectDatabase.GetActiveFoeSpawners())
            {
                // Is a spawner inside min distance?
                float spawnerDistance = Vector3.Distance(spawner.transform.position, PlayerController.transform.position);
                if (spawnerDistance < spawnDistance)
                {
                    areEnemiesNearby = true;
                    if (logBlockers)
                        LogNearbySpawnerBlocker(diagnosticContext, spawner, spawnerDistance, spawnDistance);
                    break;
                }
            }

            return areEnemiesNearby;
        }

        // Diagnostics never modify targeting, authority, effects or the result of the check.
        private string NearbyBlockerLogPrefix(string context)
        {
            PlayerGPS gps = PlayerGPS;
            string world = gps != null ? $"({gps.WorldX},{gps.WorldZ})" : "unknown";
            string location = PlayerEnterExit.IsPlayerInsideDungeon ? "dungeon" :
                PlayerEnterExit.IsPlayerInsideBuilding ? "building" : "exterior";
            string peer = Mirror.NetworkServer.active ? (Mirror.NetworkClient.active ? "host" : "server") : "client";
            return $"[NearbyBlocker] {context} blocked peer={peer} playerUnity={PlayerController.transform.position} playerDF={world} playerContext={location}";
        }

        private void LogNearbyEnemyBlocker(string context, DaggerfallEntityBehaviour behaviour,
            EnemyEntity entity, EnemySenses senses, EnemyMotor motor, bool cachedLocalSight,
            bool validLocalSight, double distanceSquared, float sightRange, float proximityLimit)
        {
            try
            {
                var identity = behaviour.GetComponent<Mirror.NetworkIdentity>();
                var authority = behaviour.GetComponent<global::DynamicEnemyAuthority>();
                var world = behaviour.GetComponent<global::EnemyWorldPosition>();
                var effects = behaviour.GetComponent<EntityEffectManager>();
                string reason = validLocalSight ? "local target in sight and within sight range" : "WouldBeSpawnedInClassic and within proximity range";
                string target = senses.Target != null ? senses.Target.name : "none";
                string network = identity != null ? $"netId={identity.netId} localAuthority={identity.hasAuthority}" : "netId=none localAuthority=n/a";
                if (Mirror.NetworkServer.active && identity != null)
                    network += identity.connectionToClient != null ? $" ownerConnection={identity.connectionToClient.connectionId}" : " owner=server";
                string lifecycle = authority != null ? $"deactivated={authority.IsAuthorityDeactivatedForRetention} presentationSuspended={authority.IsLocalPresentationSuspended} dormant={authority.IsObserverRuntimeDormant} retentionDF={authority.HorizontalRetentionDistanceDF}" : "authorityComponent=none";
                string location = world != null ? $"enemyDF=({world.worldX},{world.worldZ}) worldInitialized={world.initialized} locationState={world.PresentationLocationState} interior={world.isInteriorSpawn} dungeon={world.isDungeonSpawn} dungeonId='{world.PresentationDungeonInstanceId}' building={world.PresentationBuildingKey} region='{world.PresentationRegionName}' location='{world.PresentationLocationName}'" : "enemyDF=unavailable";
                string effectState = effects != null ? effects.NetworkObserverDiagnosticState : "effectManager=none";
                Debug.Log($"{NearbyBlockerLogPrefix(context)} reason='{reason}' enemy='{behaviour.name}' mobile={(MobileTypes)entity.MobileEnemy.ID} health={entity.CurrentHealth} {network} " +
                    $"unityDistance={Vector3.Distance(behaviour.transform.position, PlayerController.transform.position):F2}m checkedDistance={Math.Sqrt(distanceSquared):F2}m sightRange={sightRange:F2}m proximityLimit={proximityLimit:F2}m enemyUnity={behaviour.transform.position} " +
                    $"target='{target}' targetNetId={senses.targetNetId} TargetInSight={senses.TargetInSight} cachedLocalSight={cachedLocalSight} validLocalSight={validLocalSight} DetectedTarget={senses.DetectedTarget} WouldBeSpawnedInClassic={senses.WouldBeSpawnedInClassic} sensesEnabled={senses.enabled} entityEnabled={behaviour.enabled} hostile={(motor != null && motor.IsHostile)} team={entity.MobileEnemy.Team} " +
                    $"{lifecycle} {location} {effectState}");
            }
            catch (Exception ex)
            {
                // A failed diagnostic must never change gameplay or unblock travel.
                Debug.Log($"[NearbyBlocker] {context} blocked by enemy; diagnostic failed: {ex.Message}");
            }
        }

        private void LogNearbySpawnerBlocker(string context, FoeSpawner spawner, float distance, float limit)
        {
            try
            {
                var identity = spawner.GetComponent<Mirror.NetworkIdentity>();
                string network = identity != null ? identity.netId.ToString() : "none";
                Debug.Log($"{NearbyBlockerLogPrefix(context)} reason='FoeSpawner within spawn distance' spawner='{spawner.name}' instanceId={spawner.GetInstanceID()} netId={network} " +
                    $"unityDistance={distance:F2}m limit={limit:F2}m spawnerUnity={spawner.transform.position} foeType={spawner.FoeType} lastFoeType={spawner.lastFoeType} spawnCount={spawner.SpawnCount} allied={spawner.AlliedToPlayer} parent='{(spawner.transform.parent != null ? spawner.transform.parent.name : "none")}'");
            }
            catch (Exception ex)
            {
                Debug.Log($"[NearbyBlocker] {context} blocked by FoeSpawner; diagnostic failed: {ex.Message}");
            }
        }

        // Returns false only for an enemy known to belong to a different location.
        // Missing spawn metadata falls back to local Unity distance rather than
        // making a newly spawned or local/mod enemy invisible to this check.
        private bool TryGetMultiplayerEnemyDistanceSquared(DaggerfallEntityBehaviour enemy, out double distanceSquared)
        {
            Vector3 delta = enemy.transform.position - PlayerController.transform.position;
            distanceSquared = delta.sqrMagnitude;
            PlayerEnterExit enterExit = PlayerEnterExit;
            if (enterExit == null)
                return true;

            global::EnemyWorldPosition world = enemy.GetComponent<global::EnemyWorldPosition>();
            if (world != null && world.HasBuildingIdentity) return world.MatchesLocalContext();
            // A real dungeon parent can identify imported enemies even before the
            // server has stamped their presentation ID.
            DaggerfallDungeon enemyDungeon = enemy.GetComponentInParent<DaggerfallDungeon>();
            string dungeonId = world != null ? world.PresentationDungeonInstanceId : string.Empty;
            bool dungeonEnemy = enemyDungeon != null || !string.IsNullOrEmpty(dungeonId) ||
                (world != null && (world.isDungeonSpawn ||
                    world.PresentationLocationState == global::PositionMultiplayer.PartyLocationState.DungeonInterior));
            if (!dungeonEnemy && world != null)
            {
                SetupDemoEnemy setup = enemy.GetComponent<SetupDemoEnemy>();
                dungeonEnemy = setup != null && setup.isDungeonEnemy;
            }
            if (dungeonEnemy)
            {
                if (!enterExit.IsPlayerInsideDungeon)
                    return false;
                DaggerfallDungeon localDungeon = enterExit.Dungeon;
                if (localDungeon != null)
                {
                    if (enemyDungeon != null && enemyDungeon != localDungeon)
                    {
                        if (string.IsNullOrEmpty(enemyDungeon.DungeonInstanceId) ||
                            string.IsNullOrEmpty(localDungeon.DungeonInstanceId) ||
                            enemyDungeon.DungeonInstanceId != localDungeon.DungeonInstanceId)
                            return false;
                    }
                    if (!string.IsNullOrEmpty(dungeonId) &&
                        !string.IsNullOrEmpty(localDungeon.DungeonInstanceId) &&
                        dungeonId != localDungeon.DungeonInstanceId)
                        return false;
                }
                return true;
            }

            DaggerfallInterior enemyInterior = enemy.GetComponentInParent<DaggerfallInterior>();
            bool interiorEnemy = enemyInterior != null || (world != null && (world.isInteriorSpawn ||
                world.PresentationLocationState == global::PositionMultiplayer.PartyLocationState.BuildingInterior));
            if (interiorEnemy)
            {
                if (!enterExit.IsPlayerInsideBuilding)
                    return false;
                // A live interior parent is stronger evidence than requester metadata.
                if (enemyInterior != null && enterExit.Interior != null)
                    return enemyInterior == enterExit.Interior;

                if (world != null && world.PresentationBuildingKey != 0)
                {
                    int localKey = enterExit.BuildingDiscoveryData.buildingKey;
                    if (localKey == 0 && enterExit.Interior != null)
                        localKey = enterExit.Interior.EntryDoor.buildingKey;
                    if (localKey != 0 && localKey != world.PresentationBuildingKey)
                        return false;

                    PlayerGPS gps = PlayerGPS;
                    if (gps != null && gps.HasCurrentLocation)
                    {
                        if (KnownDifferentEnemyLocationName(world.PresentationRegionName,
                            gps.CurrentRegionName, gps.CurrentLocalizedRegionName) ||
                            KnownDifferentEnemyLocationName(world.PresentationLocationName,
                            gps.CurrentLocation.Name, gps.CurrentLocalizedLocationName))
                            return false;
                    }
                }
                return true;
            }

            // initialized is NOT a SyncVar. Clients use the received nonzero X/Z
            // pair; the server can also recognize its explicitly initialized state.
            bool hasWorldCoordinates = world != null && (world.initialized ||
                (world.isClient && !world.isServer && (world.worldX != 0 || world.worldZ != 0)));
            if (!hasWorldCoordinates)
                return true;
            if (enterExit.IsPlayerInside)
                return false;

            PlayerGPS localGPS = PlayerGPS;
            if (localGPS != null)
            {
                // Match EnemyInterestManagement's DF-to-Unity conversion, but
                // retain the actual vertical separation for the proximity test.
                double dx = ((double)world.worldX - localGPS.WorldX) / 40.0;
                double dz = ((double)world.worldZ - localGPS.WorldZ) / 40.0;
                double dy = delta.y;
                distanceSquared = dx * dx + dy * dy + dz * dz;
            }
            return true;
        }

        private static bool KnownDifferentEnemyLocationName(string remote, string original, string localized)
        {
            if (string.IsNullOrEmpty(remote) || (string.IsNullOrEmpty(original) && string.IsNullOrEmpty(localized)))
                return false;
            // PositionMultiplayer publishes trimmed names (up to 96 characters).
            return !EnemyLocationNameMatches(remote, original) && !EnemyLocationNameMatches(remote, localized);
        }

        private static bool EnemyLocationNameMatches(string remote, string local)
        {
            if (string.IsNullOrEmpty(local)) return false;
            local = local.Trim();
            if (local.Length > 96) local = local.Substring(0, 96);
            return string.Equals(remote, local, StringComparison.OrdinalIgnoreCase);
        }

        private bool EnemyCanSeeLocalPlayer(EnemySenses enemySenses)
        {
            if (enemySenses == null || enemySenses.Target == null || !enemySenses.TargetInSight)
                return false;

            // Singleplayer/default local player object.
            if (enemySenses.Target == Instance.PlayerEntityBehaviour)
                return true;

            // Multiplayer local player object. The host can have netId 0 in this project,
            // so rely on isLocalPlayer rather than targetNetId != 0 style checks.
            PlayerMultiplayer targetMultiplayer = enemySenses.Target.GetComponent<PlayerMultiplayer>();
            return targetMultiplayer != null && targetMultiplayer.isLocalPlayer;
        }

        /// <summary>
        /// Gets how many enemies of a given type exist.
        /// </summary>
        /// <param name="type">Enemy type to search for.</param>
        /// <param name="stopLookingIfFound">Return as soon as an enemy of given type is found.</param>
        /// <returns>Number of this enemy type.</returns>
        public int HowManyEnemiesOfType(MobileTypes type, bool stopLookingIfFound = false, bool includingPacified = false)
        {
            int numberOfEnemies = 0;
            foreach (DaggerfallEntityBehaviour entityBehaviour in ActiveGameObjectDatabase.GetActiveEnemyBehaviours())
            { 
                if (entityBehaviour.EntityType == EntityTypes.EnemyMonster || entityBehaviour.EntityType == EntityTypes.EnemyClass)
                {
                    EnemyEntity entity = entityBehaviour.Entity as EnemyEntity;
                    if (entity.MobileEnemy.ID == (int)type)
                    {
                        // Is it hostile or pacified?
                        EnemyMotor enemyMotor = entityBehaviour.GetComponent<EnemyMotor>();
                        if (includingPacified || (enemyMotor.IsHostile && entity.Team != MobileTeams.PlayerAlly))
                        {
                            numberOfEnemies++;
                            if (stopLookingIfFound)
                                return numberOfEnemies;
                        }
                    }
                }
            }

            // Also check for enemy spawners that might emit an enemy
            foreach (FoeSpawner spawner in ActiveGameObjectDatabase.GetActiveFoeSpawners())
            {
                // Is a spawner inside min distance?
                if (spawner.FoeType == type)
                {
                    numberOfEnemies++;
                    if (stopLookingIfFound)
                        return numberOfEnemies;
                }
            }

            return numberOfEnemies;
        }

        /// <summary>
        /// Clears the area of enemies.
        /// </summary>
        public void ClearEnemies()
        {
            // Multiplayer safety:
            // This is a local cleanup helper used by court/prison release and other SP flows.
            // In MP, enemies are networked/root-managed and other players may still be near or
            // inside a dungeon/interior with those same enemies. Running this locally would destroy
            // the local client's copies only, desyncing the scene, and it can also delete
            // PlayerMultiplayer visuals because those contain DaggerfallEnemy-based avatar objects.
            //
            // Let the network authority/destroy/culling systems handle MP enemies instead.
            if (Mirror.NetworkClient.active || Mirror.NetworkServer.active)
            {
                Debug.Log("[ClearEnemies] Skipped local enemy cleanup because multiplayer is active.");
                return;
            }

            foreach (GameObject enemyObject in ActiveGameObjectDatabase.GetActiveEnemyObjects())
                Destroy(enemyObject);

            // Also check for enemy spawners that might emit an enemy
            foreach (GameObject spawnerObject in ActiveGameObjectDatabase.GetActiveFoeSpawnerObjects())
                Destroy(spawnerObject);
        }

        /// <summary>
        /// Make all enemies in an area go hostile.
        /// </summary>
        public void MakeEnemiesHostile()
        {
            foreach (DaggerfallEntityBehaviour entityBehaviour in ActiveGameObjectDatabase.GetActiveEnemyBehaviours())
            { 
                if (entityBehaviour.EntityType == EntityTypes.EnemyMonster || entityBehaviour.EntityType == EntityTypes.EnemyClass)
                {
                    EnemyMotor enemyMotor = entityBehaviour.GetComponent<EnemyMotor>();
                    if (enemyMotor)
                    {
                        enemyMotor.IsHostile = true;
                    }
                }
            }
        }

        public void TryUpateAmbientOcclusionIntensity()
        {
            PostProcessVolume volume = GameManager.Instance.PostProcessVolume;
            if (!volume)
                return;

            AmbientOcclusion ambientOcclusion = null;
            if (volume.profile.TryGetSettings(out ambientOcclusion))
            {
                if (DaggerfallUnity.Settings.AmbientOcclusionIntensity == 0)
                {
                    // Disable AO when intensity is set to 0
                    ambientOcclusion.enabled.value = false;
                }
                else
                {
                    // Enable AO when intensity is greater than 0 and assign intensity from settings
                    ambientOcclusion.enabled.value = true;
                    ambientOcclusion.intensity.value = DaggerfallUnity.Settings.AmbientOcclusionIntensity;
                }
            }
        }

        #endregion

        #region Public Static Methods

        /// <summary>
        /// Finds singleton in scene. <see cref="Instance"/> should be used instead to retrieve cached instance.
        /// </summary>
        /// <param name="singletonOut">Retrieved instance.</param>
        /// <returns>True if instance found.</returns>
        public static bool FindSingleton(out GameManager singletonOut)
        {
            singletonOut = GameObject.FindObjectOfType<GameManager>();
            if (singletonOut == null)
            {
                DaggerfallUnity.LogMessage("Could not locate GameManager GameObject instance in scene!", true);
                return false;
            }

            return true;
        }

        /// <summary>
        /// Applies shadow distance setting for local area.
        /// </summary>
        public static void UpdateShadowDistance()
        {
            if (Instance.playerEnterExit.IsPlayerInsideDungeon)
                QualitySettings.shadowDistance = DaggerfallUnity.Settings.DungeonShadowDistance;
            else if (Instance.PlayerEnterExit.IsPlayerInsideBuilding)
                QualitySettings.shadowDistance = DaggerfallUnity.Settings.InteriorShadowDistance;
            else if (!Instance.PlayerEnterExit.IsPlayerInside)
                QualitySettings.shadowDistance = DaggerfallUnity.Settings.ExteriorShadowDistance;
            else
                QualitySettings.shadowDistance = Instance.initialQualitySettingsShadowDistance;
        }

        /// <summary>
        /// Applies shadow resolution setting.
        /// </summary>
        public static void UpdateShadowResolution()
        {
            switch (DaggerfallUnity.Settings.ShadowResolutionMode)
            {
                case 0:
                    QualitySettings.shadowResolution = ShadowResolution.Low;
                    break;
                case 1:
                default:
                    QualitySettings.shadowResolution = ShadowResolution.Medium;
                    break;
                case 2:
                    QualitySettings.shadowResolution = ShadowResolution.High;
                    break;
                case 3:
                    QualitySettings.shadowResolution = ShadowResolution.VeryHigh;
                    break;
            }
        }

        #endregion

        #region Private Methods

        private bool SetupSingleton()
        {
            if (instance == null)
            {
                instance = this;
                DontDestroyOnLoad(this.gameObject);
            }
            else if (instance != this)
            {
                if (Application.isPlaying)
                {
                    DaggerfallUnity.LogMessage("Multiple GameManager instances detected in scene!", true);
                    Destroy(gameObject);
                }
            }

            return instance == this;
        }



        bool IsHUDTopWindow()
        {
            IUserInterfaceWindow topWindow = DaggerfallUI.UIManager.TopWindow;
            if (topWindow is DaggerfallHUD)
                return true;

            return false;
        }

        /// <summary>
        /// Returns true when gameplay is active.
        /// </summary>
        public bool IsPlayingGame()
        {
            if (Mirror.DfuDedicatedServerOptions.Requested)
                return Mirror.NetworkServer.active;
            // Game not active when paused
            if (isGamePaused)
                return false;

            // Game not active when SaveLoadManager not present or when loading
            if (SaveLoadManager.Instance == null || SaveLoadManager.Instance.LoadInProgress)
                return false;

            // Game not active when top window is neither null or HUD
            IUserInterfaceWindow topWindow = DaggerfallUI.UIManager.TopWindow;
            if (topWindow != null && !(topWindow is DaggerfallHUD) && topWindow.PauseWhileOpen)
                return false;

            return true;
        }

        //// Takes a screenshot at end of current frame
        //IEnumerator TakeScreenshot()
        //{
        //    yield return new WaitForEndOfFrame();

        //    pauseScreenshot = new Texture2D(Screen.width, Screen.height);
        //    pauseScreenshot.ReadPixels(new Rect(0, 0, Screen.width, Screen.height), 0, 0);
        //    pauseScreenshot.Apply();
        //}

        /// <summary>
        /// Checks all of the GameManager's properties at start up.
        /// </summary>
        public void GetProperties()
        {
            var props = typeof(GameManager).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            foreach(PropertyInfo prop in props)
            {
                try
                {
                    object obj = prop.GetValue(GameManager.instance, null);
                    if(Verbose)
                        Debug.Log(string.Format("GameManager Startup...property: {0} value: {1}", prop.Name, obj.ToString()));
                }
                catch(Exception ex)
                {
                    if (Verbose)
                        Debug.Log(string.Format("{0} | GameManager Failed to get value for prop: {1}", ex.Message, prop.Name));
                }
            }

            if (GameManager.HasInstance)
            {
                IsReady = true;
                DaggerfallUnity.LogMessage("GameManager ready.");
            }
        }

        /// <summary>
        /// Get monobehaviour object
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <returns></returns>
        public static T GetMonoBehaviour<T>(bool errorIfNotFound = true) where T : MonoBehaviour
        {
            T result = (T)GameObject.FindObjectOfType<T>();
            if (result == null && errorIfNotFound)
            {
                string errorText = string.Format("GameManager could not find {0}.", typeof(T));
                Debug.LogError(errorText);
                throw new Exception(errorText);
            }
            else
                return result;
        }


        /// <summary>
        /// Get a component from an object.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="obj">Object to check for component</param>
        /// <param name="tag">optional; if object is null, will attempt to find object with tag</param>
        /// <returns></returns>
        public static T GetComponentFromObject<T>(GameObject obj, string tag = null) where T : Component
        {
            T result = default(T);    
            if(obj == null && !string.IsNullOrEmpty(tag))
            {
                obj = GetGameObjectWithTag(tag);
            }
            else if(obj == null && string.IsNullOrEmpty(tag))
            {
                string errorText = string.Format("GameManager could not find component type {0} - both object & string were null.", typeof(T));
                Debug.LogError(errorText);
                throw new Exception(errorText);
            }
            
            if(obj != null)
            {
                result = obj.GetComponent<T>();
            }
            if (result == null)
            {
                string errorText = string.Format("GameManager could not find component type {0} on object {1}.", typeof(T), obj.name);
                Debug.LogError(errorText);
                throw new Exception(errorText);
            }
            else
                return result;
        }

        /// <summary>
        /// Find a gameobject by tag
        /// </summary>
        /// <param name="tag"></param>
        /// <returns></returns>
        public static GameObject GetGameObjectWithTag(string tag)
        {
            if (string.IsNullOrEmpty(tag))
            {
                string errorText = string.Format("GameManager could not find GameObject with tag as string was null or empty");
                Debug.LogError(errorText);
                throw new Exception(errorText);
            }
            GameObject result = GameObject.FindGameObjectWithTag(tag);
            if (result == null)
            {
                string errorText = string.Format("GameManager could not find GameObject with tag {0}", tag);
                Debug.LogError(errorText);
                throw new Exception(errorText);
            }
            else
                return result;
        }

        /// <summary>
        /// Find a gameobject by name
        /// </summary>
        /// <param name="name"></param>
        /// <returns></returns>
        public static GameObject GetGameObjectWithName(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                string errorText = string.Format("GameManager could not find GameObject with name as string was null or empty");
                Debug.LogError(errorText);
                throw new Exception(errorText);
            }
            GameObject result = GameObject.Find(name);
            if (result == null)
            {
                string errorText = string.Format("GameManager could not find GameObject with name {0}", name);
                Debug.LogError(errorText);
                throw new Exception(errorText);
            }
            else
                return result;
        }

        #endregion

        #region Event Handlers

        //void OnLevelWasLoaded(int index)
        //{
        //    //if(index == SceneControl.GameSceneIndex)
        //    //{
        //    //    StateManager.ChangeState(StateManager.StateTypes.Start);
        //    //}
        //    //else if(index == SceneControl.StartupSceneIndex)
        //    //{
        //    //    StateManager.ChangeState(StateManager.StateTypes.Setup);
        //    //}
        //    GetProperties();
        //}

        void PathErrorMessageBox_OnClose()
        {
            Application.Quit();
        }


        // OnEncounter
        public delegate void OnEncounterEventHandler();
        /// <summary>
        /// Raised when foes are being spawned near the player in the world.
        /// Use <see cref="OnEnemySpawn"/> if you need access to any individual enemy in the scene.
        /// </summary>
        public static event OnEncounterEventHandler OnEncounter;
        public virtual void RaiseOnEncounterEvent()
        {
            if (OnEncounter != null)
                OnEncounter();
        }

        //OnEnemySpawn
        public delegate void OnEnemySpawnHandler(GameObject enemy);
        /// <summary>
        /// Raised when a foe gameobject is instantiated. The gameobject is passed to event handlers.
        /// Use <see cref="OnEncounter"/> to detect when enemies are spawned near player. 
        /// </summary>
        public static event OnEnemySpawnHandler OnEnemySpawn;

        public virtual void RaiseOnEnemySpawnEvent(GameObject enemy)
        {
            if (OnEnemySpawn != null)
                OnEnemySpawn(enemy);
        }

        #endregion
    }
}
