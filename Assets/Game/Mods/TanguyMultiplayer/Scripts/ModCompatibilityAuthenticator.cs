using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Mirror;
using UnityEngine;

// One handshake before Mirror creates a player. Shared by Steam, Direct IP and dedicated mode.
public sealed class ModCompatibilityAuthenticator : NetworkAuthenticator
{
    public struct Request : NetworkMessage
    {
        public int protocol;
        public string manifestJson;
        public string build;
        public string passwordProof;
    }
    public struct Challenge : NetworkMessage { public string nonce; public bool password; }
    public struct Response : NetworkMessage
    {
        public bool accepted;
        public string reason;
    }

    // Reliable detail chunks precede the rejection response; keep strings below Mirror's limit.
    public struct FailureDetails : NetworkMessage { public string text; }
    const string ListenModeKey = "DFUCoop.ModMatching.Exact";
    bool listenHostPolicy;
    string receivedDetails = "";
    Vector2 failureScroll;
    GUIStyle failureStyle;

    public string ListenHostModeLabel { get { return policy.mode == "exact" ? "Exact" : policy.mode == "approved" ? "Approved" : "Relaxed"; } }
    public bool ListenHostExact { get { return policy.mode == "exact"; } }
    public void SetListenHostExact(bool exact)
    {
        if (!listenHostPolicy || DfuDedicatedServerOptions.Requested ||
            (NetworkClient.active && !NetworkServer.active)) return;
        policy.mode = exact ? "exact" : "relaxed";
        if (exact) policy.matchVersions = true;
        PlayerPrefs.SetInt(ListenModeKey, exact ? 1 : 0);
        PlayerPrefs.Save();
    }

    const int Protocol = ServerBrowserModels.Protocol;
    public string ServerPassword { get; set; }
    public string JoinPassword { get; set; }
    public ModCompatibilityPolicy PolicySnapshot()
    { return JsonUtility.FromJson<ModCompatibilityPolicy>(JsonUtility.ToJson(policy)); }
    readonly Dictionary<NetworkConnection, string> challenges = new Dictionary<NetworkConnection, string>();
    Challenge waitingChallenge;
    bool passwordPrompt;
    bool promptPausedGame;
    bool promptUiEnabled;
    string passwordInput = "";
    int clientAttempt;
    const float HandshakeTimeout = 60f;
    readonly HashSet<NetworkConnection> pending = new HashSet<NetworkConnection>();
    ModCompatibilityPolicy policy = new ModCompatibilityPolicy();
    string lastFailure = "";


    public static ModCompatibilityAuthenticator Install(NetworkManager mgr)
    {
        if (mgr == null) throw new ArgumentNullException("mgr");
        var existing = mgr.authenticator;
        if (existing != null && !(existing is ModCompatibilityAuthenticator))
            throw new InvalidOperationException("A different Mirror authenticator is assigned; cannot replace it silently.");
        var auth = mgr.GetComponent<ModCompatibilityAuthenticator>();
        if (auth == null) auth = mgr.gameObject.AddComponent<ModCompatibilityAuthenticator>();
        mgr.authenticator = auth;
        return auth;
    }

    public void UseServerPolicyDirectory(string dir)
    {
        if (NetworkServer.active) throw new InvalidOperationException("Cannot change policy after server starts.");
        listenHostPolicy = false;
        policy = ModCompatibilityPolicy.LoadFromDirectory(dir);
        policy.Validate();
    }

    public void UseListenHostPolicy()
    {
        string path = Path.Combine(DaggerfallWorkshop.DaggerfallUnity.Settings.PersistentDataPath, "Multiplayer");
        policy = ModCompatibilityPolicy.LoadFromDirectory(path);
        listenHostPolicy = true;
        if (PlayerPrefs.HasKey(ListenModeKey))
            policy.mode = PlayerPrefs.GetInt(ListenModeKey, 0) != 0 ? "exact" : "relaxed";
        if (policy.mode == "exact") policy.matchVersions = true;
    }

