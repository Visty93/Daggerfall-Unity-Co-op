using UnityEngine;
using Mirror;
using Steamworks;

/// <summary>
/// Steam lobby wrapper for the single dual-transport NetworkManager.
/// Every Steam host/join callback reasserts FizzySteamworks before Mirror starts.
/// </summary>
public class SteamLobby : MonoBehaviour
{
    NetworkManager manager;
    MultiplayerManager connectionManager;

    CallResult<LobbyCreated_t> lobbyCreated;
    protected Callback<GameLobbyJoinRequested_t> gameLobbyJoinRequested;
    protected Callback<LobbyEnter_t> lobbyEntered;

    const string hostAdressKey = "HostAdress";

    CSteamID currentLobbyId;
    bool hasCurrentLobby;
    bool callbacksInitialized;
    bool creating;
    float pendingSince;
    bool hadClient;
    CSteamID pendingJoin;
    string pendingJoinPassword = "";
    public bool IsBusy { get { return creating || pendingJoin.m_SteamID != 0; } }
    public CSteamID CurrentLobbyId { get { return currentLobbyId; } }

    void Awake()
    {
        CacheReferences();
    }

    void Start()
    {
        EnsureCallbacks();
    }

    void CacheReferences()
    {
        if (manager == null)
            manager = GetComponent<NetworkManager>();

        if (connectionManager == null)
            connectionManager = GetComponent<MultiplayerManager>();
    }

    bool EnsureCallbacks()
    {
        if (callbacksInitialized)
            return true;

        if (!SteamManager.Initialized)
            return false;

        lobbyCreated = CallResult<LobbyCreated_t>.Create(OnLobbyCreated);
        gameLobbyJoinRequested = Callback<GameLobbyJoinRequested_t>.Create(OnGameLobbyJoinRequested);
        lobbyEntered = Callback<LobbyEnter_t>.Create(OnLobbyEntered);
        callbacksInitialized = true;
        return true;
    }

    bool PrepareSteam(string reason)
    {
        CacheReferences();

        if (!SteamManager.Initialized)
        {
            Debug.LogWarning("[SteamLobby] Steam is not initialized; cannot " + reason + ".");
            return false;
        }

        if (!EnsureCallbacks())
        {
            Debug.LogWarning("[SteamLobby] Steam callbacks could not be initialized for " + reason + ".");
            return false;
        }

        if (connectionManager != null && !connectionManager.PrepareSteamTransport())
            return false;

        return true;
    }

