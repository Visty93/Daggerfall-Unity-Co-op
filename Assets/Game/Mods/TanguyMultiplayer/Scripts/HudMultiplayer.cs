using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.UserInterface;
using DaggerfallWorkshop.Game.UserInterfaceWindows;
using UnityEngine.UI;
using Mirror;
using DaggerfallWorkshop;
using DaggerfallConnect.Arena2;
using DaggerfallWorkshop.Utility;
using DaggerfallWorkshop.Utility.AssetInjection;
using UnityEngine.EventSystems;
using DaggerfallWorkshop.Game.Utility.ModSupport;

public class HudMultiplayer : MonoBehaviour
{
    public Canvas canvas;
    public GraphicRaycaster raycaster;
    public GameObject[] checks;

    // Assigned by MultiplayerManager before this HUD prefab is instantiated.
    public static MultiplayerManager connectionManager;
    public static SteamLobby steamLobby;

    public Text status;
    public GameObject options, stop, host;

    [Header("Party Window")]
    [Tooltip("Optional manually-created Party button. If left empty, HudMultiplayer clones the Stop button at runtime and places Party next to it.")]
    public GameObject party;

    [Header("Connection Mode")]
    [Tooltip("Optional manually-created mode switch button. If left empty, HudMultiplayer clones the Steam Host button at runtime.")]
    public GameObject connectionModeButton;

    DaggerfallUI gameUI;
    bool runtimePartyButtonCreated;
    bool partyButtonWired;
    bool runtimeModeButtonCreated;
    bool modeButtonWired;
    // Appearance controls live in their own local-only submenu. Only the launcher
    // belongs to the original vertical options list.
    GameObject propertyPermissionsLauncher, propertyPermissionsPanel;
    GameObject propertyPermissionsBack;
    readonly List<GameObject> propertyPermissionRows=new List<GameObject>();
    readonly List<uint> propertyPermissionBits=new List<uint>();
    readonly List<GameObject> propertyPermissionButtons=new List<GameObject>();
    GameObject paperdollDisplayButton, ownAppearanceLauncher;
    GameObject paperdollSettingsPanel;
    GameObject paperdollModeButton, remoteSpriteArtworkButton;
    Text remoteSpriteArtworkDescription;
    GameObject paperdollTurnButton;
    GameObject paperdollBobButton;
    GameObject paperdollAttackButton;
    GameObject directionArrowButton;
    GameObject paperdollShortcutModeButton, paperdollShortcutKeyButton;
    GameObject ownSpriteModeButton, ownSpriteGalleryPanel, ownFaceButton, ownSkinButton, galleryBackButton;
    readonly GameObject[] gallerySkinModeButtons = new GameObject[3];
    RawImage galleryHeadPreview;
    Text galleryHeadCaption, galleryFaceDescription, gallerySkinDescription;
    int galleryReturnClothGroup;
    const float OwnAppearanceWidth = 760f;
    const float OwnAppearanceFullHeight = 720f;
    bool capturingPaperdollShortcut;
    string shortcutCaptureNotice;
    readonly List<RawImage> ownSpritePreviews = new List<RawImage>();
    readonly List<UnityEngine.UI.Image> ownSpriteCardBackgrounds = new List<UnityEngine.UI.Image>();
    readonly List<Text> ownSpriteCardLabels = new List<Text>();
    readonly Dictionary<int, Texture2D> ownSpritePreviewCache = new Dictionary<int, Texture2D>();
    readonly List<Texture2D> ownedSpritePreviewTextures = new List<Texture2D>();
    int galleryPreviewGender = -1;
    GameObject galleryGenderButton, galleryTintButton, galleryResetColorButton, galleryDyeGroupButton, gallerySecondDyeGroupButton, galleryMetalDyeGroupButton;
    readonly List<GameObject> galleryPresetButtons = new List<GameObject>();
    readonly List<GameObject> galleryMetalPresetButtons=new List<GameObject>();
    readonly HashSet<int> importedSpritePreviews = new HashSet<int>();
    readonly Dictionary<int, PlayerSpriteDye.Mask> previewDyeMasks = new Dictionary<int, PlayerSpriteDye.Mask>();
    readonly Dictionary<int, Texture2D> dyedSpritePreviews = new Dictionary<int, Texture2D>();
    ulong galleryLastDyeVisual = ulong.MaxValue;
    uint galleryLastMetalVisual=uint.MaxValue;
    bool galleryLastFaceEnabled;
    bool gallerySkinEnabled;
    int gallerySkinRace=-1;
    string galleryFaceArchive;
    int galleryFaceIndex=-1;
    PlayerSpriteFace.Portrait galleryPortrait, galleryStockPortrait;
    readonly PlayerSpriteImportedMasks galleryImportedMasks = new PlayerSpriteImportedMasks();
    int galleryDyeGroup;
    UnityEngine.UI.Image galleryDyeSwatch;
    Text galleryHeading;
    bool galleryClassMode, gallerySkinOnly;
    Text galleryDescription;
    uint galleryLastCustomSkinVisual=uint.MaxValue;
    RawImage galleryColorWheel;
    RectTransform galleryWheelIndicator;
    Texture2D galleryWheelTexture;
    UnityEngine.UI.Slider galleryTintValueSlider, galleryTintStrengthSlider;
    Text galleryTintInfo, galleryValueInfo, galleryStrengthInfo;
    bool updatingGalleryControls;
    // Host-controlled DEFAULT for future parties. Live party policies are only edited
    // in the Party window by its current leader, never from this menu.
    GameObject hostQuestDefaultsLauncher;
    GameObject hostQuestDefaultsPanel;
    GameObject hostQuestDefaultsModeButton;
    GameObject hostClientConsoleCommandsButton;
    // Extensible Loot settings submenu. The only setting currently available
    // is world-container synchronization. Do not add standalone UI components.
    GameObject lootLauncher;
    GameObject lootPanel;
    GameObject worldContainerSyncButton;
    const string HostQuestDefaultMigrationPref = "DFUCoop.QuestSync.HostDefaultVisibleV1";
    Text respawnAccessLabel;
    UnityEngine.UI.Button respawnDefaultsButton;
    GameObject advancedRespawnSettingsPanel;
    GameObject advancedWipeToggleButton;
    GameObject advancedSanctuaryToggleButton;
    GameObject advancedFeeToggleButton;
    UnityEngine.UI.Slider advancedGoldSlider;
    UnityEngine.UI.Slider advancedRadiusSlider;
    Text advancedGoldLabel;
    Text advancedRadiusLabel;
    bool wasPauseMenuOpen;
    bool lastConnectedLayoutState;
    float lastOptionsCanvasHeight = -1f;

    GameObject hostModMatchingButton;

    // Runtime-only menu hierarchy. Keep the original prefab and legacy callbacks
    // intact; no scene/prefab edits and no changes to network options are needed.
    GameObject hostSettingsPanel;
    GameObject hostGeneralSettingsPanel;
    GameObject hostServerRulesPanel;
    Text defaultQuestExplanation;
    Text modMatchingExplanation;
    GameObject[] generalOptionButtons;
    UnityEngine.UI.Slider restTogetherRangeSlider;
    Text restTogetherRangeLabel;
    GameObject defaultLeaderTimeButton;
    GameObject respawnLauncher;

    void Start()
    {
        OptionsMultiplayer.EnsureLocalRespawnSettings();
        // First upgrade from the old, now-hidden setting: do not leave players with
        // Off or Share-only forever without a visible explanation. Run this once,
        // only while disconnected, before initializing the new host-only control.
        MigrateOldHiddenHostQuestDefault();
        OptionsMultiplayer.EnsureLocalQuestSyncSettings();
        OptionsMultiplayer.EnsureLocalConsoleSettings();
        ResolveConnectionManager();
        EnsurePartyButton();
        EnsureConnectionModeButton();
        RenamePartyTimeSetting();
        BuildRespawnSettings();
        BuildPaperdollDisplaySetting();
        BuildHostQuestDefaultsSetting();
        BuildLootSettings();
        BuildHostModMatching();
        BuildReorganizedSettingsNavigation();
        BuildPropertyPermissionsSetting();
        RefreshLegacyOptionsAvailability();
        FitOptionsPanelToCanvas();
        StartCoroutine(Check());
    }

    IEnumerator Check()
    {
        gameUI = GameObject.Find("DaggerfallUI").GetComponent<DaggerfallUI>();
        UserInterfaceManager uiManager = gameUI.UserInterfaceManager;

        while (true)
        {
            OptionsMultiplayer.EnsureLocalRespawnSettings();
            MigrateOldHiddenHostQuestDefault();
            OptionsMultiplayer.EnsureLocalQuestSyncSettings();
            OptionsMultiplayer.EnsureLocalConsoleSettings();
            ResolveConnectionManager();
            EnsurePartyButton();
            EnsureConnectionModeButton();

            bool pauseMenuOpen = isPauseMenu(uiManager);
            // When the pause window is closed (or a DFU message box becomes the top
            // window), leave no stale HUD-only submenu hidden behind the next open.
            if (!pauseMenuOpen && wasPauseMenuOpen)
                CloseRuntimeOptionsPanels();
            wasPauseMenuOpen = pauseMenuOpen;
            var browser = connectionManager != null ? connectionManager.GetComponent<CoopServerBrowser>() : null;
            if (browser != null) browser.SetMenuVisible(pauseMenuOpen);
            bool browserOpen = browser != null && browser.Visible;
            canvas.enabled = pauseMenuOpen && !browserOpen;
            raycaster.enabled = pauseMenuOpen && !browserOpen;

            bool connected = PlayerMultiplayer.state != 0 ||
                NetworkServer.active || NetworkClient.isConnected;
            bool connectionBusy = connected || NetworkClient.active || (steamLobby != null && steamLobby.IsBusy);
            RefreshLegacyOptionsAvailability();
            RefreshPaperdollDisplaySetting();
            if(propertyPermissionsPanel!=null && propertyPermissionsPanel.activeSelf) RefreshPropertyPermissions();
            RefreshHostQuestDefaultsSetting();
            if (hostGeneralSettingsPanel != null && hostGeneralSettingsPanel.activeSelf)
                RefreshGeneralHostSettings();
            RefreshLootSettings();
            RefreshHostModMatching();
            if (pauseMenuOpen)
                FitVisibleSettingsPage();
            if (respawnSettingsPanel != null && respawnSettingsPanel.activeSelf)
                RefreshRespawnSettings();
            if (advancedRespawnSettingsPanel != null && advancedRespawnSettingsPanel.activeSelf)
                RefreshAdvancedRespawnSettings();
            bool sessionActive = NetworkServer.active || NetworkClient.active ||
                NetworkClient.isConnected || PlayerMultiplayer.state != 0;
            float optionsCanvasHeight = canvas != null && canvas.GetComponent<RectTransform>() != null
                ? canvas.GetComponent<RectTransform>().rect.height : 0f;
            if (lastConnectedLayoutState != sessionActive ||
                Mathf.Abs(lastOptionsCanvasHeight - optionsCanvasHeight) > 1f)
            {
                lastConnectedLayoutState = sessionActive;
                lastOptionsCanvasHeight = optionsCanvasHeight;
                FitOptionsPanelToCanvas();
            }
            bool directMode = connectionManager != null &&
                connectionManager.SelectedMode == MultiplayerManager.ConnectionMode.DirectIP;

            if (pauseMenuOpen)
            {
                setStatus();

                // Client-side appearance remains accessible while connected.
                // The other network-wide settings are individually guarded.
                options.SetActive(true);
                host.SetActive(!connectionBusy && !directMode);
                stop.SetActive(connected);

                if (party != null)
                    party.SetActive(PlayerMultiplayer.state != 0);

                if (connectionModeButton != null)
                    connectionModeButton.SetActive(!connectionBusy);

                UpdateConnectionModeButtonLabel();
            }

            // Mirror's developer NetworkManagerHUD is used only for Direct IP and
            // only while ESC is open. It remains visible during a client connection
            // attempt so its Cancel button still works.
            if (connectionManager != null)
            {
                bool showDirectHud = pauseMenuOpen && directMode && !connected && !browserOpen;
                connectionManager.ShowDirectNetworkHud(showDirectHud);
            }

            yield return new WaitForSecondsRealtime(0.20f);
        }
    }

    // Page style follows the other runtime menus; everything is constructed from
    // existing UI assets, so the uploaded prefab needs no editing or replacement.
    RectTransform CreateOptionsPage(string name, string heading, float width, float height)
    {
        RectTransform panel = SettingsRect(name, canvas.transform,
            new Vector2(width, height), Vector2.zero);
        panel.anchorMin = panel.anchorMax = panel.pivot = new Vector2(0.5f, 0.5f);
        panel.gameObject.AddComponent<UnityEngine.UI.Image>().color =
            new Color(0.08f, 0.08f, 0.08f, 0.98f);
        SettingsText(panel, heading, new Vector2(width - 55, 37),
            new Vector2(0, -13), 23);
        return panel;
    }

    void ScaleOptionsPage(GameObject page, float width, float height)
    {
        if (page == null || canvas == null) return;
        page.transform.SetAsLastSibling();
        RectTransform canvasRect = canvas.GetComponent<RectTransform>();
        if (canvasRect == null) return;
        // Use one visual scale for all settings pages instead of a different scale
        // based on each page's size. That caused the text and buttons to jump in
        // size every time users opened another category. At narrow resolutions,
        // use the largest page's footprint to keep every panel on-screen.
        float canvasScale = Mathf.Max(0.01f, canvas.scaleFactor);
        float availableWidth = Mathf.Min(canvasRect.rect.width, Screen.width / canvasScale);
        float availableHeight = Mathf.Min(canvasRect.rect.height, Screen.height / canvasScale);
        float commonWidth = Mathf.Max(620f, width);
        float commonHeight = Mathf.Max(690f, height);
        float uniformScale = Mathf.Min(1f, Mathf.Min(
            Mathf.Max(0.1f, availableWidth - 28f) / commonWidth,
            Mathf.Max(0.1f, availableHeight - 40f) / commonHeight));
        page.transform.localScale = Vector3.one * uniformScale;
    }

    void FitVisibleSettingsPage()
    {
        // Recompute when users resize the Game view or change resolution while
        // already inside a submenu. Do not change the layout of the old HUD.
        if (hostSettingsPanel != null && hostSettingsPanel.activeSelf)
            ScaleOptionsPage(hostSettingsPanel, 510f, 475f);
        else if (hostGeneralSettingsPanel != null && hostGeneralSettingsPanel.activeSelf)
            ScaleOptionsPage(hostGeneralSettingsPanel, 560f, 690f);
        else if (hostServerRulesPanel != null && hostServerRulesPanel.activeSelf)
            ScaleOptionsPage(hostServerRulesPanel, 550f, 425f);
        else if (hostQuestDefaultsPanel != null && hostQuestDefaultsPanel.activeSelf)
            ScaleOptionsPage(hostQuestDefaultsPanel, 550f, 500f);
        else if (propertyPermissionsPanel != null && propertyPermissionsPanel.activeSelf)
            ScaleOptionsPage(propertyPermissionsPanel, 560f, 500f);
        else if (paperdollSettingsPanel != null && paperdollSettingsPanel.activeSelf)
            ScaleOptionsPage(paperdollSettingsPanel, 550f, 680f);
        else if (ownSpriteGalleryPanel != null && ownSpriteGalleryPanel.activeSelf)
            ScaleOptionsPage(ownSpriteGalleryPanel, OwnAppearanceWidth,
                ownSpriteGalleryPanel.GetComponent<RectTransform>().sizeDelta.y);
        else if (respawnSettingsPanel != null && respawnSettingsPanel.activeSelf)
            ScaleOptionsPage(respawnSettingsPanel, 590f, 535f);
        else if (advancedRespawnSettingsPanel != null && advancedRespawnSettingsPanel.activeSelf)
            ScaleOptionsPage(advancedRespawnSettingsPanel, 590f, 465f);
        else if (lootPanel != null && lootPanel.activeSelf)
            ScaleOptionsPage(lootPanel, 480f, 230f);
    }