    public override void OnStartServer()
    {
        NetworkServer.RegisterHandler<Request>(HandleRequest, false);
    }
    public override void OnStopServer()
    {
        NetworkServer.UnregisterHandler<Request>();
        pending.Clear();
        challenges.Clear();
        CoopPlayerRoster.ResetServer();
    }
    public override void OnServerAuthenticate(NetworkConnection conn)
    {
        pending.Add(conn);
        string nonce = Guid.NewGuid().ToString("N");
        challenges[conn] = nonce;
        conn.Send(new Challenge { nonce = nonce, password = !string.IsNullOrEmpty(ServerPassword) && conn != NetworkServer.localConnection });
        StartCoroutine(ServerTimeout(conn));
    }
    IEnumerator ServerTimeout(NetworkConnection conn)
    {
        yield return new WaitForSecondsRealtime(HandshakeTimeout);
        if (!pending.Remove(conn)) yield break;
        challenges.Remove(conn);
        if (conn != null && !conn.isAuthenticated)
        {
            conn.Send(new Response { accepted = false, reason = "Mod handshake timed out. Use a compatible version of DFU Co-op." });
            yield return new WaitForSecondsRealtime(0.8f);
            if (conn != null && !conn.isAuthenticated) ServerReject(conn);
        }
    }
    void HandleRequest(NetworkConnection conn, Request request)
    {
        if (!pending.Remove(conn)) return; // ignores duplicates and unsolicited auth requests
        string nonce;
        challenges.TryGetValue(conn, out nonce);
        challenges.Remove(conn);
        string reason;
        bool wantsRoster = false;
        if (request.build != ServerBrowserModels.Build) reason = "Different DFU Co-op build. Server: " + ServerBrowserModels.Build + "; yours: " + (request.build ?? "unknown");
        else if (request.protocol != Protocol) reason = "Incompatible DFU Co-op mod-handshake protocol.";
        else
        {
            try
            {
                if (string.IsNullOrEmpty(request.manifestJson) || request.manifestJson.Length > 262144)
                    reason = "Invalid or oversized client mod manifest.";
                else
                {
                    if (conn != NetworkServer.localConnection && !string.IsNullOrEmpty(ServerPassword) &&
                        !ServerBrowserModels.EqualProof(ServerBrowserModels.PasswordProof(ServerPassword, nonce, request.manifestJson, request.build), request.passwordProof))
                        throw new InvalidOperationException("Incorrect server password.");
                    var manifest = JsonUtility.FromJson<ModCompatibilityPolicy.ManifestWithRoster>(request.manifestJson);
                    wantsRoster = manifest != null && manifest.playerRoster;
                    reason = policy.Check(ModCompatibilityPolicy.InstalledEnabledMods(), manifest == null ? null : manifest.mods);
                }
            }
            catch (Exception ex) { reason = "Invalid mod manifest: " + ex.Message; Debug.LogWarning("[ModCompatibility] " + ex); }
        }
        if (reason == null)
        {
            conn.Send(new Response { accepted = true, reason = "" });
            ServerAccept(conn);
            if (wantsRoster) CoopPlayerRoster.Subscribe(conn);
        }
        else
        {
            Debug.LogWarning("[ModCompatibility] Rejected client " + conn.connectionId + ": " + reason);
            for (int offset = 0; offset < reason.Length;)
            {
                int end = Math.Min(offset + 2048, reason.Length);
                // Mirror encodes each chunk as UTF-8. Keep surrogate pairs together.
                if (end < reason.Length && char.IsSurrogatePair(reason, end - 1)) end--;
                conn.Send(new FailureDetails { text = reason.Substring(offset, end - offset) });
                offset = end;
            }
            conn.Send(new Response { accepted = false, reason = "Mod compatibility failed. Update both peers if the detailed list is unavailable." });
            StartCoroutine(RejectSoon(conn));
        }
    }
    IEnumerator RejectSoon(NetworkConnection conn)
    {
        yield return new WaitForSecondsRealtime(0.8f);
        if (conn != null && !conn.isAuthenticated) ServerReject(conn);
    }