    public void HostLobby()
    {
        if (!PrepareSteam("host a lobby"))
            return;

        if (manager == null)
        {
            Debug.LogError("[SteamLobby] NetworkManager is missing.");
            return;
        }

        if (creating || NetworkServer.active || NetworkClient.active) return;
        creating = true;
        // Only this request starts a Steam player host. KCP uses a separate advertising lobby.
        var request = SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, manager.maxConnections);
        if (request == SteamAPICall_t.Invalid)
        {
            creating = false;
            DaggerfallWorkshop.Game.DaggerfallUI.MessageBox("Steam could not create the host lobby.");
            return;
        }
        lobbyCreated.Set(request);
    }

    void OnLobbyCreated(LobbyCreated_t callback, bool failed)
    {
        creating = false;
        if (failed || callback.m_eResult != EResult.k_EResultOK)
        {
            Debug.LogWarning("[SteamLobby] Lobby creation failed: " + callback.m_eResult);
            DaggerfallWorkshop.Game.DaggerfallUI.MessageBox("Steam lobby creation failed: " + callback.m_eResult);
            return;
        }

        if (!PrepareSteam("start the Steam host"))
            return;

        currentLobbyId = new CSteamID(callback.m_ulSteamIDLobby);
        hasCurrentLobby = true;

        manager.StartHost();
        SteamMatchmaking.SetLobbyData(currentLobbyId, hostAdressKey, SteamUser.GetSteamID().ToString());
        var browser = GetComponent<CoopServerBrowser>();
        if (browser != null) browser.PublishNow();
    }

    void OnGameLobbyJoinRequested(GameLobbyJoinRequested_t callback)
    {
        if (!JoinApproved(callback.m_steamIDLobby))
        {
            if (!IsBusy)
                DaggerfallWorkshop.Game.DaggerfallUI.MessageBox(
                    NetworkServer.active || NetworkClient.active
                        ? "Disconnect before joining another Steam game."
                        : "Could not join the Steam lobby.");
            return;
        }

        var browser = GetComponent<CoopServerBrowser>();
        if (browser != null && browser.Visible) browser.Close();
    }

    public bool JoinApproved(CSteamID id, string password = "")
    {
        if (!id.IsValid() || !id.IsLobby() || IsBusy || NetworkServer.active || NetworkClient.active ||
            !PrepareSteam("join a lobby") || manager == null)
            return false;

        LeaveCurrentLobby();
        if (SteamMatchmaking.JoinLobby(id) == SteamAPICall_t.Invalid) return false;

        pendingJoin = id;
        pendingJoinPassword = password;
        pendingSince = Time.unscaledTime;
        return true;
    }

    void OnLobbyEntered(LobbyEnter_t callback)
    {
        if (NetworkServer.active || creating) return;
        if (pendingJoin.m_SteamID == 0 || pendingJoin.m_SteamID != callback.m_ulSteamIDLobby)
        {
            if (!hasCurrentLobby || currentLobbyId.m_SteamID != callback.m_ulSteamIDLobby)
                SteamMatchmaking.LeaveLobby(new CSteamID(callback.m_ulSteamIDLobby));
            return;
        }
        pendingJoin = new CSteamID(0);
        string password = pendingJoinPassword;
        pendingJoinPassword = "";
        if (callback.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
        {
            Debug.LogWarning("[SteamLobby] Lobby join failed: " + callback.m_EChatRoomEnterResponse);
            DaggerfallWorkshop.Game.DaggerfallUI.MessageBox("Steam lobby is unavailable or full.");
            return;
        }
        currentLobbyId = new CSteamID(callback.m_ulSteamIDLobby);
        hasCurrentLobby = true;

        // The host also enters its own lobby. It has already started through
        // OnLobbyCreated and must not start a second client connection here.
        if (NetworkServer.active)
            return;

        if (!PrepareSteam("connect to the Steam lobby host"))
            return;

        string hostAddress = SteamMatchmaking.GetLobbyData(currentLobbyId, hostAdressKey);
        ulong numericHost;
        if (!ulong.TryParse(hostAddress, out numericHost) || numericHost == 0 ||
            hostAddress == SteamUser.GetSteamID().ToString() ||
            hostAddress != SteamMatchmaking.GetLobbyOwner(currentLobbyId).ToString())
        {
            Debug.LogWarning("[SteamLobby] Lobby did not provide a valid remote host Steam ID.");
            LeaveCurrentLobby();
            DaggerfallWorkshop.Game.DaggerfallUI.MessageBox("Steam lobby has no valid host address.");
            return;
        }

        manager.networkAddress = hostAddress;
        if (manager.authenticator is ModCompatibilityAuthenticator authenticator)
            authenticator.JoinPassword = password;
        manager.StartClient();
    }

    void Update()
    {
        if (pendingJoin.m_SteamID != 0 && Time.unscaledTime - pendingSince > 20)
        {
            LeaveCurrentLobby();
            DaggerfallWorkshop.Game.DaggerfallUI.MessageBox("Steam lobby join timed out. Please try again.");
        }
        if (hadClient && !NetworkClient.active && !NetworkServer.active) LeaveCurrentLobby();
        hadClient = NetworkClient.active;
    }

    void OnDestroy()
    {
        lobbyCreated?.Dispose();
        gameLobbyJoinRequested?.Dispose();
        lobbyEntered?.Dispose();
    }

    public void LeaveCurrentLobby()
    {
        pendingJoin = new CSteamID(0);
        pendingJoinPassword = "";
        if (!hasCurrentLobby || !SteamManager.Initialized)
            return;

        SteamMatchmaking.LeaveLobby(currentLobbyId);
        hasCurrentLobby = false;
        currentLobbyId = new CSteamID(0);
    }

    public void StopNetwork()
    {
        CacheReferences();

        if (connectionManager != null)
        {
            connectionManager.StopNetwork();
            return;
        }

        LeaveCurrentLobby();

        NetworkManager activeManager = manager != null ? manager : NetworkManager.singleton;
        if (activeManager == null)
            return;

        if (NetworkServer.active && NetworkClient.active)
            activeManager.StopHost();
        else if (NetworkClient.active)
            activeManager.StopClient();
        else if (NetworkServer.active)
            activeManager.StopServer();
    }
}