    void BuildReorganizedSettingsNavigation()
    {
        if (canvas == null || existingOptionsPanel == null || options == null)
            return;

        // The original six "Case" entries are retained for prefab binding and
        // existing toggle methods, but their cramped rows are no longer visible.
        if (checks != null)
        {
            for (int i = 0; i < checks.Length; ++i)
            {
                if (checks[i] == null) continue;
                Transform row = checks[i].transform;
                while (row != null && row.parent != existingOptionsPanel.transform)
                    row = row.parent;
                if (row != null) row.gameObject.SetActive(false);
            }
        }
        // They are now reached through the Host settings categories instead.
        if (respawnLauncher != null) respawnLauncher.SetActive(false);
        if (lootLauncher != null) lootLauncher.SetActive(false);
        // The mod-matching toggle is physically moved into Server rules below.

        RectTransform hub = CreateOptionsPage("Host settings navigation", "Host settings", 510, 475);
        hostSettingsPanel = hub.gameObject;
        SettingsText(hub, "Server settings and starting rules for new parties.",
            new Vector2(450, 30), new Vector2(0, -57), 15);
        CreateAppearanceOptionButton(hub, "General host settings", "General settings...", -100f,
            OpenGeneralHostSettings);
        CreateAppearanceOptionButton(hub, "Party default settings", "Party defaults...", -166f,
            OpenHostQuestDefaultsSetting);
        CreateAppearanceOptionButton(hub, "Respawn and travel category", "Respawn / travel...", -232f,
            OpenRespawnSettings);
        CreateAppearanceOptionButton(hub, "Loot category", "Loot settings...", -298f,
            OpenLootSettings);
        CreateAppearanceOptionButton(hub, "Server rules category", "Server rules...", -364f,
            OpenServerRules);
        GameObject back = CreateAppearanceOptionButton(hub, "Back to multiplayer options",
            "Back", -418f, CloseHostSettings);
        back.GetComponent<RectTransform>().sizeDelta = new Vector2(135, 36);
        hostSettingsPanel.SetActive(false);

        RectTransform general = CreateOptionsPage("General server settings", "General settings", 560, 690);
        hostGeneralSettingsPanel = general.gameObject;
        SettingsText(general, "These options are chosen by the host before starting a session.",
            new Vector2(515, 40), new Vector2(0, -51), 15);
        // Highest-level scaling was already obsolete, but the original
        // world-map discovery switch (sendLocation) is still active.
        // It is separate from party-scoped town building discoveries.
        OptionsMultiplayer.useHighestLevel = false;
        generalOptionButtons = new GameObject[4];
        string[] names = { "Show player names", "Share world-map locations",
            "Player arrival messages", "Synchronize townspeople" };
        string[] descriptions = {
            "Show character names above other players.",
            "When a player visits a named location, reveal it on party members'\n" +
            "world maps. Town building discoveries are a separate feature.",
            "Show a message when another player appears in your game.",
            "Make moving townspeople appear and move the same way for everyone." };
        for (int i = 0; i < generalOptionButtons.Length; ++i)
        {
            int index = i;
            float y = -96f - i * 103f;
            generalOptionButtons[i] = CreateAppearanceOptionButton(general,
                "General setting " + i, names[i] + ": On", y, () => ToggleGeneralHostSetting(index));
            generalOptionButtons[i].GetComponent<RectTransform>().sizeDelta = new Vector2(430, 39);
            SettingsText(general, descriptions[i], new Vector2(520, 45),
                new Vector2(0, y - 43f), 14);
        }
        restTogetherRangeLabel = SettingsText(general,
            "Rest Together distance: 10 m", new Vector2(285, 32), new Vector2(-115, -523f), 16);
        restTogetherRangeSlider = CreateAdvancedRespawnSlider(general,
            "Rest Together distance (server-wide)", 1, 10, -523f,
            value => ChangeHostRestTogetherRange(value));
        SettingsText(general,
            "Applies to every party, outdoors and inside buildings/dungeons.\n" +
            "Same location or dungeon is required. Set before hosting.",
            new Vector2(525, 53), new Vector2(0, -571f), 14);
        GameObject generalBack = CreateAppearanceOptionButton(general,
            "Back to host settings", "Back", -637f, CloseGeneralHostSettings);
        generalBack.GetComponent<RectTransform>().sizeDelta = new Vector2(135, 32);
        hostGeneralSettingsPanel.SetActive(false);

        RectTransform server = CreateOptionsPage("Server rules settings", "Server rules", 550, 425);
        hostServerRulesPanel = server.gameObject;
        SettingsText(server,
            "Control client console access and choose whether joining players\n" +
            "need the same enabled mods as the host.",
            new Vector2(510, 64), new Vector2(0, -51), 15);
        hostClientConsoleCommandsButton = CreateAppearanceOptionButton(server,
            "Client developer console policy", "Client console commands: Disabled", -127f,
            ToggleHostClientConsoleCommands);
        SettingsText(server,
            "Disabled stops clients from using console commands.\n" +
            "The host can always use them.",
            new Vector2(505, 47), new Vector2(0, -179f), 14);
        if (hostModMatchingButton != null)
        {
            hostModMatchingButton.transform.SetParent(server, false);
            var rect = hostModMatchingButton.GetComponent<RectTransform>();
            if (rect != null)
            {
                rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 1f);
                rect.pivot = new Vector2(0.5f, 1f);
                rect.anchoredPosition = new Vector2(0, -238f);
                rect.sizeDelta = new Vector2(345, 43);
                rect.localScale = Vector3.one;
            }
            hostModMatchingButton.SetActive(true);
        }
        modMatchingExplanation = SettingsText(server, string.Empty,
            new Vector2(510, 85), new Vector2(0, -285f), 14);
        GameObject serverBack = CreateAppearanceOptionButton(server,
            "Back to host settings", "Back", -373f, CloseServerRules);
        serverBack.GetComponent<RectTransform>().sizeDelta = new Vector2(135, 34);
        hostServerRulesPanel.SetActive(false);