    public override void OnStartClient()
    {
        clientAttempt++;
        ClosePasswordPrompt();
        lastFailure = "";
        receivedDetails = "";
        CoopPlayerRoster.ResetClient();
        NetworkClient.RegisterHandler<CoopPlayerRoster.RosterChunk>(CoopPlayerRoster.Receive);
        NetworkClient.RegisterHandler<FailureDetails>((Action<FailureDetails>)(part =>
        {
            if (part.text != null && receivedDetails.Length + part.text.Length <= 2097152)
                receivedDetails += part.text;
        }), false);
        NetworkClient.RegisterHandler<Challenge>((Action<Challenge>)HandleChallenge, false);
        NetworkClient.RegisterHandler<Response>((Action<Response>)HandleResponse, false);
    }
    public override void OnStopClient()
    {
        clientAttempt++;
        ClosePasswordPrompt();
        JoinPassword = "";
        NetworkClient.UnregisterHandler<Challenge>();
        NetworkClient.UnregisterHandler<Response>();
        NetworkClient.UnregisterHandler<FailureDetails>();
        NetworkClient.UnregisterHandler<CoopPlayerRoster.RosterChunk>();
        CoopPlayerRoster.ResetClient();
    }
    public override void OnClientAuthenticate()
    {
        StartCoroutine(ClientTimeout(clientAttempt));
    }
    void HandleChallenge(Challenge challenge)
    {
        if (NetworkClient.connection == null || NetworkClient.connection.isAuthenticated ||
            string.IsNullOrEmpty(challenge.nonce) || challenge.nonce.Length > 128) return;
        waitingChallenge = challenge;
        if (challenge.password && string.IsNullOrEmpty(JoinPassword))
        {
            passwordInput = "";
            passwordPrompt = true;
            promptPausedGame = !DaggerfallWorkshop.Game.GameManager.IsGamePaused;
            promptUiEnabled = DaggerfallWorkshop.Game.DaggerfallUI.Instance.enabled;
            DaggerfallWorkshop.Game.DaggerfallUI.Instance.enabled = false;
            if (promptPausedGame) DaggerfallWorkshop.Game.GameManager.Instance.PauseGame(true);
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }
        else SendRequest();
    }
    void ClosePasswordPrompt()
    {
        if (!passwordPrompt) return;
        passwordPrompt = false;
        DaggerfallWorkshop.Game.DaggerfallUI.Instance.enabled = promptUiEnabled;
        if (promptPausedGame) DaggerfallWorkshop.Game.GameManager.Instance.PauseGame(false);
    }
    void SendRequest()
    {
        ClosePasswordPrompt();
        var manifest = new ModCompatibilityPolicy.ManifestWithRoster { mods = ModCompatibilityPolicy.InstalledEnabledMods(), playerRoster = true };
        string json = JsonUtility.ToJson(manifest);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > 30000)
        {
            RejectLocally("Mod manifest exceeds the current handshake size limit (30 KB).");
            return;
        }
        if (NetworkClient.connection == null) return;
        NetworkClient.connection.Send(new Request { protocol = Protocol, manifestJson = json,
            build = ServerBrowserModels.Build,
            passwordProof = waitingChallenge.password ? ServerBrowserModels.PasswordProof(JoinPassword, waitingChallenge.nonce, json, ServerBrowserModels.Build) : "" });
        JoinPassword = "";
    }
    IEnumerator ClientTimeout(int attempt)
    {
        yield return new WaitForSecondsRealtime(HandshakeTimeout + 1f);
        if (attempt == clientAttempt && NetworkClient.active && NetworkClient.connection != null && !NetworkClient.connection.isAuthenticated)
            RejectLocally("Server did not respond to the compatibility handshake. Update both peers to the same DFU Co-op build.");
    }
    void HandleResponse(Response response)
    {
        if (response.accepted) ClientAccept();
        else RejectLocally(!string.IsNullOrEmpty(receivedDetails) ? receivedDetails :
            (string.IsNullOrEmpty(response.reason) ? "Server rejected the mod list." : response.reason));
    }
    void RejectLocally(string reason)
    {
        ClosePasswordPrompt();
        JoinPassword = "";
        lastFailure = reason;
        failureScroll = Vector2.zero;
        Debug.LogError("[ModCompatibility] " + lastFailure);
        if (NetworkClient.connection != null) ClientReject();
    }
    void OnGUI()
    {
        if (passwordPrompt)
        {
            int promptDepth = GUI.depth;
            GUI.depth = -11000;
            GUILayout.BeginArea(new Rect(Mathf.Max(0, (Screen.width - 360) / 2), Mathf.Max(0, (Screen.height - 180) / 2), 360, 180), GUI.skin.box);
            GUILayout.Label("Server password");
            passwordInput = GUILayout.PasswordField(passwordInput, '*', 128);
            if (GUILayout.Button("Join")) { JoinPassword = passwordInput; passwordInput = ""; SendRequest(); }
            if (GUILayout.Button("Cancel")) RejectLocally("Connection cancelled.");
            GUILayout.EndArea();
            GUI.depth = promptDepth;
            return;
        }
        if (string.IsNullOrEmpty(lastFailure) || NetworkServer.active) return;
        // Escape belongs to the DFU pause menu; it must not also dismiss this report.
        Event currentEvent = Event.current;
        if (currentEvent.type == EventType.KeyDown &&
            (currentEvent.keyCode == KeyCode.Return ||
             currentEvent.keyCode == KeyCode.KeypadEnter))
        {
            lastFailure = "";
            failureScroll = Vector2.zero;
            currentEvent.Use();
            return;
        }
        // Independent of other HUD scaling, with fixed header/footer and a clipped scroll body.
        Matrix4x4 oldMatrix = GUI.matrix;
        int oldDepth = GUI.depth;
        GUI.matrix = Matrix4x4.identity;
        GUI.depth = -10000;
        float scale = Mathf.Min(1f, Mathf.Min(Screen.width / 360f, Screen.height / 240f));
        scale = Mathf.Max(0.01f, scale);
        GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));
        float screenWidth = Screen.width / scale, screenHeight = Screen.height / scale;
        float width = Mathf.Min(screenWidth - 24f, 720f);
        float height = Mathf.Min(screenHeight - 24f, 520f);
        Rect window = new Rect((screenWidth-width)/2f, (screenHeight-height)/2f, width, height);
        if (failureStyle == null)
            failureStyle = new GUIStyle(GUI.skin.label) { wordWrap = true, richText = false };
        GUI.Box(window, GUIContent.none);
        GUI.BeginGroup(window);
        GUI.Label(new Rect(12, 8, width - 24, 42), "Unable to join - Server admission", failureStyle);
        Rect viewport = new Rect(12, 52, width - 24, height - 106);
        float textWidth = viewport.width - 24;
        float contentHeight = failureStyle.CalcHeight(new GUIContent(lastFailure), textWidth) + 8;
        failureScroll = GUI.BeginScrollView(viewport, failureScroll,
            new Rect(0, 0, textWidth, Mathf.Max(viewport.height, contentHeight)), false, false);
        GUI.Label(new Rect(0, 0, textWidth, contentHeight), lastFailure, failureStyle);
        GUI.EndScrollView();
        if (GUI.Button(new Rect(12, height - 44, width - 24, 32), "Close (Enter)")) lastFailure = "";
        GUI.EndGroup();
        GUI.matrix = oldMatrix;
        GUI.depth = oldDepth;
    }
}