        // Keep the host-settings launcher and player-local appearance launcher at
        // top level, with the prefab's existing Back button below them.
        if (paperdollDisplayButton != null) paperdollDisplayButton.transform.SetSiblingIndex(0);
        if (ownAppearanceLauncher != null) ownAppearanceLauncher.transform.SetSiblingIndex(1);
        if (hostQuestDefaultsLauncher != null) hostQuestDefaultsLauncher.transform.SetSiblingIndex(2);
        RefreshGeneralHostSettings();
        RefreshHostQuestDefaultsSetting();
        RefreshHostModMatching();
        FitOptionsPanelToCanvas();
    }

    void OpenHostSettings()
    {
        if (hostSettingsPanel == null) return;
        if (existingOptionsPanel != null) existingOptionsPanel.SetActive(false);
        if (hostQuestDefaultsPanel != null) hostQuestDefaultsPanel.SetActive(false);
        if (hostGeneralSettingsPanel != null) hostGeneralSettingsPanel.SetActive(false);
        if (hostServerRulesPanel != null) hostServerRulesPanel.SetActive(false);
        if (respawnSettingsPanel != null) respawnSettingsPanel.SetActive(false);
        if (lootPanel != null) lootPanel.SetActive(false);
        hostSettingsPanel.SetActive(true);
        ScaleOptionsPage(hostSettingsPanel, 510, 475);
    }

    void CloseHostSettings()
    {
        if (hostSettingsPanel != null) hostSettingsPanel.SetActive(false);
        if (existingOptionsPanel != null) existingOptionsPanel.SetActive(true);
        FitOptionsPanelToCanvas();
    }

    void OpenGeneralHostSettings()
    {
        if (hostGeneralSettingsPanel == null) return;
        RefreshGeneralHostSettings();
        if (hostSettingsPanel != null) hostSettingsPanel.SetActive(false);
        hostGeneralSettingsPanel.SetActive(true);
        ScaleOptionsPage(hostGeneralSettingsPanel, 560, 690);
    }

    void CloseGeneralHostSettings()
    {
        if (hostGeneralSettingsPanel != null) hostGeneralSettingsPanel.SetActive(false);
        OpenHostSettings();
    }

    void OpenServerRules()
    {
        if (hostServerRulesPanel == null) return;
        RefreshHostQuestDefaultsSetting();
        RefreshHostModMatching();
        if (hostSettingsPanel != null) hostSettingsPanel.SetActive(false);
        hostServerRulesPanel.SetActive(true);
        ScaleOptionsPage(hostServerRulesPanel, 550, 425);
    }

    void CloseServerRules()
    {
        if (hostServerRulesPanel != null) hostServerRulesPanel.SetActive(false);
        OpenHostSettings();
    }

    void CloseRespawnSettings()
    {
        if (respawnSettingsPanel != null) respawnSettingsPanel.SetActive(false);
        OpenHostSettings();
    }

    void ToggleGeneralHostSetting(int index)
    {
        if (NetworkServer.active || NetworkClient.active || NetworkClient.isConnected ||
            PlayerMultiplayer.state != 0) return;
        switch (index)
        {
            case 0: toggleName(); break;
            case 1: toggleSendLocation(); break;
            case 2: toggleSendMessage(); break;
            case 3: toggleMobileNpcSync(); break;
        }
        RefreshGeneralHostSettings();
    }

    void RefreshGeneralHostSettings()
    {
        if (generalOptionButtons == null) return;
        bool editable = !NetworkServer.active && !NetworkClient.active &&
            !NetworkClient.isConnected && PlayerMultiplayer.state == 0;
        string[] labels = {
            "Show player names: " + (OptionsMultiplayer.displayName ? "On" : "Off"),
            "Share world-map locations: " + (OptionsMultiplayer.sendLocation ? "On" : "Off"),
            "Player arrival messages: " + (OptionsMultiplayer.sendMessage ? "On" : "Off"),
            "Synchronize townspeople: " + (OptionsMultiplayer.mobileNpcSync ? "On" : "Off")
        };
        for (int i = 0; i < generalOptionButtons.Length; ++i)
        {
            if (generalOptionButtons[i] == null) continue;
            SetButtonText(generalOptionButtons[i], labels[i]);
            var button = generalOptionButtons[i].GetComponent<UnityEngine.UI.Button>();
            if (button != null) button.interactable = editable;
        }
        if (restTogetherRangeSlider != null)
        {
            restTogetherRangeSlider.SetValueWithoutNotify(OptionsMultiplayer.restTogetherRadiusMeters);
            restTogetherRangeSlider.interactable = editable;
        }
        if (restTogetherRangeLabel != null)
            restTogetherRangeLabel.text = "Rest Together distance: " + OptionsMultiplayer.restTogetherRadiusMeters + " m";
    }

    void ChangeHostRestTogetherRange(int value)
    {
        // This all-party host policy is configured before starting a game.
        if (NetworkServer.active || NetworkClient.active || NetworkClient.isConnected ||
            PlayerMultiplayer.state != 0) return;
        OptionsMultiplayer.SetHostRestTogetherRadiusMeters(value);
        RefreshGeneralHostSettings();
    }

    CanvasGroup[] legacyOptionRows;

    void RefreshLegacyOptionsAvailability()
    {
        if (checks == null || existingOptionsPanel == null)
            return;
        if (legacyOptionRows == null)
            legacyOptionRows = new CanvasGroup[Mathf.Min(6, checks.Length)];

        bool editable = PlayerMultiplayer.state == 0 &&
            !NetworkServer.active && !NetworkClient.active && !NetworkClient.isConnected;
        for (int i = 0; i < legacyOptionRows.Length; i++)
        {
            if (legacyOptionRows[i] == null)
            {
                if (checks[i] == null) continue;
                // Each serialized checkmark belongs to one Case row beneath Options.
                // Dim the whole row (label and checkmark), not the options panel itself.
                Transform row = checks[i].transform;
                while (row != null && row.parent != existingOptionsPanel.transform)
                    row = row.parent;
                if (row == null) continue;
                legacyOptionRows[i] = row.GetComponent<CanvasGroup>();
                if (legacyOptionRows[i] == null)
                    legacyOptionRows[i] = row.gameObject.AddComponent<CanvasGroup>();
            }
            legacyOptionRows[i].alpha = editable ? 1f : 0.45f;
            legacyOptionRows[i].interactable = editable;
        }
    }

    GameObject respawnSettingsPanel;
    GameObject existingOptionsPanel;
    UnityEngine.UI.Slider[] respawnSliders;
    UnityEngine.UI.Toggle[] respawnToggles;
    Text[] respawnValueLabels;
    bool refreshingRespawnSettings;

    bool CanEditRespawnSettings()
    {
        return NetworkServer.active || !NetworkClient.active;
    }

    RectTransform SettingsRect(string name, Transform parent, Vector2 size, Vector2 position)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, false);
        var rect = go.GetComponent<RectTransform>();
        rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 1f);
        rect.pivot = new Vector2(0.5f, 1f);
        rect.sizeDelta = size;
        rect.anchoredPosition = position;
        return rect;
    }

    Text SettingsText(Transform parent, string value, Vector2 size, Vector2 position, int fontSize = 18)
    {
        var rect = SettingsRect(value, parent, size, position);
        var text = rect.gameObject.AddComponent<Text>();
        text.font = status != null ? status.font : Resources.GetBuiltinResource<Font>("Arial.ttf");
        text.fontSize = fontSize;
        text.color = Color.white;
        text.alignment = TextAnchor.MiddleLeft;
        text.raycastTarget = false;
        text.text = value;
        return text;
    }

    void BuildRespawnSettings()
    {
        if (checks == null || checks.Length == 0 || checks[0] == null || options == null || canvas == null)
            return;
        // Find the existing options layout from its serialized checkmark; no prefab-name dependency.
        Transform parent = checks[0].transform.parent;
        while (parent != null && parent.GetComponent<VerticalLayoutGroup>() == null)
            parent = parent.parent;
        if (parent == null) return;
        existingOptionsPanel = parent.gameObject;
        var launch = Instantiate(options, parent);
        respawnLauncher = launch;
        launch.name = "Respawn and travel settings";
        launch.GetComponent<UnityEngine.UI.Button>().onClick = new UnityEngine.UI.Button.ButtonClickedEvent();
        launch.GetComponent<UnityEngine.UI.Button>().onClick.AddListener(OpenRespawnSettings);
        SetButtonText(launch, "Respawn / travel");
        launch.transform.SetSiblingIndex(Mathf.Max(0, parent.childCount - 2));
        launch.GetComponent<RectTransform>().sizeDelta = new Vector2(180, 40);
        launch.SetActive(true);

        var panel = SettingsRect("Respawn travel panel", canvas.transform, new Vector2(590, 535), Vector2.zero);
        panel.anchorMin = panel.anchorMax = panel.pivot = new Vector2(0.5f, 0.5f);
        panel.gameObject.AddComponent<UnityEngine.UI.Image>().color = new Color(0.08f, 0.08f, 0.08f, 0.98f);
        respawnSettingsPanel = panel.gameObject;
        SettingsText(panel, "Respawn / travel", new Vector2(530, 32), new Vector2(0, -16), 23);
        respawnAccessLabel = SettingsText(panel, "Host settings - applied to all players", new Vector2(530, 26), new Vector2(0, -50), 16);
        string[] names = { "Hold to revive", "Wait before self-respawn", "Revive health", "Respawn health", "Revive fatigue", "Respawn fatigue" };
        int[] min = { 1, 5, 10, 10, 10, 10 }, max = { 10, 30, 50, 50, 50, 50 };
        respawnSliders = new UnityEngine.UI.Slider[6];
        respawnValueLabels = new Text[6];
        for (int i = 0; i < 6; i++)
        {
            int index = i;
            float y = -90 - i * 47;
            respawnValueLabels[i] = SettingsText(panel, names[i], new Vector2(320, 30), new Vector2(-105, y));
            var sliderRect = SettingsRect(names[i], panel, new Vector2(200, 26), new Vector2(160, y));
            var background = sliderRect.gameObject.AddComponent<UnityEngine.UI.Image>();
            background.color = new Color(0.23f, 0.23f, 0.23f);
            var slider = sliderRect.gameObject.AddComponent<UnityEngine.UI.Slider>();
            var handle = SettingsRect("Handle", sliderRect, new Vector2(14, 26), Vector2.zero);
            var handleImage = handle.gameObject.AddComponent<UnityEngine.UI.Image>();
            handleImage.color = new Color(0.8f, 0.7f, 0.4f);
            handle.anchorMin = new Vector2(0, 0);
            handle.anchorMax = new Vector2(0, 1);
            handle.pivot = new Vector2(0.5f, 0.5f);
            handle.sizeDelta = new Vector2(14, 0);
            slider.handleRect = handle;
            slider.targetGraphic = handleImage;
            slider.direction = UnityEngine.UI.Slider.Direction.LeftToRight;
            slider.minValue = min[i]; slider.maxValue = max[i]; slider.wholeNumbers = true;
            slider.onValueChanged.AddListener(value => ChangeRespawnSetting(index, (int)value));
            respawnSliders[i] = slider;
        }
        respawnToggles = new UnityEngine.UI.Toggle[2];
        string[] toggles = { "Respawn outside dungeons", "Party travel directly inside dungeons" };
        for (int i = 0; i < 2; i++)
        {
            int index = i;
            float y = -380 - i * 38;
            var row = SettingsRect(toggles[i], panel, new Vector2(530, 30), new Vector2(0, y));
            var toggle = row.gameObject.AddComponent<UnityEngine.UI.Toggle>();
            var box = SettingsRect("Box", row, new Vector2(25, 25), new Vector2(-250, 0));
            var background = box.gameObject.AddComponent<UnityEngine.UI.Image>();
            background.color = new Color(0.3f, 0.3f, 0.3f);
            var check = SettingsRect("Checked", box, new Vector2(17, 17), new Vector2(0, -4));
            var checkImage = check.gameObject.AddComponent<UnityEngine.UI.Image>();
            checkImage.color = new Color(0.8f, 0.7f, 0.4f);
            toggle.targetGraphic = background; toggle.graphic = checkImage;
            SettingsText(row, toggles[i], new Vector2(485, 30), new Vector2(23, 0)).raycastTarget = true;
            toggle.onValueChanged.AddListener(value => ChangeRespawnToggle(index, value));
            respawnToggles[i] = toggle;
        }
        var back = Instantiate(options, panel);
        back.name = "Back";
        var backRect = back.GetComponent<RectTransform>();
        backRect.anchorMin = backRect.anchorMax = new Vector2(0.5f, 0f);
        backRect.pivot = new Vector2(0.5f, 0f);
        backRect.anchoredPosition = new Vector2(150, 18);
        backRect.sizeDelta = new Vector2(120, 38);
        var button = back.GetComponent<UnityEngine.UI.Button>();
        button.onClick = new UnityEngine.UI.Button.ButtonClickedEvent();
        button.onClick.AddListener(CloseRespawnSettings);
        SetButtonText(back, "Back");
        back.SetActive(true);
        var defaults = Instantiate(back, panel);
        defaults.name = "Restore respawn defaults";
        var defaultsRect = defaults.GetComponent<RectTransform>();
        defaultsRect.anchoredPosition = new Vector2(-70, 18);
        defaultsRect.sizeDelta = new Vector2(230, 38);
        var defaultsButton = defaults.GetComponent<UnityEngine.UI.Button>();
        respawnDefaultsButton = defaultsButton;
        defaultsButton.onClick = new UnityEngine.UI.Button.ButtonClickedEvent();
        defaultsButton.onClick.AddListener(() =>
        {
            if (!CanEditRespawnSettings()) return;
            OptionsMultiplayer.RestoreRespawnDefaults();
            PublishRespawnSettings();
        });
        SetButtonText(defaults, "Restore defaults");
        respawnSettingsPanel.SetActive(false);
        BuildAdvancedRespawnSettings();
    }

    // Submenu deliberately lives in HudMultiplayer, beside the existing
    // Respawn/Travel and Paperdoll submenus. The launcher is always available,
    // including on clients, so the active policy can be read without changing it.
    // Compact, host-controlled loot submenu. One setting for now; more can be
    // added here later without a separate UI component or a prefab change.
    ModCompatibilityAuthenticator HostModAuthenticator()
    {
        return connectionManager == null ? null :
            connectionManager.GetComponent<ModCompatibilityAuthenticator>();
    }

    bool CanConfigureHostMods()
    {
        return !DfuDedicatedServerOptions.Requested &&
            (NetworkServer.active || (!NetworkClient.active && PlayerMultiplayer.state == 0));
    }

    void BuildHostModMatching()
    {
        if (options == null || existingOptionsPanel == null) return;
        Transform parent = existingOptionsPanel.transform;
        hostModMatchingButton = Instantiate(options, parent);
        hostModMatchingButton.name = "Host mod matching";
        hostModMatchingButton.transform.SetSiblingIndex(Mathf.Max(0, parent.childCount - 2));
        var rect = hostModMatchingButton.GetComponent<RectTransform>();
        if (rect != null) rect.sizeDelta = new Vector2(220, 40);
        var button = hostModMatchingButton.GetComponent<UnityEngine.UI.Button>();
        if (button != null)
        {
            button.onClick = new UnityEngine.UI.Button.ButtonClickedEvent();
            button.onClick.AddListener(() =>
            {
                var auth = HostModAuthenticator();
                if (!CanConfigureHostMods() || auth == null) return;
                auth.SetListenHostExact(!auth.ListenHostExact);
                RefreshHostModMatching();
            });
        }
        RefreshHostModMatching();
    }

    void RefreshHostModMatching()
    {
        if (hostModMatchingButton == null) return;
        bool editable = CanConfigureHostMods();
        var auth = HostModAuthenticator();
        var button = hostModMatchingButton.GetComponent<UnityEngine.UI.Button>();
        if (button != null) button.interactable = editable && auth != null;
        SetButtonText(hostModMatchingButton, !editable && NetworkClient.active && !NetworkServer.active
            ? "Mod matching: Host-controlled"
            : "Mod matching: " + (auth != null ? auth.ListenHostModeLabel : "Relaxed"));
        if (modMatchingExplanation != null)
        {
            string mode = auth != null ? auth.ListenHostModeLabel : "Relaxed";
            bool remoteClient = NetworkClient.active && !NetworkServer.active;
            modMatchingExplanation.text = remoteClient
                ? "The host decides whether players need matching mods.\n" +
                  "Changing this setting affects new connections only."
                : mode == "Exact"
                ? "Exact: Joining players need the same enabled mods and versions.\n" +
                  "Changing this setting affects new connections only."
                : mode == "Approved"
                ? "This server uses a separately configured mod policy.\n" +
                  "Changing this setting affects new connections only."
                : "Relaxed: Players do not need an identical list of mods to join.\n" +
                  "Changing this setting affects new connections only.";
        }
    }

    void BuildLootSettings()
    {
        if (options == null || existingOptionsPanel == null || canvas == null)
            return;

        Transform parent = existingOptionsPanel.transform;
        lootLauncher = Instantiate(options, parent);
        lootLauncher.name = "Loot settings";
        lootLauncher.transform.SetSiblingIndex(Mathf.Max(0, parent.childCount - 2));
        var launchRect = lootLauncher.GetComponent<RectTransform>();
        if (launchRect != null) launchRect.sizeDelta = new Vector2(220, 40);
        var launchButton = lootLauncher.GetComponent<UnityEngine.UI.Button>();
        if (launchButton != null)
        {
            launchButton.onClick = new UnityEngine.UI.Button.ButtonClickedEvent();
            launchButton.onClick.AddListener(OpenLootSettings);
        }
        SetButtonText(lootLauncher, "Loot settings...");
        lootLauncher.SetActive(true);

        RectTransform panel = SettingsRect("Loot settings panel", canvas.transform,
            new Vector2(480, 230), Vector2.zero);
        panel.anchorMin = panel.anchorMax = panel.pivot = new Vector2(0.5f, 0.5f);
        panel.gameObject.AddComponent<UnityEngine.UI.Image>().color =
            new Color(0.08f, 0.08f, 0.08f, 0.98f);
        lootPanel = panel.gameObject;

        SettingsText(panel, "Loot settings", new Vector2(440, 30),
            new Vector2(0, -12), 19);

        worldContainerSyncButton = CreateAppearanceOptionButton(panel,
            "Container inventory sync selector", "Container loot sync: On", -60f,
            ToggleWorldContainerSync);
        var toggleRect = worldContainerSyncButton != null
            ? worldContainerSyncButton.GetComponent<RectTransform>() : null;
        if (toggleRect != null) toggleRect.sizeDelta = new Vector2(325, 38);

        // Brief player-facing summary of the container sync scope.
        SettingsText(panel,
            "Synchronizes interior containers and dungeon/exterior\n" +
            "loot piles. Enemy corpse loot, quest items, and shop\n" +
            "offers are unaffected.",
            new Vector2(450, 69), new Vector2(0, -111), 13);

        GameObject back = CreateAppearanceOptionButton(panel,
            "Back from loot settings", "Back", -185f,
            CloseLootSettings);
        var backRect = back != null ? back.GetComponent<RectTransform>() : null;
        if (backRect != null) backRect.sizeDelta = new Vector2(125, 34);
        lootPanel.SetActive(false);
        RefreshLootSettings();
    }

    bool CanEditWorldContainerOption()
    {
        return PlayerMultiplayer.state == 0 && !NetworkServer.active &&
            !NetworkClient.active && !NetworkClient.isConnected;
    }

    void RefreshLootSettings()
    {
        if (worldContainerSyncButton == null) return;
        bool editable = CanEditWorldContainerOption();
        SetButtonText(worldContainerSyncButton,
            "Container loot sync: " + (WorldContainerPolicy.Enabled ? "On" : "Off"));
        var button = worldContainerSyncButton.GetComponent<UnityEngine.UI.Button>();
        if (button != null) button.interactable = editable;
    }

    void OpenLootSettings()
    {
        if (lootPanel == null || existingOptionsPanel == null) return;
        RefreshLootSettings();
        existingOptionsPanel.SetActive(false);
        if (hostSettingsPanel != null) hostSettingsPanel.SetActive(false);
        lootPanel.SetActive(true);
        lootPanel.transform.SetAsLastSibling();
        ScaleOptionsPage(lootPanel, 480f, 230f);
    }

    void CloseLootSettings()
    {
        if (lootPanel != null) lootPanel.SetActive(false);
        OpenHostSettings();
    }

    void ToggleWorldContainerSync()
    {
        // Server setting is chosen before connecting, never changed mid-session.
        if (!CanEditWorldContainerOption()) return;
        WorldContainerPolicy.SetLocalPreference(!WorldContainerPolicy.Enabled);
        RefreshLootSettings();
    }

    // One-time migration: the old pre-connection quest mode selector was removed,
    // leaving prior Off/Share-only preferences invisible. Reset only those old local
    // preferences to Full, and mark the migration before any new deliberate choice.
    // Dedicated server JSON values and all active party modes are NEVER altered here.
    void MigrateOldHiddenHostQuestDefault()
    {
        if (PlayerPrefs.GetInt(HostQuestDefaultMigrationPref, 0) != 0)
            return;
        if (NetworkServer.active || NetworkClient.active || NetworkClient.isConnected ||
            PlayerMultiplayer.state != 0)
            return;
        OptionsMultiplayer.EnsureLocalQuestSyncSettings();
        OptionsMultiplayer.questSyncMode = OptionsMultiplayer.QuestSyncMode.Full;
        OptionsMultiplayer.SaveLocalQuestSyncSettings();
        PlayerPrefs.SetInt(HostQuestDefaultMigrationPref, 1);
        PlayerPrefs.Save();
    }

    // Offline players could become listen hosts, so the default is visible before
    // hosting. It remains available to an actual listen host, but is hidden from
    // connected clients and from the headless server (which uses ServerManager).
    bool CanConfigureHostQuestDefaults()
    {
        bool offline = !NetworkServer.active && !NetworkClient.active &&
            !NetworkClient.isConnected && PlayerMultiplayer.state == 0;
        bool listenHost = NetworkServer.active && NetworkClient.active &&
            PlayerMultiplayer.state != 2;
        return offline || listenHost;
    }

    void BuildHostQuestDefaultsSetting()
    {
        if (options == null || existingOptionsPanel == null || canvas == null)
            return;
        Transform parent = existingOptionsPanel.transform;
        hostQuestDefaultsLauncher = Instantiate(options, parent);
        hostQuestDefaultsLauncher.name = "Host settings launcher";
        hostQuestDefaultsLauncher.transform.SetSiblingIndex(Mathf.Max(0, parent.childCount - 2));
        var launcherRect = hostQuestDefaultsLauncher.GetComponent<RectTransform>();
        if (launcherRect != null) launcherRect.sizeDelta = new Vector2(220, 40);
        var launch = hostQuestDefaultsLauncher.GetComponent<UnityEngine.UI.Button>();
        if (launch != null)
        {
            launch.onClick = new UnityEngine.UI.Button.ButtonClickedEvent();
            launch.onClick.AddListener(OpenHostSettings);
        }
        SetButtonText(hostQuestDefaultsLauncher, "Host settings...");

        RectTransform panel = CreateOptionsPage("Party defaults panel", "Party defaults", 550, 500);
        hostQuestDefaultsPanel = panel.gameObject;
        SettingsText(panel,
            "These are the starting rules for NEW parties only.\n" +
            "Party leaders can change them later under Party > Manage.\n" +
            "Travel Together starts OFF. Leaders can enable it in Party > Manage.",
            new Vector2(500, 73), new Vector2(0, -54), 15);
        defaultLeaderTimeButton = CreateAppearanceOptionButton(panel,
            "Default time control for new parties", "Time: Leader only", -138f,
            ToggleDefaultPartyTime);
        SettingsText(panel,
            "Leader only: Party time follows the leader's clock.\n" +
            "A follower's rest advances time only when the leader is nearby.\n" +
            "Any member: Rest advances time even when the leader is away.",
            new Vector2(500, 81), new Vector2(0, -189), 14);
        hostQuestDefaultsModeButton = CreateAppearanceOptionButton(panel,
            "Default quest sync for new parties", "Quest sharing: Automatic", -286f,
            CycleHostQuestDefault);
        defaultQuestExplanation = SettingsText(panel,
            "Automatic: New quests are shared with the party and progress together.",
            new Vector2(500, 108), new Vector2(0, -337), 14);
        GameObject back = CreateAppearanceOptionButton(panel,
            "Back to host settings", "Back", -452f, CloseHostQuestDefaultsSetting);
        back.GetComponent<RectTransform>().sizeDelta = new Vector2(145, 36);
        hostQuestDefaultsPanel.SetActive(false);
        RefreshHostQuestDefaultsSetting();
    }

    void ToggleDefaultPartyTime()
    {
        // Original pre-connection restriction is preserved. This is a DEFAULT,
        // not an override of any existing party's current time policy.
        if (NetworkServer.active || NetworkClient.active || NetworkClient.isConnected ||
            PlayerMultiplayer.state != 0) return;
        toggleTimeHost();
        RefreshHostQuestDefaultsSetting();
    }

    void RefreshHostQuestDefaultsSetting()
    {
        if (hostQuestDefaultsLauncher != null)
            hostQuestDefaultsLauncher.SetActive(true);
        if (defaultLeaderTimeButton != null)
        {
            SetButtonText(defaultLeaderTimeButton, "Time: " +
                (OptionsMultiplayer.timeHost ? "Leader only" : "Any member"));
            var btn = defaultLeaderTimeButton.GetComponent<UnityEngine.UI.Button>();
            if (btn != null) btn.interactable = !NetworkServer.active &&
                !NetworkClient.active && !NetworkClient.isConnected && PlayerMultiplayer.state == 0;
        }
        if (hostQuestDefaultsModeButton != null)
        {
            string mode = "Automatic";
            string detail = "Automatic: New quests are shared with the party\n" +
                "and everyone progresses through shared quests together.";
            switch (OptionsMultiplayer.DefaultQuestSyncMode)
            {
                case OptionsMultiplayer.QuestSyncMode.SharedOnly:
                    mode = "Manual";
                    detail = "Manual: New quests stay private until someone uses\n" +
                        "Share Quest in their journal. Shared quests progress together.";
                    break;
                case OptionsMultiplayer.QuestSyncMode.Off:
                    mode = "Off";
                    detail = "Off: Quests remain private. Automatic sharing and\n" +
                        "the Share Quest button are disabled.";
                    break;
            }
            SetButtonText(hostQuestDefaultsModeButton, "Quest sharing: " + mode);
            if (defaultQuestExplanation != null)
                defaultQuestExplanation.text = detail;
            var btn = hostQuestDefaultsModeButton.GetComponent<UnityEngine.UI.Button>();
            if (btn != null) btn.interactable = CanConfigureHostQuestDefaults();
        }
        if (hostClientConsoleCommandsButton != null)
        {
            SetButtonText(hostClientConsoleCommandsButton,
                "Client console commands: " +
                (OptionsMultiplayer.allowClientConsoleCommands ? "Allowed" : "Disabled"));
            var btn = hostClientConsoleCommandsButton.GetComponent<UnityEngine.UI.Button>();
            if (btn != null) btn.interactable = CanConfigureHostQuestDefaults();
        }
    }

    void ToggleHostClientConsoleCommands()
    {
        if (!CanConfigureHostQuestDefaults()) return;
        OptionsMultiplayer.SetHostClientConsoleCommandsAllowed(
            !OptionsMultiplayer.allowClientConsoleCommands);
        RefreshHostQuestDefaultsSetting();

        if (!NetworkServer.active) return;
        // Broadcast on each client-owned player identity so the RPC is delivered
        // even when the host player itself is outside that client's interest range.
        string policy = OptionsMultiplayer.Export();
        foreach (var conn in NetworkServer.connections.Values)
        {
            if (conn == null || conn.identity == null) continue;
            PlayerMultiplayer player = conn.identity.GetComponent<PlayerMultiplayer>();
            if (player != null) player.rpcImportOptions(policy);
        }
    }

    void CycleHostQuestDefault()
    {
        if (!CanConfigureHostQuestDefaults()) return;
        var next = (OptionsMultiplayer.QuestSyncMode)
            (((int)OptionsMultiplayer.DefaultQuestSyncMode + 1) % 3);
        // Changes only the default for NEW parties; this setter does not send
        // PartyManager mode-change actions or affect the active party.
        OptionsMultiplayer.questSyncMode = next;
        // SaveLocalQuestSyncSettings() reads the live party-mode getter while a
        // listen host is connected, so it would silently persist the WRONG mode.
        // Save the new default itself instead. This is the existing option key;
        // it remains independent of the party's current network policy.
        PlayerPrefs.SetInt("DFUCoop.QuestSync.Mode", (int)next);
        PlayerPrefs.Save();
        RefreshHostQuestDefaultsSetting();
    }

    void OpenHostQuestDefaultsSetting()
    {
        if (hostQuestDefaultsPanel == null || existingOptionsPanel == null) return;
        RefreshHostQuestDefaultsSetting();
        existingOptionsPanel.SetActive(false);
        if (hostSettingsPanel != null) hostSettingsPanel.SetActive(false);
        hostQuestDefaultsPanel.SetActive(true);
        hostQuestDefaultsPanel.transform.SetAsLastSibling();
        ScaleOptionsPage(hostQuestDefaultsPanel, 550, 500);
    }

    void CloseHostQuestDefaultsSetting()
    {
        if (hostQuestDefaultsPanel != null) hostQuestDefaultsPanel.SetActive(false);
        OpenHostSettings();
    }

    // Available offline, for listen-hosts, and for every connected client.
    // This is local presentation only: it must never update synchronized host settings.
    // Owner-local preferences, not synchronized host settings. Optional rows are
    // supplied by their feature's helper, never hard-coded in this HUD.
    void BuildPropertyPermissionsSetting()
    {
        if(options==null || existingOptionsPanel==null || canvas==null) return;
        propertyPermissionsLauncher=Instantiate(options,existingOptionsPanel.transform);
        propertyPermissionsLauncher.name="Property permissions launcher";
        propertyPermissionsLauncher.transform.SetSiblingIndex(1);
        var rect=propertyPermissionsLauncher.GetComponent<RectTransform>();
        if(rect!=null) rect.sizeDelta=new Vector2(220,40);
        var button=propertyPermissionsLauncher.GetComponent<UnityEngine.UI.Button>();
        if(button!=null)
        {
            button.onClick=new UnityEngine.UI.Button.ButtonClickedEvent();
            button.onClick.AddListener(OpenPropertyPermissions);
        }
        SetButtonText(propertyPermissionsLauncher,"Property permissions...");
        propertyPermissionsLauncher.SetActive(true);
        var panel=CreateOptionsPage("Property permissions panel","Property permissions",560,500);
        propertyPermissionsPanel=panel.gameObject;
        SettingsText(panel,"Your houses and ships - local owner preferences",new Vector2(510,26),new Vector2(0,-54),15);
        propertyPermissionsBack=CreateAppearanceOptionButton(panel,"Back to multiplayer options","Back",-415f,ClosePropertyPermissions);
        propertyPermissionsBack.GetComponent<RectTransform>().sizeDelta=new Vector2(150,40);
        propertyPermissionsPanel.SetActive(false);
    }
    void OpenPropertyPermissions()
    {
        if(propertyPermissionsPanel==null || existingOptionsPanel==null) return;
        RefreshPropertyPermissions();
        existingOptionsPanel.SetActive(false);
        propertyPermissionsPanel.SetActive(true);
        ScaleOptionsPage(propertyPermissionsPanel,560,500);
    }
    void ClosePropertyPermissions()
    {
        if(propertyPermissionsPanel!=null) propertyPermissionsPanel.SetActive(false);
        if(existingOptionsPanel!=null) existingOptionsPanel.SetActive(true);
        FitOptionsPanelToCanvas();
    }
    void RefreshPropertyPermissions()
    {
        if(propertyPermissionsPanel==null) return;
        var entries=MultiplayerPropertyManager.GetPermissionOptions();
        bool rebuild=entries.Count!=propertyPermissionBits.Count;
        for(int i=0;!rebuild&&i<entries.Count;i++) if(entries[i].Bit!=propertyPermissionBits[i]) rebuild=true;
        if(rebuild)
        {
            foreach(var row in propertyPermissionRows) { row.SetActive(false); Destroy(row); }
            propertyPermissionRows.Clear(); propertyPermissionBits.Clear(); propertyPermissionButtons.Clear();
            for(int i=0;i<entries.Count;i++)
            {
                var entry=entries[i]; uint bit=entry.Bit;
                float y=-96f-i*108f;
                var button=CreateAppearanceOptionButton(propertyPermissionsPanel.transform,"Permission "+bit,entry.Label,y,()=>
                {
                    MultiplayerPropertyManager.SetLocalPermission(bit,!MultiplayerPropertyManager.GetLocalPermission(bit));
                    RefreshPropertyPermissions();
                });
                button.GetComponent<RectTransform>().sizeDelta=new Vector2(510,45);
                var description=SettingsText(propertyPermissionsPanel.transform,entry.Description,new Vector2(500,46),new Vector2(0,y-47f),15);
                propertyPermissionRows.Add(button); propertyPermissionRows.Add(description.gameObject);
                propertyPermissionBits.Add(bit); propertyPermissionButtons.Add(button);
            }
        }
        for(int i=0;i<entries.Count;i++)
            SetButtonText(propertyPermissionButtons[i],entries[i].Label+": "+(MultiplayerPropertyManager.GetLocalPermission(entries[i].Bit)?"On":"Off"));
        // No empty mod-specific row is shown when its provider is unavailable.
        var panel=propertyPermissionsPanel.GetComponent<RectTransform>();
        float backY=-100f-entries.Count*108f;
        propertyPermissionsBack.GetComponent<RectTransform>().anchoredPosition=new Vector2(0,backY);
        panel.sizeDelta=new Vector2(560,-backY+60f);
    }

    void BuildPaperdollDisplaySetting()
    {
        if (options == null || existingOptionsPanel == null || canvas == null)
            return;

        Transform parent = existingOptionsPanel.transform;
        paperdollDisplayButton = Instantiate(options, parent);
        paperdollDisplayButton.name = "Other players appearance launcher";
        paperdollDisplayButton.GetComponent<RectTransform>().sizeDelta = new Vector2(220, 40);
        var launcherButton = paperdollDisplayButton.GetComponent<UnityEngine.UI.Button>();
        launcherButton.onClick = new UnityEngine.UI.Button.ButtonClickedEvent();
        launcherButton.onClick.AddListener(OpenPaperdollSettings);
        SetButtonText(paperdollDisplayButton, "Other players...");
        paperdollDisplayButton.SetActive(true);

        ownAppearanceLauncher = Instantiate(options, parent);
        ownAppearanceLauncher.name = "Your character appearance launcher";
        ownAppearanceLauncher.GetComponent<RectTransform>().sizeDelta = new Vector2(220, 40);
        var ownLauncherButton = ownAppearanceLauncher.GetComponent<UnityEngine.UI.Button>();
        ownLauncherButton.onClick = new UnityEngine.UI.Button.ButtonClickedEvent();
        ownLauncherButton.onClick.AddListener(OpenOwnSpriteGallery);
        SetButtonText(ownAppearanceLauncher, "Your character...");
        ownAppearanceLauncher.SetActive(true);

        RectTransform panel = CreateOptionsPage("Other players appearance panel", "Other players", 550, 679);
        paperdollSettingsPanel = panel.gameObject;
        SettingsText(panel, "These settings change how you see other players, not how they see you.",
            new Vector2(490, 38), new Vector2(0, -52), 15);

        paperdollModeButton = CreateAppearanceOptionButton(panel, "Appearance mode",
            "Display: Animated sprites", -94f, () =>
            {
                PlayerAssets.RemoteAppearanceMode = (PlayerAssets.RemotePlayerAppearanceMode)
                    (((int)PlayerAssets.RemoteAppearanceMode + 1) % 3);
                RefreshPaperdollDisplaySetting();
            });
        remoteSpriteArtworkButton=CreateAppearanceOptionButton(panel,"Other player sprite artwork",
            "Sprites: Modded custom",-146f,() =>
            {
                PlayerAssets.RemoteSpriteArtwork=(PlayerAssets.RemoteSpriteArtworkMode)
                    (((int)PlayerAssets.RemoteSpriteArtwork+1)%3);
                RefreshPaperdollDisplaySetting();
            });
        remoteSpriteArtworkDescription=SettingsText(panel,"",
            new Vector2(490,46),new Vector2(0,-201),15);
        directionArrowButton = CreateAppearanceOptionButton(panel, "Direction arrow placement",
            "Direction arrow: Off", -248f, () =>
            {
                RemotePlayerDirectionArrow.Placement = (RemotePlayerDirectionArrow.ArrowPlacement)
                    (((int)RemotePlayerDirectionArrow.Placement + 1) % 3);
                RefreshPaperdollDisplaySetting();
            });
        SettingsText(panel, "Paperdolls", new Vector2(345, 26), new Vector2(0, -300), 17);
        paperdollTurnButton = CreateAppearanceOptionButton(panel, "Paperdoll facing mode",
            "Paperdoll turn: Camera", -330f, () =>
            {
                PlayerAssets.RemotePaperdollTurnMode = (PlayerAssets.RemotePaperdollTurnMode + 1) % 3;
                RefreshPaperdollDisplaySetting();
            });
        paperdollBobButton = CreateAppearanceOptionButton(panel, "Paperdoll bob mode",
            "Paperdoll bob: On", -379f, () =>
            {
                PlayerAssets.RemotePaperdollBobEnabled = !PlayerAssets.RemotePaperdollBobEnabled;
                RefreshPaperdollDisplaySetting();
            });
        paperdollAttackButton = CreateAppearanceOptionButton(panel, "Paperdoll attack motion",
            "Paperdoll attacks: Off", -428f, () =>
            {
                PlayerAssets.RemotePaperdollAttacksEnabled = !PlayerAssets.RemotePaperdollAttacksEnabled;
                RefreshPaperdollDisplaySetting();
            });
        SettingsText(panel, "Paperdoll shortcut", new Vector2(345, 26), new Vector2(0, -480), 17);
        paperdollShortcutModeButton = CreateAppearanceOptionButton(panel, "Paperdoll shortcut mode",
            "Paperdoll shortcut: Toggle", -509f, () =>
            {
                PlayerVisualOptions.PaperdollShortcutMode = (PlayerVisualOptions.PaperdollShortcutMode + 1) % 3;
                RefreshPaperdollDisplaySetting();
            });
        paperdollShortcutKeyButton = CreateAppearanceOptionButton(panel, "Rebind paperdoll shortcut",
            "Paperdoll key: K", -558f, () =>
            {
                capturingPaperdollShortcut = !capturingPaperdollShortcut;
                shortcutCaptureNotice = null;
                RefreshPaperdollDisplaySetting();
            });
        GameObject back = CreateAppearanceOptionButton(panel, "Back to multiplayer options",
            "Back", -622f, ClosePaperdollSettings);
        back.GetComponent<RectTransform>().sizeDelta = new Vector2(150, 40);
        paperdollSettingsPanel.SetActive(false);
        BuildOwnSpriteGallery();
        RefreshPaperdollDisplaySetting();
    }

    GameObject CreateAppearanceOptionButton(Transform parent, string name,
        string label, float y, UnityEngine.Events.UnityAction click)
    {
        var go = Instantiate(options, parent);
        go.name = name;
        RectTransform rect = go.GetComponent<RectTransform>();
        if (rect != null)
        {
            rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.anchoredPosition = new Vector2(0, y);
            rect.sizeDelta = new Vector2(345, 45);
            rect.localScale = Vector3.one;
        }
        var button = go.GetComponent<UnityEngine.UI.Button>();
        if (button != null)
        {
            button.onClick = new UnityEngine.UI.Button.ButtonClickedEvent();
            button.onClick.AddListener(click);
        }
        SetButtonText(go, label);
        go.SetActive(true);
        return go;
    }

    void OpenPaperdollSettings()
    {
        if (paperdollSettingsPanel == null || existingOptionsPanel == null) return;
        capturingPaperdollShortcut = false;
        shortcutCaptureNotice = null;
        RefreshPaperdollDisplaySetting();
        existingOptionsPanel.SetActive(false);
        if (ownSpriteGalleryPanel != null) ownSpriteGalleryPanel.SetActive(false);
        paperdollSettingsPanel.SetActive(true);
        paperdollSettingsPanel.transform.SetAsLastSibling();
        ScaleOptionsPage(paperdollSettingsPanel, 550, 680);
    }

    void ClosePaperdollSettings()
    {
        capturingPaperdollShortcut = false;
        shortcutCaptureNotice = null;
        PlayerPrefs.Save();
        if (ownSpriteGalleryPanel != null) ownSpriteGalleryPanel.SetActive(false);
        if (paperdollSettingsPanel != null) paperdollSettingsPanel.SetActive(false);
        if (existingOptionsPanel != null) existingOptionsPanel.SetActive(true);
        FitOptionsPanelToCanvas();
    }

    void CloseRuntimeOptionsPanels()
    {
        // A paused game's top window can change when ESC closes or a DFU modal
        // message appears. Only reset our own submenus. Never open the legacy
        // Options panel here: it starts inactive and is opened by its own button.
        bool wasInSubmenu = (hostSettingsPanel != null && hostSettingsPanel.activeSelf) ||
            (hostGeneralSettingsPanel != null && hostGeneralSettingsPanel.activeSelf) ||
            (hostServerRulesPanel != null && hostServerRulesPanel.activeSelf) ||
            (paperdollSettingsPanel != null && paperdollSettingsPanel.activeSelf) ||
            (ownSpriteGalleryPanel != null && ownSpriteGalleryPanel.activeSelf) ||
            (propertyPermissionsPanel != null && propertyPermissionsPanel.activeSelf) ||
            (respawnSettingsPanel != null && respawnSettingsPanel.activeSelf) ||
            (advancedRespawnSettingsPanel != null && advancedRespawnSettingsPanel.activeSelf) ||
            (hostQuestDefaultsPanel != null && hostQuestDefaultsPanel.activeSelf) ||
            (lootPanel != null && lootPanel.activeSelf);
        if (hostSettingsPanel != null) hostSettingsPanel.SetActive(false);
        if (hostGeneralSettingsPanel != null) hostGeneralSettingsPanel.SetActive(false);
        if (hostServerRulesPanel != null) hostServerRulesPanel.SetActive(false);
        if (paperdollSettingsPanel != null) paperdollSettingsPanel.SetActive(false);
        if (ownSpriteGalleryPanel != null) ownSpriteGalleryPanel.SetActive(false);
        capturingPaperdollShortcut = false;
        shortcutCaptureNotice = null;
        if (wasInSubmenu) PlayerPrefs.Save();
        if (propertyPermissionsPanel != null) propertyPermissionsPanel.SetActive(false);
        if (respawnSettingsPanel != null) respawnSettingsPanel.SetActive(false);
        if (advancedRespawnSettingsPanel != null) advancedRespawnSettingsPanel.SetActive(false);
        if (hostQuestDefaultsPanel != null) hostQuestDefaultsPanel.SetActive(false);
        if (lootPanel != null) lootPanel.SetActive(false);
        if (wasInSubmenu && existingOptionsPanel != null)
            existingOptionsPanel.SetActive(false);
    }

    void RefreshPaperdollDisplaySetting()
    {
        if (paperdollModeButton != null)
        {
            string mode = "Animated sprites";
            switch (PlayerAssets.RemoteAppearanceMode)
            {
                case PlayerAssets.RemotePlayerAppearanceMode.Paperdolls: mode = "Paperdolls"; break;
                case PlayerAssets.RemotePlayerAppearanceMode.Hybrid: mode = "Hybrid"; break;
            }
            SetButtonText(paperdollModeButton, "Display: " + mode);
        }
        if(remoteSpriteArtworkButton!=null && remoteSpriteArtworkDescription!=null)
        {
            string label,description;
            switch(PlayerAssets.RemoteSpriteArtwork)
            {
                case PlayerAssets.RemoteSpriteArtworkMode.OriginalClass:
                    label="Original class";
                    description="Show actual class art (Thief fallback for custom classes). Ignore custom sprite, colors, skin and face; local texture mods still apply.";
                    break;
                case PlayerAssets.RemoteSpriteArtworkMode.VanillaCustom:
                    label="Vanilla custom";
                    description="Use their chosen sprite, colors, skin and face on original game art instead of replacement textures, where the sprite renderer supports it.";
                    break;
                default:
                    label="Modded custom";
                    description="Use their chosen appearance with installed replacement textures. GPU rendering with automatic compatibility fallback. Default.";
                    break;
            }
            SetButtonText(remoteSpriteArtworkButton,"Sprites: "+label);
            remoteSpriteArtworkDescription.text=description;
        }
        if (paperdollTurnButton != null)
        {
            string facing = "Camera";
            switch (PlayerAssets.RemotePaperdollTurnMode)
            {
                case 1: facing = "Mirrored back"; break;
                case 2: facing = "Same face back"; break;
            }
            if (PlayerAssets.RemoteAppearanceMode == PlayerAssets.RemotePlayerAppearanceMode.Hybrid)
                facing = PlayerVisualOptions.PaperdollShortcutMode != 0 ? facing + " (key)" : "Front only";
            SetButtonText(paperdollTurnButton, "Paperdoll turn: " + facing);
            var button = paperdollTurnButton.GetComponent<UnityEngine.UI.Button>();
            if (button != null) button.interactable = PlayerAssets.RemoteAppearanceMode ==
                PlayerAssets.RemotePlayerAppearanceMode.Paperdolls || PlayerVisualOptions.PaperdollShortcutMode != 0;
        }
        if (paperdollBobButton != null)
        {
            SetButtonText(paperdollBobButton,
                PlayerAssets.RemotePaperdollBobEnabled ? "Paperdoll bob: On" : "Paperdoll bob: Off");
            var button = paperdollBobButton.GetComponent<UnityEngine.UI.Button>();
            if (button != null) button.interactable =
                PlayerAssets.RemoteAppearanceMode != PlayerAssets.RemotePlayerAppearanceMode.AnimatedSprites ||
                PlayerVisualOptions.PaperdollShortcutMode != 0;
        }
        if (paperdollAttackButton != null)
        {
            SetButtonText(paperdollAttackButton,
                PlayerAssets.RemotePaperdollAttacksEnabled ? "Paperdoll attacks: On" : "Paperdoll attacks: Off");
            var button = paperdollAttackButton.GetComponent<UnityEngine.UI.Button>();
            if (button != null) button.interactable =
                PlayerAssets.RemoteAppearanceMode != PlayerAssets.RemotePlayerAppearanceMode.AnimatedSprites ||
                PlayerVisualOptions.PaperdollShortcutMode != 0;
        }
        if (directionArrowButton != null)
        {
            string placement = "Off";
            switch (RemotePlayerDirectionArrow.Placement)
            {
                case RemotePlayerDirectionArrow.ArrowPlacement.Above: placement = "Above character"; break;
                case RemotePlayerDirectionArrow.ArrowPlacement.Under: placement = "Under character"; break;
            }
            SetButtonText(directionArrowButton, "Direction arrow: " + placement);
        }
        if (paperdollShortcutModeButton != null)
        {
            string mode = PlayerVisualOptions.PaperdollShortcutMode == 0 ? "Off" :
                PlayerVisualOptions.PaperdollShortcutMode == 1 ? "Hold" : "Toggle";
            SetButtonText(paperdollShortcutModeButton, "Paperdoll shortcut: " + mode);
        }
        if (paperdollShortcutKeyButton != null)
        {
            string label = capturingPaperdollShortcut ? "Press an unused keyboard key..." :
                "Paperdoll key: " + PlayerVisualOptions.PaperdollShortcutKey;
            if (!string.IsNullOrEmpty(shortcutCaptureNotice)) label = shortcutCaptureNotice;
            SetButtonText(paperdollShortcutKeyButton, label);
        }

    }

    // Poll during paused gameplay as a normal Unity Update so a short key press
    // can't be missed by the slower menu refresh coroutine.
    void Update()
    {
        if (!capturingPaperdollShortcut) return;
        if (paperdollSettingsPanel == null || !paperdollSettingsPanel.activeInHierarchy ||
            canvas == null || !canvas.enabled)
        {
            capturingPaperdollShortcut = false;
            shortcutCaptureNotice = null;
            return;
        }
        if (Input.GetKeyDown(KeyCode.Escape))
        {
            capturingPaperdollShortcut = false;
            shortcutCaptureNotice = null;
            RefreshPaperdollDisplaySetting();
            return;
        }
        if (!Input.anyKeyDown) return;
        foreach (KeyCode key in System.Enum.GetValues(typeof(KeyCode)))
        {
            if (!PlayerVisualOptions.AllowedKey(key) || !Input.GetKeyDown(key)) continue;
            string conflict = PlayerVisualOptions.KeyConflict(key);
            if (conflict != null)
                shortcutCaptureNotice = key + " is used; try another key";
            else
            {
                PlayerVisualOptions.PaperdollShortcutKey = key;
                capturingPaperdollShortcut = false;
                shortcutCaptureNotice = null;
            }
            RefreshPaperdollDisplaySetting();
            return;
        }
    }

    GameObject GalleryButton(Transform parent, string label, float x, float y, float width,
        UnityEngine.Events.UnityAction click)
    {
        GameObject button = CreateAppearanceOptionButton(parent, label, label, y, click);
        RectTransform rect = button.GetComponent<RectTransform>();
        rect.anchoredPosition = new Vector2(x, y);
        rect.sizeDelta = new Vector2(width, 42);
        return button;
    }

    void BuildOwnSpriteGallery()
    {
        RectTransform panel = SettingsRect("Your character appearance", canvas.transform,
            new Vector2(OwnAppearanceWidth, OwnAppearanceFullHeight), Vector2.zero);
        panel.anchorMin = panel.anchorMax = panel.pivot = new Vector2(0.5f, 0.5f);
        panel.gameObject.AddComponent<UnityEngine.UI.Image>().color = new Color(.08f,.08f,.08f,.98f);
        ownSpriteGalleryPanel = panel.gameObject;
        galleryHeading = SettingsText(panel, "Your character", new Vector2(700,35), new Vector2(0,-12), 24);
        galleryDescription = SettingsText(panel, "Choose the sprite others see (your actual class and gear are unchanged).",
            new Vector2(470,38),new Vector2(-125,-48),15);
        ownSpriteModeButton = GalleryButton(panel, "Sprite: Class sprite", -245,-91,240, () =>
        {
            if (gallerySkinOnly) return;
            PlayerVisualOptions.UseCustomSprite = !PlayerVisualOptions.UseCustomSprite;
            galleryDyeGroup = 0;
            RefreshOwnSpriteGallery();
        });
        galleryGenderButton = GalleryButton(panel, "Art gender: Character", -4,-91,220, () =>
        {
            PlayerVisualOptions.GenderMode = (PlayerVisualOptions.GenderMode + 1) % 3;
            RefreshOwnSpriteGallery();
        });
        galleryHeadCaption = SettingsText(panel, "Face preview", new Vector2(220,25), new Vector2(250,-50), 16);
        galleryHeadCaption.alignment = TextAnchor.MiddleCenter;
        galleryHeadPreview = SettingsRect("Zoomed sprite head", panel,
            new Vector2(130,115), new Vector2(250,-80)).gameObject.AddComponent<RawImage>();
        galleryHeadPreview.raycastTarget = false;
        ownFaceButton = GalleryButton(panel, "Face: Original", 250,-207,220, () =>
        {
            if (gallerySkinOnly) return;
            PlayerVisualOptions.UseCharacterFace = !PlayerVisualOptions.UseCharacterFace;
            RefreshOwnSpriteGallery();
        });
        galleryFaceDescription = SettingsText(panel, "", new Vector2(222,66), new Vector2(250,-251), 15);
        gallerySkinDescription = SettingsText(panel, "", new Vector2(350,74), new Vector2(140,-255), 15);
        ownSkinButton = GalleryButton(panel, "Skin color: Original...", 250,-326,220, OpenSkinColorGallery);

        string[] skinModes = { "Original", "Character race", "Custom color" };
        for (int i = 0; i < skinModes.Length; i++)
        {
            int mode = i;
            gallerySkinModeButtons[i] = GalleryButton(panel, skinModes[i], 145,-92-i*53,340, () =>
            {
                if (!gallerySkinOnly) return;
                PlayerVisualOptions.SkinMode = mode;
                RefreshOwnSpriteGallery();
            });
        }

        for (int i = 0; i < PlayerVisualOptions.FamilyCount; i++)
        {
            int index = i;
            RectTransform card = SettingsRect("Sprite " + PlayerVisualOptions.FamilyNames[i], panel,
                new Vector2(112,118), new Vector2(-300 + (i % 4) * 120, -140 - (i / 4) * 124));
            var background = card.gameObject.AddComponent<UnityEngine.UI.Image>();
            var button = card.gameObject.AddComponent<UnityEngine.UI.Button>();
            button.targetGraphic = background;
            button.onClick.AddListener(() =>
            {
                if (gallerySkinOnly || (galleryClassMode && !PlayerVisualOptions.IsCustomClass)) return;
                if (galleryClassMode) PlayerVisualOptions.CustomClassFamily = index;
                else PlayerVisualOptions.Family = index;
                RefreshOwnSpriteGallery();
            });
            ownSpriteCardBackgrounds.Add(background);
            var preview = SettingsRect("Front artwork",card,new Vector2(92,84), new Vector2(0,-5))
                .gameObject.AddComponent<RawImage>();
            preview.raycastTarget = false;
            ownSpritePreviews.Add(preview);
            Text label = SettingsText(card,PlayerVisualOptions.FamilyNames[i],
                new Vector2(112,28),new Vector2(0,-89),15);
            label.alignment = TextAnchor.MiddleCenter;
            ownSpriteCardLabels.Add(label);
        }

        // The wheel edits either of the two cloth palette masks. Presets and
        // independent brightness/strength controls include black/brown/white.
        galleryColorWheel = SettingsRect("Hue and saturation wheel",panel,new Vector2(160,160),
            new Vector2(-260,-398)).gameObject.AddComponent<RawImage>();
        var wheel = galleryColorWheel.rectTransform;
        galleryWheelIndicator = SettingsRect("Selected color",wheel,new Vector2(10,10),Vector2.zero);
        var indicator = galleryWheelIndicator.gameObject.AddComponent<UnityEngine.UI.Image>();
        indicator.color = Color.white;
        indicator.raycastTarget = false;
        EventTrigger trigger = wheel.gameObject.AddComponent<EventTrigger>();
        trigger.triggers = new List<EventTrigger.Entry>();
        foreach (EventTriggerType type in new[] { EventTriggerType.PointerDown, EventTriggerType.Drag })
        {
            var entry = new EventTrigger.Entry { eventID = type };
            entry.callback.AddListener(data => PickGalleryColor(data as PointerEventData));
            trigger.triggers.Add(entry);
        }
        galleryDyeGroupButton = GalleryButton(panel,"Color 1 *", -70,-391,108, () =>
        {
            galleryDyeGroup = 0;
            RefreshOwnSpriteGallery();
        });
        galleryDyeGroupButton.GetComponent<RectTransform>().sizeDelta = new Vector2(108,34);
        gallerySecondDyeGroupButton = GalleryButton(panel,"Color 2", 45,-391,108, () =>
        {
            galleryDyeGroup = 1;
            RefreshOwnSpriteGallery();
        });
        gallerySecondDyeGroupButton.GetComponent<RectTransform>().sizeDelta = new Vector2(108,34);
        galleryMetalDyeGroupButton=GalleryButton(panel,"Color 3",162,-391,116,() =>
        {
            galleryDyeGroup=2;
            RefreshOwnSpriteGallery();
        });
        galleryMetalDyeGroupButton.GetComponent<RectTransform>().sizeDelta=new Vector2(116,34);
        galleryTintButton = GalleryButton(panel,"Color 1: Off", 45,-429,340, () =>
        {
            if (gallerySkinOnly || galleryClassMode) return;
            PlayerVisualOptions.SetDyeEnabled(galleryDyeGroup, !PlayerVisualOptions.DyeEnabled(galleryDyeGroup));
            RefreshOwnSpriteGallery();
        });
        galleryTintButton.GetComponent<RectTransform>().sizeDelta = new Vector2(340,34);
        galleryDyeSwatch = SettingsRect("Dye color swatch", panel, new Vector2(28,24),
            new Vector2(-140,-470)).gameObject.AddComponent<UnityEngine.UI.Image>();
        galleryDyeSwatch.raycastTarget = false;
        galleryValueInfo = SettingsText(panel,"Brightness: 100%",new Vector2(160,25),new Vector2(-20,-470),15);
        galleryTintValueSlider = CreateAdvancedRespawnSlider(panel,"Dye brightness",0,100,-470,value =>
        {
            if (updatingGalleryControls || !GalleryColorToolsAvailable()) return;
            Color.RGBToHSV(PlayerVisualOptions.DyeColor(galleryDyeGroup),out float h,out float sat,out float oldValue);
            if (oldValue <= 0f) { h = galleryLastHue[galleryDyeGroup]; sat = galleryLastSaturation[galleryDyeGroup]; }
            PlayerVisualOptions.SetDyeColor(galleryDyeGroup,Color.HSVToRGB(h,sat,value / 100f));
            RefreshOwnSpriteGallery();
        });
        galleryStrengthInfo = SettingsText(panel,"Strength: 100%",new Vector2(180,25),new Vector2(-25,-505),16);
        galleryTintStrengthSlider = CreateAdvancedRespawnSlider(panel,"Dye strength",0,15,-505,value =>
        {
            if (updatingGalleryControls || !GalleryColorToolsAvailable()) return;
            PlayerVisualOptions.SetDyeStrength(galleryDyeGroup,value / 15f);
            RefreshOwnSpriteGallery();
        });

        // Common color swatches, including low-brightness shades that are
        // awkward to select directly with a hue/saturation wheel.
        string[] names = { "Black", "Gray", "White", "Brown", "Red", "Orange",
                           "Yellow", "Green", "Cyan", "Blue", "Purple", "Pink" };
        Color32[] colors = {
            new Color32(0,0,0,255), new Color32(128,128,128,255),
            new Color32(255,255,255,255), new Color32(117,73,39,255),
            new Color32(220,35,35,255), new Color32(245,128,30,255),
            new Color32(245,222,45,255), new Color32(48,170,64,255),
            new Color32(35,205,215,255), new Color32(45,93,220,255),
            new Color32(142,62,185,255), new Color32(236,118,169,255)
        };
        for (int i = 0; i < names.Length; i++)
        {
            Color preset = colors[i];
            RectTransform swatch = SettingsRect("Preset " + names[i], panel,
                new Vector2(52,27), new Vector2(-95 + 56 * (i % 6),-540 - 31 * (i / 6)));
            var swatchImage = swatch.gameObject.AddComponent<UnityEngine.UI.Image>();
            swatchImage.color = preset;
            var button = swatch.gameObject.AddComponent<UnityEngine.UI.Button>();
            button.targetGraphic = swatchImage;
            button.onClick.AddListener(() =>
            {
                if (!GalleryColorToolsAvailable()) return;
                PlayerVisualOptions.SetDyeColor(galleryDyeGroup,preset);
                PlayerVisualOptions.SetDyeStrength(galleryDyeGroup,1f);
                RefreshOwnSpriteGallery();
            });
            Text label = SettingsText(swatch,names[i],new Vector2(52,27),Vector2.zero,13);
            label.alignment = TextAnchor.MiddleCenter;
            label.color = (.299f * preset.r + .587f * preset.g + .114f * preset.b) > .53f
                ? Color.black : Color.white;
            galleryPresetButtons.Add(swatch.gameObject);
        }
        galleryResetColorButton = GalleryButton(panel,"Reset colors", -260,-577,150, () =>
        {
            if (!GalleryColorToolsAvailable()) return;
            if(galleryDyeGroup==3)PlayerVisualOptions.ResetSkin();
            else PlayerVisualOptions.ResetDyes();
            RefreshOwnSpriteGallery();
        });
        galleryResetColorButton.GetComponent<RectTransform>().sizeDelta = new Vector2(150,31);
        string[] metalNames={"Silver","Gold","Dark steel","Daedric"};
        Color32[] metalColors={
            new Color32(160,166,178,255),new Color32(190,132,34,255),
            new Color32(38,42,51,255),new Color32(125,18,24,255)
        };
        for(int i=0;i<metalNames.Length;i++)
        {
            Color preset=metalColors[i];
            GameObject button=GalleryButton(panel,metalNames[i],-95+i*87,-602,83,() =>
            {
                if (gallerySkinOnly || galleryClassMode || galleryDyeGroup != 2) return;
                PlayerVisualOptions.SetDyeColor(2,preset);
                PlayerVisualOptions.SetDyeStrength(2,1f);
                RefreshOwnSpriteGallery();
            });
            button.GetComponent<RectTransform>().sizeDelta=new Vector2(83,31);
            galleryMetalPresetButtons.Add(button);
        }
        galleryTintInfo = SettingsText(panel,"",new Vector2(710,25),new Vector2(0,-638),15);
        galleryBackButton = GalleryButton(panel,"Back",0,-668,190,CloseOwnSpriteGallery);
        ownSpriteGalleryPanel.SetActive(false);
    }

    readonly float[] galleryLastHue = new float[4];
    readonly float[] galleryLastSaturation = new float[4];
    void OpenOwnSpriteGallery()
    {
        galleryReturnClothGroup = 0;
        OpenOwnSpriteGalleryCore(false);
    }

    void OpenSkinColorGallery()
    {
        galleryReturnClothGroup = Mathf.Clamp(galleryDyeGroup, 0, 2);
        OpenOwnSpriteGalleryCore(true);
    }

    bool GalleryColorToolsAvailable()
    {
        return ownSpriteGalleryPanel != null && ownSpriteGalleryPanel.activeSelf &&
            (gallerySkinOnly ? PlayerVisualOptions.SkinMode == 2 : !galleryClassMode);
    }

    void UpdateOwnGalleryControls()
    {
        bool own = !gallerySkinOnly;
        bool clothTools = own && !galleryClassMode;
        bool colorTools = GalleryColorToolsAvailable();
        galleryHeading.text = own ? "Your character" : "Skin color";
        galleryDescription.rectTransform.sizeDelta = own ? new Vector2(470,38) : new Vector2(700,38);
        galleryDescription.rectTransform.anchoredPosition = own ? new Vector2(-125,-48) : new Vector2(0,-48);
        galleryDescription.text = own ? "Choose the sprite others see (your actual class and gear are unchanged)." :
            "Choose how exposed skin on your sprite is colored. This does not change your character's race.";
        ownSpriteModeButton.SetActive(own);
        galleryGenderButton.SetActive(clothTools);
        galleryHeadCaption.gameObject.SetActive(own);
        galleryHeadPreview.gameObject.SetActive(own);
        ownFaceButton.SetActive(own);
        galleryFaceDescription.gameObject.SetActive(own);
        ownSkinButton.SetActive(own);
        gallerySkinDescription.gameObject.SetActive(!own);
        string[] modes = { "Original", "Character race", "Custom color" };
        int skinMode = PlayerVisualOptions.SkinMode;
        for (int i = 0; i < gallerySkinModeButtons.Length; i++)
        {
            gallerySkinModeButtons[i].SetActive(!own);
            SetButtonText(gallerySkinModeButtons[i], modes[i] + (skinMode == i ? "  *" : ""));
        }
        gallerySkinDescription.text = skinMode == 0 ? "Original: keeps the sprite's original skin tone." :
            skinMode == 1 ? "Character race: applies a preset skin tone based on your character's race." :
            "Custom color: choose your own color, brightness and strength below.";
        SetButtonText(ownSkinButton, "Skin color: " + modes[skinMode] + "...");
        SetButtonText(ownSpriteModeButton, galleryClassMode ? "Sprite: Class sprite" : "Sprite: Custom sprite");
        SetButtonText(ownFaceButton, PlayerVisualOptions.UseCharacterFace ? "Face: Character" : "Face: Original");
        galleryFaceDescription.text = PlayerVisualOptions.UseCharacterFace
            ? "Uses your character portrait under the sprite's hood or helmet in supported poses."
            : "Keeps the face drawn on the original sprite.";
        galleryTintButton.SetActive(clothTools);
        galleryDyeGroupButton.SetActive(clothTools);
        gallerySecondDyeGroupButton.SetActive(clothTools);
        galleryMetalDyeGroupButton.SetActive(clothTools);
        galleryDyeSwatch.gameObject.SetActive(colorTools);
        foreach (GameObject button in galleryPresetButtons) button.SetActive(colorTools);
        galleryColorWheel.gameObject.SetActive(colorTools);
        galleryValueInfo.gameObject.SetActive(colorTools);
        galleryTintValueSlider.gameObject.SetActive(colorTools);
        galleryStrengthInfo.gameObject.SetActive(colorTools);
        galleryTintStrengthSlider.gameObject.SetActive(colorTools);
        galleryResetColorButton.SetActive(colorTools);
        foreach (GameObject button in galleryMetalPresetButtons)
            button.SetActive(clothTools && galleryDyeGroup == 2);

        // Collapse the unused lower controls instead of leaving a tall empty page.
        float height = colorTools ? OwnAppearanceFullHeight : own ? 480f : 445f;
        ownSpriteGalleryPanel.GetComponent<RectTransform>().sizeDelta = new Vector2(OwnAppearanceWidth,height);
        galleryTintInfo.rectTransform.anchoredPosition = new Vector2(0, colorTools ? -638f : own ? -390f : -357f);
        galleryBackButton.GetComponent<RectTransform>().anchoredPosition =
            new Vector2(0, colorTools ? -668f : own ? -427f : -390f);
        SetButtonText(galleryBackButton, own ? "Back" : "Back to character");
        ScaleOptionsPage(ownSpriteGalleryPanel, OwnAppearanceWidth, height);
    }

    void OpenOwnSpriteGalleryCore(bool skinOnly)
    {
        if (ownSpriteGalleryPanel == null || existingOptionsPanel == null) return;
        galleryClassMode = !PlayerVisualOptions.UseCustomSprite;
        gallerySkinOnly = skinOnly;
        galleryDyeGroup = skinOnly ? 3 : galleryReturnClothGroup;
        capturingPaperdollShortcut = false;
        shortcutCaptureNotice = null;
        existingOptionsPanel.SetActive(false);
        if (paperdollSettingsPanel != null) paperdollSettingsPanel.SetActive(false);
        ownSpriteGalleryPanel.SetActive(true);
        if (galleryWheelTexture == null)
        {
            const int size = 128;
            galleryWheelTexture = new Texture2D(size,size,TextureFormat.RGBA32,false);
            galleryWheelTexture.wrapMode = TextureWrapMode.Clamp;
            Color32[] pixels = new Color32[size*size];
            for (int y=0;y<size;y++) for (int x=0;x<size;x++)
            {
                float dx = (x + .5f) * 2f / size - 1f;
                float dy = (y + .5f) * 2f / size - 1f;
                float sat = Mathf.Sqrt(dx*dx+dy*dy);
                pixels[y*size+x] = sat > 1f ? new Color32(0,0,0,0) :
                    (Color32)Color.HSVToRGB(Mathf.Repeat(Mathf.Atan2(dy,dx)/(2f*Mathf.PI),1f),sat,1f);
            }
            galleryWheelTexture.SetPixels32(pixels);
            galleryWheelTexture.Apply(false,true);
            galleryColorWheel.texture = galleryWheelTexture;
        }
        RefreshOwnSpriteGallery();
        ScaleOptionsPage(ownSpriteGalleryPanel, OwnAppearanceWidth,
            ownSpriteGalleryPanel.GetComponent<RectTransform>().sizeDelta.y);
    }

    void CloseOwnSpriteGallery()
    {
        PlayerPrefs.Save();
        if (gallerySkinOnly)
        {
            OpenOwnSpriteGalleryCore(false);
            return;
        }
        ClosePaperdollSettings();
    }

    Texture2D GetSpritePreview(int index,int gender)
    {
        int key = index * 2 + gender;
        Texture2D texture;
        if (ownSpritePreviewCache.TryGetValue(key,out texture)) return texture;
        try
        {
            if (DaggerfallUnity.Instance == null || !DaggerfallUnity.Instance.IsReady) return null;
            MobileEnemy enemy;
            if (!GameObjectHelper.EnemyDict.TryGetValue((int)PlayerVisualOptions.TypeForFamily(index), out enemy))
                return null;
            int archive = gender == 0 ? enemy.MaleTexture : enemy.FemaleTexture;
            int record = enemy.HasIdle ? 15 : 0;
            // Same archive as the real mobile. Respect loose/asset-bundle
            // texture replacement and only destroy textures explicitly owned by us.
            // The mobile loader recognizes replacement archives by record 0/frame 0.
            // Remember that too, even if the front pose itself falls back to vanilla.
            Texture2D modFirstFrame;
            if (DaggerfallUnity.Settings.AssetInjection &&
                (TextureReplacement.TextureExistsAmongLooseFiles(archive,0,0) ||
                 (ModManager.Instance && ModManager.Instance.TryGetAsset(
                    TextureReplacement.GetName(archive,0,0), false, out modFirstFrame))))
                importedSpritePreviews.Add(key);
            if (TextureReplacement.TryImportTextureFromLooseFiles(archive,record,0,TextureMap.Albedo,true,out texture))
            {
                importedSpritePreviews.Add(key);
                ownedSpritePreviewTextures.Add(texture);
            }
            else if (TextureReplacement.TryImportTexture(archive,record,0,TextureMap.Albedo,true,out texture))
                importedSpritePreviews.Add(key);
            else
            {
                ImageData data = ImageReader.GetImageData(TextureFile.IndexToFileName(archive),record,0,true,false);
                var colors = ImageReader.GetColors(data);
                if (colors != null)
                {
                    texture = ImageReader.GetTexture(colors,data.width,data.height);
                    ownedSpritePreviewTextures.Add(texture);
                }
            }
            if (texture != null && !importedSpritePreviews.Contains(key)) texture.filterMode = FilterMode.Point;
            ownSpritePreviewCache[key] = texture;
            return texture;
        }
        catch (System.Exception ex)
        {
            Debug.LogWarning("[PlayerAppearance] Sprite preview unavailable: " + ex.Message);
            ownSpritePreviewCache[key] = null;
            return null;
        }
    }

    int CurrentPreviewFamily(int gender)
    {
        if(PlayerVisualOptions.UseCustomSprite)return PlayerVisualOptions.Family;
        if(PlayerVisualOptions.IsCustomClass)return PlayerVisualOptions.CustomClassFamily;
        var entity=GameManager.HasInstance?GameManager.Instance.PlayerEntity:null;
        MobileEnemy actual;
        if(entity!=null && entity.Career!=null &&
           GameObjectHelper.EnemyDict.TryGetValue((int)SpriteMultiplayer.GetCorrectType(entity.Career.Name),out actual))
        {
            int archive=PlayerSpriteDye.ArchiveFor(actual,gender);
            for(int i=0;i<PlayerVisualOptions.FamilyCount;i++)
            {
                MobileEnemy candidate;
                if(GameObjectHelper.EnemyDict.TryGetValue((int)PlayerVisualOptions.TypeForFamily(i),out candidate) &&
                   PlayerSpriteDye.ArchiveFor(candidate,gender)==archive)return i;
            }
        }
        return 4;
    }

    void RefreshOwnSpriteGallery()
    {
        if (ownSpriteGalleryPanel == null || !ownSpriteGalleryPanel.activeSelf) return;
        galleryClassMode = !PlayerVisualOptions.UseCustomSprite;
        UpdateOwnGalleryControls();
        int gender = galleryClassMode
            ? (GameManager.HasInstance && GameManager.Instance.PlayerEntity != null &&
               GameManager.Instance.PlayerEntity.Gender == DaggerfallWorkshop.Game.Entity.Genders.Female ? 1 : 0)
            : PlayerVisualOptions.PreviewGender;
        int selectedFamily = CurrentPreviewFamily(gender);
        bool showAll = !gallerySkinOnly && (!galleryClassMode || PlayerVisualOptions.IsCustomClass);
        string genderName = PlayerVisualOptions.GenderMode == 0 ? "Character" :
            PlayerVisualOptions.GenderMode == 1 ? "Male" : "Female";
        SetButtonText(galleryGenderButton,"Art gender: " + genderName);
        SetButtonText(galleryDyeGroupButton,galleryDyeGroup == 0 ? "Color 1 *" : "Color 1");
        SetButtonText(gallerySecondDyeGroupButton,galleryDyeGroup == 1 ? "Color 2 *" : "Color 2");
        SetButtonText(galleryMetalDyeGroupButton,galleryDyeGroup==2?"Color 3 *":"Color 3");
        SetButtonText(galleryResetColorButton,galleryDyeGroup==3?"Reset skin":"Reset colors");
        if(galleryDyeGroup==3)
            SetButtonText(galleryTintButton,"Skin: "+(PlayerVisualOptions.SkinMode==0?"Original":
                PlayerVisualOptions.SkinMode==1?"Character race":"Custom color"));
        else SetButtonText(galleryTintButton,(galleryDyeGroup==2?"Color 3 (Metal)":"Color "+(galleryDyeGroup+1)) + ": " +
            (PlayerVisualOptions.DyeEnabled(galleryDyeGroup) ? "On" : "Off"));
        ulong visual = galleryClassMode ? 0UL : PlayerVisualOptions.PackedVisual;
        uint metalVisual=galleryClassMode ? 0u : PlayerVisualOptions.PackedMetalVisual;
        // Ignore the selected family/gender bits when deciding whether colors changed.
        ulong dyeVisual = visual & ~63UL;
        bool faceEnabled=PlayerVisualOptions.UseCharacterFace;
        string portraitArchive=null;
        int portraitIndex=-1;
        if (faceEnabled) PlayerSpriteFace.LocalIdentity(out portraitArchive,out portraitIndex);
        bool faceChanged=faceEnabled!=galleryLastFaceEnabled ||
            portraitArchive!=galleryFaceArchive || portraitIndex!=galleryFaceIndex;
        if (faceChanged)
        {
            galleryPortrait=faceEnabled ? PlayerSpriteFace.Load(portraitArchive,portraitIndex) : null;
            galleryStockPortrait=faceEnabled ? PlayerSpriteFace.LoadStock(portraitArchive,portraitIndex) : null;
            galleryFaceArchive=portraitArchive; galleryFaceIndex=portraitIndex;
            galleryLastFaceEnabled=faceEnabled;
        }
        bool skinEnabled=PlayerVisualOptions.UseCharacterSkin;
        int localRace=PlayerSpriteSkin.LocalRace();
        uint customSkin=PlayerVisualOptions.PackedCustomSkinVisual;
        float skinStrength=customSkin==0?1f:PlayerVisualOptions.VisualSkinStrength(customSkin);
        bool skinChanged=gallerySkinEnabled!=skinEnabled || gallerySkinRace!=localRace ||
            galleryLastCustomSkinVisual!=customSkin;
        galleryLastCustomSkinVisual=customSkin;
        gallerySkinEnabled=skinEnabled;gallerySkinRace=localRace;
        bool dyeChanged = galleryLastDyeVisual != dyeVisual || galleryLastMetalVisual!=metalVisual || galleryPreviewGender != gender || faceChanged || skinChanged;
        for (int i=0;i<ownSpritePreviews.Count;i++)
        {
            RawImage image = ownSpritePreviews[i];
            var card=ownSpriteCardBackgrounds[i];
            bool show = showAll || i == selectedFamily;
            card.gameObject.SetActive(show);
            card.GetComponent<UnityEngine.UI.Button>().interactable = showAll;
            card.GetComponent<UnityEngine.UI.Button>().transition = showAll ?
                UnityEngine.UI.Selectable.Transition.ColorTint : UnityEngine.UI.Selectable.Transition.None;
            card.rectTransform.sizeDelta = showAll ? new Vector2(112,118) :
                gallerySkinOnly ? new Vector2(220,268) : new Vector2(220,240);
            card.rectTransform.anchoredPosition = showAll ?
                new Vector2(-300+(i%4)*120,-140-(i/4)*124) :
                gallerySkinOnly ? new Vector2(-180,-86) : new Vector2(-125,-140);
            ownSpriteCardLabels[i].rectTransform.anchoredPosition = showAll ? new Vector2(0,-89) :
                gallerySkinOnly ? new Vector2(0,-232) : new Vector2(0,-208);
            ownSpriteCardLabels[i].rectTransform.sizeDelta=showAll ? new Vector2(112,28) : new Vector2(220,28);
            if(!show)
            {
                // Inactive cards must regenerate when reopening the sprite gallery.
                image.texture=null;
                continue;
            }
            if (dyeChanged || image.texture == null)
            {
                int key = i * 2 + gender;
                Texture2D original = GetSpritePreview(i,gender);
                Texture2D texture = original;
                // Preview the accessible replacement frame with the same
                // guarded projection. VE's runtime variant loader can choose
                // different art; no mod-specific assets are loaded here.
                MobileEnemy previewEnemy;
                bool knownEnemy=GameObjectHelper.EnemyDict.TryGetValue((int)PlayerVisualOptions.TypeForFamily(i),out previewEnemy);
                int previewArchive=knownEnemy ? PlayerSpriteDye.ArchiveFor(previewEnemy,gender) : -1;
                Color32? skinTone=skinEnabled && PlayerSpriteSkin.Supports(previewArchive) ?
                    PlayerSpriteSkin.ResolveTone(skinEnabled,localRace,customSkin) : null;
                if (original != null && importedSpritePreviews.Contains(key) &&
                    (PlayerVisualOptions.HasAnyDye(visual) || metalVisual!=0 || skinTone.HasValue || galleryStockPortrait!=null) &&
                    (long)original.width * original.height <= 2L * 1024 * 1024)
                {
                    try
                    {
                        Color32[] pixels=PlayerSpriteDye.ReadPixels(original);
                        bool extra=metalVisual!=0||skinTone.HasValue||galleryStockPortrait!=null;
                        Color32[] source=extra?(Color32[])pixels.Clone():null;
                        int green, teal;
                        PlayerSpriteImportedMasks.PreparedFrame prepared=null;
                        if(knownEnemy)prepared=galleryImportedMasks.PrepareFrameForTexture(previewArchive,
                            previewEnemy.HasIdle?15:0,0,original.width,original.height,false);
                        int n=PlayerSpriteDye.RecolorImportedCloth(pixels,original.width,original.height,visual,out green,out teal,previewArchive,false,prepared);
                        if(extra && knownEnemy)
                        {
                            try
                            {
                                n+=galleryImportedMasks.Composite(source,pixels,original.width,original.height,
                                    previewArchive,previewEnemy.HasIdle?15:0,0,metalVisual,skinTone,skinStrength,
                                    galleryStockPortrait,false).Count;
                            }
                            catch (System.Exception ex)
                            {
                                System.Array.Copy(source,pixels,source.Length);
                                n=PlayerSpriteDye.RecolorImportedCloth(pixels,original.width,original.height,visual,out green,out teal,previewArchive,false,prepared);
                                Debug.LogWarning("[PlayerAppearance] Imported mask preview skipped: "+ex.Message);
                            }
                        }
                        if(n>0)
                        {
                            Texture2D dyed;
                            dyedSpritePreviews.TryGetValue(key,out dyed);
                            if(dyed==null)
                            {
                                dyed=new Texture2D(original.width,original.height,TextureFormat.RGBA32,false,false);
                                dyed.name=original.name+" (Co-op appearance preview)";
                                dyed.filterMode=original.filterMode;
                                dyed.wrapMode=original.wrapMode;
                                dyedSpritePreviews[key]=dyed;
                            }
                            dyed.SetPixels32(pixels);
                            dyed.Apply(false,false);
                            texture=dyed;
                        }
                    }
                    catch(System.Exception ex)
                    {
                        Debug.LogWarning("[PlayerAppearance] Imported dye preview skipped: "+ex.Message);
                    }
                }
                else if (original != null && !importedSpritePreviews.Contains(key) && (PlayerVisualOptions.HasAnyDye(visual) || galleryPortrait!=null || skinTone.HasValue || metalVisual!=0))
                {
                    try
                    {
                        PlayerSpriteDye.Mask mask;
                        if (!previewDyeMasks.TryGetValue(key,out mask))
                        {
                            MobileEnemy enemy;
                            if (GameObjectHelper.EnemyDict.TryGetValue((int)PlayerVisualOptions.TypeForFamily(i),out enemy))
                                mask = PlayerSpriteDye.CreateMask(original,PlayerSpriteDye.ArchiveFor(enemy,gender),enemy.HasIdle ? 15 : 0);
                            previewDyeMasks[key] = mask;
                        }
                        if (mask != null && mask.HasPixels)
                        {
                            Texture2D dyed;
                            dyedSpritePreviews.TryGetValue(key,out dyed);
                            dyed = PlayerSpriteDye.Apply(mask,dyed,visual,galleryPortrait,skinTone,metalVisual,skinStrength);
                            if (dyed != null) { dyed.filterMode = FilterMode.Point; dyedSpritePreviews[key] = dyed; texture = dyed; }
                        }
                    }
                    catch (System.Exception ex)
                    {
                        Debug.LogWarning("[PlayerAppearance] Dye preview skipped: " + ex.Message);
                        previewDyeMasks[key] = null;
                    }
                }
                image.texture = texture;
                ownSpriteCardLabels[i].text = PlayerVisualOptions.FamilyNames[i] +
                    (texture == null ? " (missing)" : "");
            }
            if(image.texture!=null)
            {
                float scale = Mathf.Min((showAll ? 100f : 204f)/image.texture.width,
                    (showAll ? 82f : gallerySkinOnly ? 224f : 200f)/image.texture.height);
                image.rectTransform.sizeDelta=new Vector2(image.texture.width*scale,image.texture.height*scale);
            }
            image.color = Color.white;
            ownSpriteCardBackgrounds[i].color = i == selectedFamily
                ? new Color(.44f,.38f,.19f,1f) : new Color(.18f,.18f,.18f,1f);
        }
        RefreshGalleryHead(selectedFamily, gender);
        galleryLastDyeVisual = dyeVisual;
        galleryLastMetalVisual=metalVisual;
        galleryPreviewGender = gender;
        Color selected = PlayerVisualOptions.DyeColor(galleryDyeGroup);
        galleryDyeSwatch.color = selected;
        Color.RGBToHSV(selected,out float hue,out float saturation,out float value);
        if (value > 0f)
        {
            galleryLastHue[galleryDyeGroup] = hue;
            galleryLastSaturation[galleryDyeGroup] = saturation;
        }
        float angle = galleryLastHue[galleryDyeGroup] * 2f*Mathf.PI;
        galleryWheelIndicator.anchoredPosition = new Vector2(
            Mathf.Cos(angle)*galleryLastSaturation[galleryDyeGroup]*80f,
            -75f+Mathf.Sin(angle)*galleryLastSaturation[galleryDyeGroup]*80f);
        updatingGalleryControls = true;
        galleryTintValueSlider.value = Mathf.RoundToInt(value*100f);
        galleryTintStrengthSlider.value = Mathf.RoundToInt(PlayerVisualOptions.DyeStrength(galleryDyeGroup)*15f);
        updatingGalleryControls = false;
        galleryValueInfo.text = "Brightness: " + Mathf.RoundToInt(value*100f) + "%";
        galleryStrengthInfo.text = "Strength: " + Mathf.RoundToInt(PlayerVisualOptions.DyeStrength(galleryDyeGroup)*100f) + "%";
        bool imported = importedSpritePreviews.Contains(selectedFamily * 2 + gender);
        galleryTintInfo.text = "Selected: " + PlayerVisualOptions.FamilyNames[selectedFamily] +
            (gallerySkinOnly ? (imported?"  |  Replacement preview: approximate skin projection.":"  |  Skin applies to exposed skin only.") :
             galleryClassMode ? (PlayerVisualOptions.IsCustomClass ? "  |  Choose your custom class fallback (starts as Thief)." :
                "  |  Follows your class; uses stock clothing colors.") :
             imported ? "  |  Replacement preview: approximate dyes, skin and face." :
             "  |  Color 1/2: fabric. Color 3: metal armor (if present).");
    }

    void RefreshGalleryHead(int family, int gender)
    {
        if (gallerySkinOnly || galleryHeadPreview == null) return;
        Texture texture = ownSpritePreviews[family].texture;
        galleryHeadPreview.texture = null;
        galleryHeadPreview.enabled = false;
        galleryHeadCaption.text = "Face preview unavailable";
        // Normalize the head crop to the preview size rather than using
        // unscaled stock coordinates for a replacement.
        int key = family * 2 + gender;
        if (texture == null) return;
        MobileEnemy enemy;
        if (!GameObjectHelper.EnemyDict.TryGetValue((int)PlayerVisualOptions.TypeForFamily(family), out enemy)) return;
        int archive = PlayerSpriteDye.ArchiveFor(enemy, gender);
        var face = PlayerSpriteFaceMasks.Get(archive, enemy.HasIdle ? 15 : 0, 0);
        if(face==null)return;
        bool imported=importedSpritePreviews.Contains(key);
        if(!imported && (texture.width!=face.Width || texture.height!=face.Height))return;
        float sx=(float)texture.width/face.Width,sy=(float)texture.height/face.Height;
        if(imported && Mathf.Abs(sx-sy)>Mathf.Max(.065f*(sx+sy)*.5f,1.5f/Mathf.Min(face.Width,face.Height)))return;
        int x0=Mathf.Max(0,Mathf.FloorToInt((face.X-5)*sx));
        int y0=Mathf.Max(0,Mathf.FloorToInt((face.Y-8)*sy));
        int x1=Mathf.Min(texture.width,Mathf.CeilToInt((face.X+face.W+5)*sx));
        int y1=Mathf.Min(texture.height,Mathf.CeilToInt((face.Y+face.H+4)*sy));
        int w = x1-x0, h = y1-y0;
        if (w <= 0 || h <= 0) return;
        // Face mask coordinates are top-left; Unity RawImage UVs are bottom-left.
        galleryHeadPreview.uvRect = new Rect((float)x0/texture.width,
            1f-(float)y1/texture.height, (float)w/texture.width, (float)h/texture.height);
        float zoom = Mathf.Min(144f/w, 116f/h);
        float displayHeight = h*zoom;
        galleryHeadPreview.rectTransform.sizeDelta = new Vector2(w*zoom,displayHeight);
        galleryHeadPreview.rectTransform.anchoredPosition =
            new Vector2(250f,-80f-(116f-displayHeight)*.5f);
        galleryHeadPreview.texture = texture;
        galleryHeadPreview.enabled = true;
        galleryHeadCaption.text = imported ? "Replacement face preview" : "Face preview";
    }

    void PickGalleryColor(PointerEventData pointer)
    {
        if (pointer == null || galleryColorWheel == null || !GalleryColorToolsAvailable()) return;
        if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(galleryColorWheel.rectTransform,
            pointer.position,pointer.pressEventCamera,out Vector2 pt)) return;
        pt = new Vector2(pt.x / 80f,(pt.y+80f)/80f);
        galleryLastHue[galleryDyeGroup] = Mathf.Repeat(Mathf.Atan2(pt.y,pt.x)/(2f*Mathf.PI),1f);
        galleryLastSaturation[galleryDyeGroup] = Mathf.Clamp01(pt.magnitude);
        Color.RGBToHSV(PlayerVisualOptions.DyeColor(galleryDyeGroup),out float oldHue,out float oldSat,out float value);
        // Picking a hue after the black preset should visibly select that hue.
        if (value <= 0f) value = 1f;
        PlayerVisualOptions.SetDyeColor(galleryDyeGroup,Color.HSVToRGB(galleryLastHue[galleryDyeGroup],galleryLastSaturation[galleryDyeGroup],value));
        RefreshOwnSpriteGallery();
    }

    // The old prefab has a ContentSizeFitter on its vertical options group; as controls
    // were added it extended beyond the screen and cut off the time option. Centre the
    // group and bound its height to the canvas instead of relying on the old stretched
    // rect (+ a large negative SizeDelta) from the six-option layout.
    void FitOptionsPanelToCanvas()
    {
        if (existingOptionsPanel == null || canvas == null) return;
        RectTransform panel = existingOptionsPanel.GetComponent<RectTransform>();
        RectTransform available = canvas.GetComponent<RectTransform>();
        if (panel == null || available == null || available.rect.height <= 0f) return;

        var fitter = existingOptionsPanel.GetComponent<ContentSizeFitter>();
        if (fitter != null) fitter.enabled = false;
        panel.anchorMin = panel.anchorMax = new Vector2(0.5f, 0.5f);
        panel.pivot = new Vector2(0.5f, 0.5f);
        panel.anchoredPosition = Vector2.zero;
        float height = 0f;
        int visible = 0;
        var group = existingOptionsPanel.GetComponent<VerticalLayoutGroup>();
        for (int i = 0; i < panel.childCount; i++)
        {
            RectTransform child = panel.GetChild(i) as RectTransform;
            if (child == null || !child.gameObject.activeSelf) continue;
            float preferred = LayoutUtility.GetPreferredHeight(child);
            if (preferred <= 0f) preferred = Mathf.Abs(child.sizeDelta.y);
            height += Mathf.Max(30f, preferred);
            visible++;
        }
        if (group != null)
            height += group.padding.top + group.padding.bottom + Mathf.Max(0, visible - 1) * group.spacing;
        height = Mathf.Max(50f, height);
        panel.sizeDelta = new Vector2(panel.sizeDelta.x, height);
        float maxHeight = Mathf.Max(200f, available.rect.height - 85f);
        panel.localScale = Vector3.one * Mathf.Min(1f, maxHeight / height);
    }

    void OpenRespawnSettings()
    {
        if (respawnSettingsPanel == null || existingOptionsPanel == null) return;
        OptionsMultiplayer.EnsureLocalRespawnSettings();
        RefreshRespawnSettings();
        if (advancedRespawnSettingsPanel != null) advancedRespawnSettingsPanel.SetActive(false);
        existingOptionsPanel.SetActive(false);
        if (hostSettingsPanel != null) hostSettingsPanel.SetActive(false);
        respawnSettingsPanel.SetActive(true);
        respawnSettingsPanel.transform.SetAsLastSibling();
        ScaleOptionsPage(respawnSettingsPanel, 590f, 535f);
    }

    void RefreshRespawnSettings()
    {
        refreshingRespawnSettings = true;
        int[] values = { OptionsMultiplayer.reviveHoldSeconds, OptionsMultiplayer.manualRespawnSeconds,
            OptionsMultiplayer.reviveHealthPercent, OptionsMultiplayer.respawnHealthPercent,
            OptionsMultiplayer.reviveFatiguePercent, OptionsMultiplayer.respawnFatiguePercent };
        string[] names = { "Hold to revive", "Wait before self-respawn", "Revive health", "Respawn health", "Revive fatigue", "Respawn fatigue" };
        for (int i = 0; i < 6; i++)
        {
            respawnSliders[i].value = values[i];
            respawnValueLabels[i].text = names[i] + ": " + values[i] + (i < 2 ? " s" : "%");
        }
        respawnToggles[0].isOn = OptionsMultiplayer.respawnOutsideDungeon;
        respawnToggles[1].isOn = OptionsMultiplayer.partyTravelInsideDungeon;
        bool editable = CanEditRespawnSettings();
        if (respawnAccessLabel != null)
            respawnAccessLabel.text = editable
                ? "Host/default settings - applied to all players"
                : "Server settings (read-only for clients)";
        for (int i = 0; i < respawnSliders.Length; i++)
            if (respawnSliders[i] != null) respawnSliders[i].interactable = editable;
        for (int i = 0; i < respawnToggles.Length; i++)
            if (respawnToggles[i] != null) respawnToggles[i].interactable = editable;
        if (respawnDefaultsButton != null) respawnDefaultsButton.interactable = editable;
        refreshingRespawnSettings = false;
    }

    void ChangeRespawnSetting(int index, int value)
    {
        if (refreshingRespawnSettings || !CanEditRespawnSettings()) return;
        switch (index)
        {
            case 0: OptionsMultiplayer.reviveHoldSeconds = value; break;
            case 1: OptionsMultiplayer.manualRespawnSeconds = value; break;
            case 2: OptionsMultiplayer.reviveHealthPercent = value; break;
            case 3: OptionsMultiplayer.respawnHealthPercent = value; break;
            case 4: OptionsMultiplayer.reviveFatiguePercent = value; break;
            case 5: OptionsMultiplayer.respawnFatiguePercent = value; break;
        }
        PublishRespawnSettings();
    }

    void ChangeRespawnToggle(int index, bool value)
    {
        if (refreshingRespawnSettings || !CanEditRespawnSettings()) return;
        if (index == 0) OptionsMultiplayer.respawnOutsideDungeon = value;
        else OptionsMultiplayer.partyTravelInsideDungeon = value;
        PublishRespawnSettings();
    }

    void PublishRespawnSettings()
    {
        OptionsMultiplayer.SaveLocalRespawnSettings();
        RefreshRespawnSettings();
        RefreshAdvancedRespawnSettings();
        var local = PlayerMultiplayer.GetLocalPlayer();
        if (NetworkServer.active && local != null)
            local.rpcImportOptions(OptionsMultiplayer.Export());
    }

    // Advanced rules are a separate page to avoid overcrowding the original six
    // respawn/revive sliders and the two unrelated travel toggles.
    void BuildAdvancedRespawnSettings()
    {
        if (respawnSettingsPanel == null || canvas == null || options == null) return;
        GameObject launcher = CreateAppearanceOptionButton(respawnSettingsPanel.transform,
            "Advanced respawn launcher", "Advanced...", -13f, OpenAdvancedRespawnSettings);
        var launchRect = launcher.GetComponent<RectTransform>();
        launchRect.anchoredPosition = new Vector2(187f, -10f);
        launchRect.sizeDelta = new Vector2(157f, 35f);

        RectTransform panel = SettingsRect("Advanced respawn settings", canvas.transform,
            new Vector2(590f, 465f), Vector2.zero);
        panel.anchorMin = panel.anchorMax = panel.pivot = new Vector2(0.5f, 0.5f);
        panel.gameObject.AddComponent<UnityEngine.UI.Image>().color =
            new Color(0.08f, 0.08f, 0.08f, 0.98f);
        advancedRespawnSettingsPanel = panel.gameObject;
        SettingsText(panel, "Advanced respawn", new Vector2(520, 35), new Vector2(0, -12), 22);
        advancedWipeToggleButton = CreateAppearanceOptionButton(panel,
            "Require local party wipe", "Local group wipe: Off", -65f, () =>
            {
                if (!CanEditRespawnSettings()) return;
                OptionsMultiplayer.requireLocalGroupWipe = !OptionsMultiplayer.requireLocalGroupWipe;
                PublishRespawnSettings();
            });
        advancedSanctuaryToggleButton = CreateAppearanceOptionButton(panel,
            "Find nearest settlement", "Nearest settlement: Off", -116f, () =>
            {
                if (!CanEditRespawnSettings()) return;
                OptionsMultiplayer.nearestSanctuaryRespawn = !OptionsMultiplayer.nearestSanctuaryRespawn;
                PublishRespawnSettings();
            });
        advancedFeeToggleButton = CreateAppearanceOptionButton(panel,
            "Level based healing fee", "Healing fee: Off", -167f, () =>
            {
                if (!CanEditRespawnSettings()) return;
                OptionsMultiplayer.sanctuaryHealingFeeEnabled = !OptionsMultiplayer.sanctuaryHealingFeeEnabled;
                PublishRespawnSettings();
            });
        advancedGoldLabel = SettingsText(panel, "Gold / level: 100", new Vector2(230, 35),
            new Vector2(-95, -233), 17);
        advancedGoldSlider = CreateAdvancedRespawnSlider(panel, "Gold per level", 10, 1000,
            -230f, value =>
            {
                if (!CanEditRespawnSettings()) return;
                OptionsMultiplayer.sanctuaryGoldPerLevel = value;
                PublishRespawnSettings();
            });
        advancedRadiusLabel = SettingsText(panel, "Exterior wipe radius: 200 m", new Vector2(260, 35),
            new Vector2(-78, -286), 17);
        advancedRadiusSlider = CreateAdvancedRespawnSlider(panel, "Exterior wipe distance", 10, 500,
            -284f, value =>
            {
                if (!CanEditRespawnSettings()) return;
                OptionsMultiplayer.groupWipeExteriorRadiusMeters = value;
                PublishRespawnSettings();
            });
        SettingsText(panel, "Local wipe uses settlement respawn. Fees apply at temples, inns\nand graveyards. Unpaid recovery restores 10% health.",
            new Vector2(550, 52), new Vector2(0, -339), 14);
        GameObject back = CreateAppearanceOptionButton(panel,
            "Back to ordinary respawn settings", "Back", -404f, OpenRespawnSettings);
        back.GetComponent<RectTransform>().sizeDelta = new Vector2(145, 34);
        advancedRespawnSettingsPanel.SetActive(false);
        RefreshAdvancedRespawnSettings();
    }

    UnityEngine.UI.Slider CreateAdvancedRespawnSlider(Transform panel, string name,
        int min, int max, float y, UnityEngine.Events.UnityAction<int> onChanged)
    {
        var sliderRect = SettingsRect(name, panel, new Vector2(195, 25), new Vector2(170, y));
        var bg = sliderRect.gameObject.AddComponent<UnityEngine.UI.Image>();
        bg.color = new Color(0.23f, 0.23f, 0.23f);
        var slider = sliderRect.gameObject.AddComponent<UnityEngine.UI.Slider>();
        var handle = SettingsRect("Handle", sliderRect, new Vector2(14, 25), Vector2.zero);
        handle.anchorMin = new Vector2(0, 0);
        handle.anchorMax = new Vector2(0, 1);
        handle.pivot = new Vector2(0.5f, 0.5f);
        handle.sizeDelta = new Vector2(14, 0);
        var handleImage = handle.gameObject.AddComponent<UnityEngine.UI.Image>();
        handleImage.color = new Color(0.8f, 0.7f, 0.4f);
        slider.handleRect = handle;
        slider.targetGraphic = handleImage;
        slider.minValue = min;
        slider.maxValue = max;
        slider.wholeNumbers = true;
        slider.onValueChanged.AddListener(value => onChanged((int)value));
        return slider;
    }

    void OpenAdvancedRespawnSettings()
    {
        if (advancedRespawnSettingsPanel == null) return;
        OptionsMultiplayer.EnsureLocalRespawnSettings();
        RefreshAdvancedRespawnSettings();
        if (respawnSettingsPanel != null) respawnSettingsPanel.SetActive(false);
        advancedRespawnSettingsPanel.SetActive(true);
        advancedRespawnSettingsPanel.transform.SetAsLastSibling();
        ScaleOptionsPage(advancedRespawnSettingsPanel, 590f, 465f);
    }

    void RefreshAdvancedRespawnSettings()
    {
        if (advancedRespawnSettingsPanel == null) return;
        bool editable = CanEditRespawnSettings();
        if (advancedWipeToggleButton != null)
        {
            SetButtonText(advancedWipeToggleButton,
                "Local group wipe: " + (OptionsMultiplayer.requireLocalGroupWipe ? "On" : "Off"));
            advancedWipeToggleButton.GetComponent<UnityEngine.UI.Button>().interactable = editable;
        }
        if (advancedSanctuaryToggleButton != null)
        {
            SetButtonText(advancedSanctuaryToggleButton,
                "Nearest settlement: " + (OptionsMultiplayer.nearestSanctuaryRespawn ? "On" : "Off"));
            advancedSanctuaryToggleButton.GetComponent<UnityEngine.UI.Button>().interactable = editable;
        }
        if (advancedFeeToggleButton != null)
        {
            SetButtonText(advancedFeeToggleButton,
                "Healing fee: " + (OptionsMultiplayer.sanctuaryHealingFeeEnabled ? "On" : "Off"));
            advancedFeeToggleButton.GetComponent<UnityEngine.UI.Button>().interactable = editable;
        }
        if (advancedGoldSlider != null)
        {
            advancedGoldSlider.SetValueWithoutNotify(OptionsMultiplayer.sanctuaryGoldPerLevel);
            advancedGoldSlider.interactable = editable;
        }
        if (advancedRadiusSlider != null)
        {
            advancedRadiusSlider.SetValueWithoutNotify(OptionsMultiplayer.groupWipeExteriorRadiusMeters);
            advancedRadiusSlider.interactable = editable;
        }
        if (advancedGoldLabel != null)
            advancedGoldLabel.text = "Gold / level: " + OptionsMultiplayer.sanctuaryGoldPerLevel;
        if (advancedRadiusLabel != null)
            advancedRadiusLabel.text = "Exterior wipe radius: " + OptionsMultiplayer.groupWipeExteriorRadiusMeters + " m";
    }

    void ResolveConnectionManager()
    {
        if (connectionManager == null)
            connectionManager = FindObjectOfType<MultiplayerManager>();

        if (steamLobby == null && connectionManager != null)
            steamLobby = connectionManager.GetComponent<SteamLobby>();
    }

    void EnsurePartyButton()
    {
        if (party == null && stop != null)
        {
            party = Instantiate(stop, stop.transform.parent);
            party.name = "PartyButton";
            runtimePartyButtonCreated = true;
            PlaceCloneAfterSource(stop, party);
        }

        if (party == null || partyButtonWired)
            return;

        UnityEngine.UI.Button partyButton = party.GetComponent<UnityEngine.UI.Button>();
        if (partyButton != null)
        {
            if (runtimePartyButtonCreated)
                partyButton.onClick = new UnityEngine.UI.Button.ButtonClickedEvent();

            partyButton.onClick.AddListener(partyWindowButton);
            partyButtonWired = true;
        }

        SetButtonText(party, "Party");
        party.SetActive(PlayerMultiplayer.state != 0);
    }

    void EnsureConnectionModeButton()
    {
        if (connectionModeButton == null && host != null)
        {
            connectionModeButton = Instantiate(host, host.transform.parent);
            connectionModeButton.name = "ConnectionModeButton";
            runtimeModeButtonCreated = true;
            PlaceCloneAfterSource(host, connectionModeButton);
        }

        if (connectionModeButton == null || modeButtonWired)
            return;

        UnityEngine.UI.Button modeButton = connectionModeButton.GetComponent<UnityEngine.UI.Button>();
        if (modeButton != null)
        {
            if (runtimeModeButtonCreated)
                modeButton.onClick = new UnityEngine.UI.Button.ButtonClickedEvent();

            modeButton.onClick.AddListener(connectionModeButtonClicked);
            modeButtonWired = true;
        }

        UpdateConnectionModeButtonLabel();
    }

    void PlaceCloneAfterSource(GameObject source, GameObject clone)
    {
        if (source == null || clone == null)
            return;

        RectTransform sourceRect = source.GetComponent<RectTransform>();
        RectTransform cloneRect = clone.GetComponent<RectTransform>();
        HorizontalOrVerticalLayoutGroup layoutGroup = source.transform.parent != null
            ? source.transform.parent.GetComponent<HorizontalOrVerticalLayoutGroup>()
            : null;

        if (layoutGroup != null)
        {
            clone.transform.SetSiblingIndex(source.transform.GetSiblingIndex() + 1);
        }
        else if (sourceRect != null && cloneRect != null)
        {
            float spacing = Mathf.Max(6f, sourceRect.rect.width + 6f);
            cloneRect.anchoredPosition = sourceRect.anchoredPosition + new Vector2(spacing, 0f);
        }
    }

    void SetButtonText(GameObject buttonObject, string text)
    {
        if (buttonObject == null)
            return;

        Text[] labels = buttonObject.GetComponentsInChildren<Text>(true);
        for (int i = 0; i < labels.Length; i++)
            labels[i].text = text;
    }

    void UpdateConnectionModeButtonLabel()
    {
        if (connectionModeButton == null)
            return;

        bool directMode = connectionManager != null &&
            connectionManager.SelectedMode == MultiplayerManager.ConnectionMode.DirectIP;

        // Label is the other mode the button will switch to. The status text always
        // states which mode is currently selected.
        SetButtonText(connectionModeButton, directMode ? "Steam" : "Direct IP");
        var browser = connectionManager != null ? connectionManager.GetComponent<CoopServerBrowser>() : null;
        SetButtonText(host, browser != null && browser.Settings != null && browser.Settings.listed
            ? "Host publicly" : "Host privately");
    }

    bool isPauseMenu(UserInterfaceManager uiManager)
    {
        return uiManager.TopWindow != null &&
            uiManager.TopWindow.ToString() == "DaggerfallWorkshop.Game.UserInterfaceWindows.DaggerfallPauseOptionsWindow";
    }

    void setStatus()
    {
        string modeName = connectionManager != null
            ? connectionManager.GetActiveModeDisplayName()
            : "Unknown transport";

        if (NetworkClient.active && !NetworkClient.isConnected && !NetworkServer.active)
        {
            status.text = "Connecting — " + modeName;
            status.color = Color.yellow;
            return;
        }

        switch (PlayerMultiplayer.state)
        {
            case 0:
                if (NetworkServer.active && NetworkClient.active)
                {
                    status.text = "Connected as Host — " + modeName;
                    status.color = Color.green;
                }
                else if (NetworkServer.active)
                {
                    status.text = "Running as Server — " + modeName;
                    status.color = Color.green;
                }
                else if (NetworkClient.isConnected)
                {
                    status.text = "Connected as Client — " + modeName;
                    status.color = Color.green;
                }
                else
                {
                    string selectedName = connectionManager != null
                        ? connectionManager.GetSelectedModeDisplayName()
                        : modeName;
                    status.text = "Not connected — " + selectedName;
                    status.color = Color.red;
                }
                break;
            case 1:
                status.text = "Connected as Host — " + modeName;
                status.color = Color.green;
                break;
            case 2:
                status.text = "Connected as Client — " + modeName;
                status.color = Color.green;
                break;
            default:
                status.text = "Unknown state — " + modeName;
                status.color = Color.blue;
                break;
        }
    }

    public void enableGameUI(bool b)
    {
        gameUI.enabled = b;
    }

    void RenamePartyTimeSetting()
    {
        // The checkbox is a child of its existing option button in the legacy HUD.
        if (checks == null || checks.Length == 0 || checks[0] == null)
            return;
        UnityEngine.UI.Button button = checks[0].GetComponentInParent<UnityEngine.UI.Button>();
        if (button == null)
            return;
        Text label = button.GetComponentInChildren<Text>(true);
        if (label != null)
            label.text = "Default: leader time";
    }

    public void toggleTimeHost()
    {
        if (NetworkServer.active || NetworkClient.active) return;
        OptionsMultiplayer.timeHost = !OptionsMultiplayer.timeHost;
        checks[0].SetActive(OptionsMultiplayer.timeHost);
    }

    public void toggleName()
    {
        if (NetworkServer.active || NetworkClient.active) return;
        OptionsMultiplayer.displayName = !OptionsMultiplayer.displayName;
        checks[1].SetActive(OptionsMultiplayer.displayName);
    }

    // Kept only because the original prefab still references this callback.
    // Highest-player-level scaling is obsolete and must remain disabled.
    public void toggleHighestLevel()
    {
        OptionsMultiplayer.useHighestLevel = false;
        if (checks != null && checks.Length > 2 && checks[2] != null)
            checks[2].SetActive(false);
    }

    public void toggleSendLocation()
    {
        if (NetworkServer.active || NetworkClient.active) return;
        OptionsMultiplayer.sendLocation = !OptionsMultiplayer.sendLocation;
        checks[3].SetActive(OptionsMultiplayer.sendLocation);
    }

    public void toggleSendMessage()
    {
        if (NetworkServer.active || NetworkClient.active) return;
        OptionsMultiplayer.sendMessage = !OptionsMultiplayer.sendMessage;
        checks[4].SetActive(OptionsMultiplayer.sendMessage);
    }

    public void toggleMobileNpcSync()
    {
        // This options panel is hidden once a connection starts. Keep the same rule
        // here as a safety check so the session policy cannot be changed mid-session.
        if (NetworkServer.active || NetworkClient.active || NetworkClient.isConnected)
            return;

        OptionsMultiplayer.SetMobileNpcSync(!OptionsMultiplayer.mobileNpcSync);

        if (checks != null && checks.Length > 5 && checks[5] != null)
            checks[5].SetActive(OptionsMultiplayer.mobileNpcSync);
    }

    public void refreshAllChecks()
    {
        RefreshLegacyOptionsAvailability();
        checks[0].SetActive(OptionsMultiplayer.timeHost);
        checks[1].SetActive(OptionsMultiplayer.displayName);
        checks[2].SetActive(false);
        checks[3].SetActive(OptionsMultiplayer.sendLocation);
        checks[4].SetActive(OptionsMultiplayer.sendMessage);

        if (checks != null && checks.Length > 5 && checks[5] != null)
            checks[5].SetActive(OptionsMultiplayer.mobileNpcSync);
    }

    public void connectionModeButtonClicked()
    {
        ResolveConnectionManager();
        if (connectionManager == null)
        {
            Debug.LogWarning("[HudMultiplayer] No MultiplayerManager was found for connection mode switching.");
            return;
        }

        if (connectionManager.SelectedMode == MultiplayerManager.ConnectionMode.Steam)
            connectionManager.SelectDirectIPMode();
        else
            connectionManager.SelectSteamMode();

        UpdateConnectionModeButtonLabel();
        setStatus();
    }

    public void hostButton()
    {
        OptionsMultiplayer.EnsureLocalRespawnSettings();
        OptionsMultiplayer.EnsureLocalQuestSyncSettings();
        OptionsMultiplayer.EnsureLocalConsoleSettings();
        ResolveConnectionManager();

        if (connectionManager != null)
        {
            connectionManager.GetComponent<CoopServerBrowser>().StartPlayerHost();
            return;
        }

        // Compatibility fallback for an older scene setup.
        if (steamLobby != null)
            steamLobby.HostLobby();
        else
            Debug.LogWarning("[HudMultiplayer] Steam Host cannot start because no SteamLobby is available.");
    }

    public void stopButton()
    {
        ResolveConnectionManager();

        if (connectionManager != null)
        {
            connectionManager.StopNetwork();
            return;
        }

        if (steamLobby != null)
            steamLobby.StopNetwork();
    }

    public void partyWindowButton()
    {
        if (PlayerMultiplayer.state == 0)
            return;

        if (gameUI == null)
            gameUI = GameObject.Find("DaggerfallUI").GetComponent<DaggerfallUI>();

        if (gameUI == null || gameUI.UserInterfaceManager == null)
        {
            Debug.LogWarning("[HudMultiplayer] Cannot open Party window because DaggerfallUI is unavailable.");
            return;
        }

        UserInterfaceManager uiManager = gameUI.UserInterfaceManager;
        if (uiManager.TopWindow is DaggerfallMultiplayerPartyWindow)
            return;

        DaggerfallMultiplayerPartyWindow window = new DaggerfallMultiplayerPartyWindow(uiManager);

        if (canvas != null)
            canvas.enabled = false;
        if (raycaster != null)
            raycaster.enabled = false;
        if (connectionManager != null)
            connectionManager.ShowDirectNetworkHud(false);

        uiManager.PushWindow(window);
    }

    void OnDestroy()
    {
        PlayerPrefs.Save();
        if (galleryWheelTexture != null) Destroy(galleryWheelTexture);
        foreach (Texture2D texture in ownedSpritePreviewTextures)
            if (texture != null) Destroy(texture);
        foreach (Texture2D texture in dyedSpritePreviews.Values)
            if (texture != null) Destroy(texture);
        if (connectionManager != null)
            connectionManager.ShowDirectNetworkHud(false);

        if (runtimePartyButtonCreated && party != null)
            Destroy(party);

        if (runtimeModeButtonCreated && connectionModeButton != null)
            Destroy(connectionModeButton);

    }
}
