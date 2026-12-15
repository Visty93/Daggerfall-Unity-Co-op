using System;
using System.Collections.Generic;
using UnityEngine;
using Mirror;
using DaggerfallConnect;
using DaggerfallConnect.Arena2;
using DaggerfallConnect.Utility;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.Banking;
using DaggerfallWorkshop.Game.Serialization;
using DaggerfallWorkshop.Game.UserInterfaceWindows;

// Session-local property identity. The deed and permanent scene still belong to
// the original character save. Never copy a guest's deed or scene into it.
public struct MpPropertyRecord
{
    public uint owner;
    public uint epoch;
    public int map;
    public int building;
}
public struct MpPropertyPresence
{
    public uint player;
    public string scope;
    public bool storagePaused;
    public uint permissions;
}
public struct MpPropertyReport : NetworkMessage
{
    public uint epoch;
    public int[] deeds; // map/building pairs; ship is a fixed map with building=0
    public string scope;
    public bool storagePaused;
    public uint permissions;
}
public struct MpPropertySnapshot : NetworkMessage
{
    public MpPropertyRecord[] deeds;
    public MpPropertyPresence[] presence;
}

public sealed class MultiplayerPropertyManager : MonoBehaviour
{
    const int SmallShipMap = 1050578, LargeShipMap = 2102157;
    static MultiplayerPropertyManager instance;
    static readonly List<MpPropertyRecord> registry = new List<MpPropertyRecord>();
    static readonly Dictionary<uint,string> clientPresence = new Dictionary<uint,string>();
    readonly Dictionary<uint,MpPropertyRecord[]> serverDeeds = new Dictionary<uint,MpPropertyRecord[]>();
    readonly Dictionary<uint,string> serverPresence = new Dictionary<uint,string>();
    static bool registryReady;
    static uint lastLocalId;
    static readonly HashSet<string> storagePauses=new HashSet<string>();
    static readonly HashSet<uint> clientStoragePaused=new HashSet<uint>();
    readonly HashSet<uint> serverStoragePaused=new HashSet<uint>();
    // Only the property owner reports their own preferences. Optional features
    // register permission bits and UI labels without coupling this class to a mod.
    public const uint PartyStoragePermission=1u;
    public sealed class PropertyPermissionOption
    {
        public uint Bit;
        public string Label, Description;
        public Func<bool> Available;
    }
    static readonly Dictionary<uint,PropertyPermissionOption> permissionOptions=new Dictionary<uint,PropertyPermissionOption>();
    static readonly Dictionary<uint,uint> clientPermissions=new Dictionary<uint,uint>();
    readonly Dictionary<uint,uint> serverPermissions=new Dictionary<uint,uint>();
    static string PermissionPref(uint bit) { return "DFUCoop.Property.Permission."+bit; }
    public static void RegisterOptionalPermission(uint bit,string label,string description,Func<bool> available)
    {
        if(bit<=PartyStoragePermission || (bit&(bit-1))!=0 || available==null) return;
        permissionOptions[bit]=new PropertyPermissionOption{Bit=bit,Label=label,Description=description,Available=available};
    }
    public static void UnregisterOptionalPermission(uint bit) { permissionOptions.Remove(bit); }
    static bool PermissionAvailable(uint bit)
    {
        if(bit==PartyStoragePermission) return true;
        PropertyPermissionOption option;
        if(!permissionOptions.TryGetValue(bit,out option)) return false;
        try { return option.Available(); } catch(Exception) { return false; }
    }
    public static List<PropertyPermissionOption> GetPermissionOptions()
    {
        var result=new List<PropertyPermissionOption>{new PropertyPermissionOption{Bit=PartyStoragePermission,
            Label="Allow party members to access storage",Description="Take and deposit items in your houses and ships while you are present."}};
        foreach(var option in permissionOptions.Values) if(PermissionAvailable(option.Bit)) result.Add(option);
        result.Sort((a,b)=>a.Bit.CompareTo(b.Bit)); return result;
    }
    public static bool GetLocalPermission(uint bit)
    { return PermissionAvailable(bit)&&PlayerPrefs.GetInt(PermissionPref(bit),0)!=0; }
    public static void SetLocalPermission(uint bit,bool allowed)
    {
        if(!PermissionAvailable(bit)) return;
        PlayerPrefs.SetInt(PermissionPref(bit),allowed?1:0); PlayerPrefs.Save();
        SendReport();
    }
    static uint LocalPermissions()
    {
        uint flags=GetLocalPermission(PartyStoragePermission)?PartyStoragePermission:0u;
        foreach(var option in permissionOptions.Values) if(GetLocalPermission(option.Bit)) flags|=option.Bit;
        return flags;
    }
    public static bool ClientCanUsePermission(string scope,uint bit)
    {
        MpPropertyRecord r; uint flags;
        if(!Connected||!TryParseScope(scope,out r)||CurrentScope!=scope) return false;
        if(r.owner==LocalId) return true;
        return registryReady&&IsAllowed(r)&&OwnerPresent(scope)&&clientPermissions.TryGetValue(r.owner,out flags)&&(flags&bit)==bit;
    }
    public static bool ServerCanUsePermission(uint requester,string scope,uint bit)
    {
        MpPropertyRecord r; uint flags;
        return instance!=null&&TryParseScope(scope,out r)&&NetworkServer.spawned.ContainsKey(requester)&&NetworkServer.spawned.ContainsKey(r.owner)&&
            ServerCanUseScope(requester,scope)&&(requester==r.owner || (instance.serverPermissions.TryGetValue(r.owner,out flags)&&(flags&bit)==bit));
    }
    static uint localEpoch=1;
    static MpPropertyRecord selected;
    static bool pendingHouse;
    static bool pendingShip;
    static float selectionTime;
    static float nextReport;
    float nextTick;
    bool serverWasActive, clientWasActive;
    SaveLoadManager saveManager;

    // Generic extension hook. A compatibility helper can refuse an unsupported
    // visit; vanilla property code does not know about individual mods.
    public static event Func<MpPropertyRecord,bool> CanVisit;
    public static event Action<string> ScopeChanged;
    static string lastScope = string.Empty;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Install()
    {
        if (instance != null) return;
        var go = new GameObject("MultiplayerPropertyManager");
        DontDestroyOnLoad(go);
        instance = go.AddComponent<MultiplayerPropertyManager>();
    }
    void OnEnable()
    {
        PlayerEnterExit.OnTransitionInterior += EnteredInterior;
        PlayerEnterExit.OnTransitionExterior += LeftInterior;
        PlayerEnterExit.OnFailedTransition += FailedTransition;
        SaveLoadManager.OnStartLoad += StartLoad;
        SaveLoadManager.OnLoad += Loaded;
        Mirror.NetworkManager.ServerExtensionsReady += InstallServer;
        Mirror.NetworkManager.ClientExtensionsReady += InstallClient;
    }
    void OnDisable()
    {
        PlayerEnterExit.OnTransitionInterior -= EnteredInterior;
        PlayerEnterExit.OnTransitionExterior -= LeftInterior;
        PlayerEnterExit.OnFailedTransition -= FailedTransition;
        SaveLoadManager.OnStartLoad -= StartLoad;
        SaveLoadManager.OnLoad -= Loaded;
        Mirror.NetworkManager.ServerExtensionsReady -= InstallServer;
        Mirror.NetworkManager.ClientExtensionsReady -= InstallClient;
        if (saveManager != null) saveManager.UnregisterPreventSaveCondition(PreventGuestSave);
    }
    static uint LocalId { get { return NetworkClient.localPlayer != null ? NetworkClient.localPlayer.netId : 0; } }
    static bool Connected { get { return NetworkClient.active && NetworkClient.isConnected && NetworkClient.ready && LocalId != 0; } }
    static bool IsShipMap(int map) { return map == SmallShipMap || map == LargeShipMap; }
    static int ShipMap(ShipType type) { return type == ShipType.Small ? SmallShipMap : type == ShipType.Large ? LargeShipMap : 0; }
    static DFPosition ShipCoords(int map) { return map == SmallShipMap ? new DFPosition(2,2) : map == LargeShipMap ? new DFPosition(5,5) : null; }
    static string Scope(MpPropertyRecord r) { return r.owner == 0 ? string.Empty : "p:" + r.owner + ":" + r.epoch + ":" + r.map + ":" + r.building; }
    static bool Same(MpPropertyRecord a, MpPropertyRecord b) { return a.owner == b.owner && a.epoch == b.epoch && a.map == b.map && a.building == b.building; }
    static bool IsGuestSelection { get { return selected.owner != 0 && guestSelected; } }
    static bool guestSelected;
    static float guestShipReturnUntil;
    public static bool IsGuest { get { return IsGuestSelection; } }
    public static bool IsScoped { get { return !string.IsNullOrEmpty(CurrentScope); } }
    public static string CurrentScope
    {
        get
        {
            if (selected.owner != 0 && (Connected || IsGuestSelection) && (pendingHouse || pendingShip || IsAt(selected) || IsGuestSelection)) return Scope(selected);
            if (!Connected) return string.Empty;
            int map, key;
            if (TryCurrentProperty(out map,out key) && LocallyOwns(map,key))
                return Scope(new MpPropertyRecord { owner=LocalId,epoch=localEpoch,map=map,building=key });
            return string.Empty;
        }
    }
    public static uint CurrentOwner { get { return selected.owner != 0 && !string.IsNullOrEmpty(CurrentScope) ? selected.owner : IsScoped ? LocalId : 0; } }
    public static bool IsCurrentOwner { get { return IsScoped && !IsGuest; } }
    static bool TryCurrentProperty(out int map, out int key)
    {
        map=0; key=0;
        var gm=GameManager.Instance;
        if (gm == null || gm.PlayerGPS == null || gm.PlayerEnterExit == null) return false;
        var ee=gm.PlayerEnterExit;
        if (ee.IsPlayerInsideDungeon) return false;
        DFPosition pixel=gm.PlayerGPS.CurrentMapPixel;
        if (pixel != null && pixel.X==2 && pixel.Y==2) { map=SmallShipMap; return true; }
        if (pixel != null && pixel.X==5 && pixel.Y==5) { map=LargeShipMap; return true; }
        if (!ee.IsPlayerInsideBuilding || ee.Interior == null || !gm.PlayerGPS.HasCurrentLocation) return false;
        map=gm.PlayerGPS.CurrentMapID;
        key=ee.BuildingDiscoveryData.buildingKey;
        if (key==0) key=ee.Interior.EntryDoor.buildingKey;
        return map>0 && key>0;
    }
    static bool IsAt(MpPropertyRecord r)
    {
        int map,key;
        return TryCurrentProperty(out map,out key) && r.map==map && r.building==key;
    }
    static bool LocallyOwns(int map,int key)
    {
        if (key==0) return IsShipMap(map) && ShipMap(DaggerfallBankManager.OwnedShip)==map;
        var houses=DaggerfallBankManager.Houses;
        if (houses==null) return false;
        foreach(var house in houses)
            if(house!=null && house.buildingKey==key && house.mapID==map) return true;
        return false;
    }
    static int[] LocalDeeds()
    {
        var result=new List<int>();
        foreach(var house in DaggerfallBankManager.Houses)
            if(house!=null && house.buildingKey>0 && house.mapID>0) { result.Add(house.mapID); result.Add(house.buildingKey); }
        int map=ShipMap(DaggerfallBankManager.OwnedShip);
        if(map!=0) { result.Add(map); result.Add(0); }
        return result.ToArray();
    }
    static bool ValidClientGame()
    {
        // Startup has no gameplay GameManager or Player. Never create the singleton here.
        if (!GameManager.HasInstance) return false;
        var gm=GameManager.Instance;
        return gm!=null && gm.IsReady && gm.PlayerEntity!=null && gm.PlayerGPS!=null && gm.PlayerEnterExit!=null &&
            !(SaveLoadManager.HasInstance && SaveLoadManager.Instance.LoadInProgress);
    }
    static bool PreventGuestSave() { return IsGuest; }
    void Update()
    {
        if (SaveLoadManager.HasInstance && saveManager != SaveLoadManager.Instance)
        {
            if(saveManager!=null) saveManager.UnregisterPreventSaveCondition(PreventGuestSave);
            saveManager=SaveLoadManager.Instance;
            saveManager.RegisterPreventSaveCondition(PreventGuestSave);
        }
        if(!NetworkServer.active && serverWasActive) { serverDeeds.Clear(); serverPresence.Clear(); serverStoragePaused.Clear(); serverPermissions.Clear(); }
        if(!NetworkClient.active && clientWasActive) { registry.Clear(); clientPresence.Clear(); clientStoragePaused.Clear(); clientPermissions.Clear(); registryReady=false; storagePauses.Clear(); if(!IsGuest) ClearSelection(); }
        serverWasActive=NetworkServer.active;
        clientWasActive=NetworkClient.active;
        if(Time.realtimeSinceStartup>=nextTick)
        {
            nextTick=Time.realtimeSinceStartup+0.5f;
            if(NetworkServer.active) { InstallServer(); SweepServer(); Publish(); }
            if(NetworkClient.active) InstallClient();
        }
        if((!Connected && !IsGuest) || !ValidClientGame()) return;
        if(pendingHouse && Time.realtimeSinceStartup-selectionTime>10f && !IsAt(selected)) ClearSelection();
        if(pendingShip && Time.realtimeSinceStartup-selectionTime>30f && !IsAt(selected)) ClearSelection();
        if(selected.owner!=0 && IsAt(selected)) { pendingHouse=false; pendingShip=false; }
        if(selected.owner!=0 && !pendingHouse && !pendingShip && !IsAt(selected)) ClearSelection();
        if(IsGuest && !pendingHouse && !pendingShip && (!Connected || !IsAllowed(selected)))
        {
            // Never cache or save the temporary guest scene under a local deed.
            // Wait for the ordinary UI to close so we do not interrupt item actions.
            if(!GameManager.IsGamePaused) LeaveGuest();
        }
        if(Connected && Time.realtimeSinceStartup>=nextReport) SendReport();
        string scope=CurrentScope;
        if(scope!=lastScope) { lastScope=scope; if(ScopeChanged!=null) ScopeChanged(scope); }
    }
    static void SendReport()
    {
        if(!Connected || !ValidClientGame()) return;
        nextReport=Time.realtimeSinceStartup+0.5f;
        lastLocalId=LocalId;
        NetworkClient.Send(new MpPropertyReport { epoch=localEpoch,deeds=LocalDeeds(), scope=CurrentScope,storagePaused=storagePauses.Count>0,permissions=LocalPermissions() });
    }
    void InstallServer() { if(NetworkServer.active) NetworkServer.ReplaceHandler<MpPropertyReport>(ReceiveReport); }
    void InstallClient() { if(NetworkClient.active) NetworkClient.ReplaceHandler<MpPropertySnapshot>(ReceiveSnapshot); }
    void ReceiveReport(NetworkConnection conn,MpPropertyReport m)
    {
        if(conn==null || !conn.isReady || conn.identity==null || m.deeds==null || m.deeds.Length>512 || (m.deeds.Length&1)!=0) return;
        uint id=conn.identity.netId;
        var list=new List<MpPropertyRecord>();
        for(int i=0;i<m.deeds.Length;i+=2)
        {
            int map=m.deeds[i], key=m.deeds[i+1];
            if(map<=0 || key<0 || (key==0)!=IsShipMap(map)) continue;
            var record=new MpPropertyRecord { owner=id,epoch=m.epoch,map=map,building=key };
            if(!list.Exists(r=>Same(r,record))) list.Add(record);
        }
        serverDeeds[id]=list.ToArray();
        serverPermissions[id]=m.permissions;
        serverPresence[id]=ValidServerScope(id,m.scope) ? m.scope : string.Empty;
        if(m.storagePaused) serverStoragePaused.Add(id); else serverStoragePaused.Remove(id);
    }
    bool ValidServerScope(uint id,string scope)
    {
        if(string.IsNullOrEmpty(scope)) return true;
        if(scope.Length>64) return false;
        foreach(var pair in serverDeeds)
            foreach(var r in pair.Value)
                if(Scope(r)==scope) return ServerCanVisit(id,r.owner);
        return false;
    }
    static bool ServerCanVisit(uint id,uint owner)
    {
        if(id==owner) return true;
        ulong a,b;
        return MultiplayerPartyManager.ServerTryGetPartyId(id,out a) && a!=0 &&
               MultiplayerPartyManager.ServerTryGetPartyId(owner,out b) && a==b;
    }
    void SweepServer()
    {
        foreach(uint id in new List<uint>(serverDeeds.Keys))
            if(!NetworkServer.spawned.ContainsKey(id)) { serverDeeds.Remove(id); serverPresence.Remove(id); serverStoragePaused.Remove(id); serverPermissions.Remove(id); }
        foreach(uint id in new List<uint>(serverPresence.Keys))
            if(!ValidServerScope(id,serverPresence[id])) serverPresence[id]=string.Empty;
    }
    void Publish()
    {
        var records=new List<MpPropertyRecord>();
        foreach(var list in serverDeeds.Values) records.AddRange(list);
        var presence=new List<MpPropertyPresence>();
        foreach(var pair in serverPresence)
        {
            uint flags; serverPermissions.TryGetValue(pair.Key,out flags);
            presence.Add(new MpPropertyPresence { player=pair.Key,scope=pair.Value,storagePaused=serverStoragePaused.Contains(pair.Key),permissions=flags });
        }
        var message=new MpPropertySnapshot { deeds=records.ToArray(),presence=presence.ToArray() };
        foreach(var conn in NetworkServer.connections.Values)
            if(conn!=null && conn.isReady && conn.identity!=null) conn.Send(message);
    }
    static void ReceiveSnapshot(MpPropertySnapshot m)
    {
        registry.Clear(); clientPresence.Clear(); clientStoragePaused.Clear(); clientPermissions.Clear();
        if(m.deeds!=null) registry.AddRange(m.deeds);
        if(m.presence!=null) foreach(var p in m.presence) { clientPresence[p.player]=p.scope??string.Empty; clientPermissions[p.player]=p.permissions; if(p.storagePaused) clientStoragePaused.Add(p.player); }
        registryReady=true;
    }
    public static bool MatchesRemote(uint id)
    {
        if(!Connected && !IsGuest) return true;
        if(id==LocalId) return true;
        string remote;
        clientPresence.TryGetValue(id,out remote);
        return string.Equals(CurrentScope,remote??string.Empty,StringComparison.Ordinal);
    }
    public static uint LocalPlayerId { get { return LocalId; } }
    public static bool IsConnected { get { return Connected; } }
    public static bool TryParseScope(string scope,out MpPropertyRecord record)
    {
        record=default(MpPropertyRecord);
        if(string.IsNullOrEmpty(scope) || scope.Length>64) return false;
        var p=scope.Split(':');
        return p.Length==5 && p[0]=="p" && uint.TryParse(p[1],out record.owner) && record.owner!=0 &&
            uint.TryParse(p[2],out record.epoch) && record.epoch!=0 && int.TryParse(p[3],out record.map) &&
            int.TryParse(p[4],out record.building) && record.map>0 && record.building>=0 &&
            ((record.building==0)==IsShipMap(record.map));
    }
    public static bool OwnsLocalScope(string scope)
    {
        MpPropertyRecord r;
        return TryParseScope(scope,out r) && r.owner==(LocalId!=0?LocalId:lastLocalId) && r.epoch==localEpoch && LocallyOwns(r.map,r.building);
    }
    public static bool ServerOwnsScope(string scope)
    {
        MpPropertyRecord r; MpPropertyRecord[] list;
        return instance!=null && TryParseScope(scope,out r) && instance.serverDeeds.TryGetValue(r.owner,out list) &&
            Array.Exists(list,p=>Same(p,r));
    }
    public static bool ServerAtScope(uint id,string scope)
    {
        string current;
        return instance!=null && instance.serverPresence.TryGetValue(id,out current) && current==scope;
    }
    public static bool ServerCanUseScope(uint id,string scope,bool requireOwnerPresent=true)
    {
        MpPropertyRecord r;
        return TryParseScope(scope,out r) && ServerOwnsScope(scope) && ServerAtScope(id,scope) &&
            ServerCanVisit(id,r.owner) && (!requireOwnerPresent || ServerAtScope(r.owner,scope));
    }
    public static bool OwnerPresent(string scope)
    {
        MpPropertyRecord r; string current;
        return TryParseScope(scope,out r) && (r.owner==LocalId ? CurrentScope==scope :
            clientPresence.TryGetValue(r.owner,out current) && current==scope);
    }
    public static bool IsPhysicallyAtScope(string scope)
    {
        MpPropertyRecord r; return TryParseScope(scope,out r)&&IsAt(r);
    }
    public static bool HasVisitors
    {
        get
        {
            string scope=CurrentScope;
            if(string.IsNullOrEmpty(scope)||!OwnsLocalScope(scope)) return false;
            foreach(var p in clientPresence) if(p.Key!=LocalId&&p.Value==scope) return true;
            return false;
        }
    }
    public static void SetLocalStoragePaused(string source,bool paused)
    {
        bool changed=paused?storagePauses.Add(source):storagePauses.Remove(source);
        if(changed) SendReport();
    }
    public static bool OwnerStorageAvailable(string scope)
    {
        MpPropertyRecord r;
        return TryParseScope(scope,out r)&&OwnerPresent(scope)&&
            (r.owner==LocalId?storagePauses.Count==0:!clientStoragePaused.Contains(r.owner));
    }
    public static bool ServerStorageAvailable(string scope)
    {
        MpPropertyRecord r;
        return instance!=null&&TryParseScope(scope,out r)&&ServerAtScope(r.owner,scope)&&!instance.serverStoragePaused.Contains(r.owner);
    }
    public static bool ServerSameScope(uint a,uint b)
    {
        if(instance==null || !NetworkServer.active) return true;
        string x,y;
        instance.serverPresence.TryGetValue(a,out x); instance.serverPresence.TryGetValue(b,out y);
        return string.Equals(x??string.Empty,y??string.Empty,StringComparison.Ordinal);
    }
    static bool IsAllowed(MpPropertyRecord r)
    {
        if(r.owner==LocalId) return r.epoch==localEpoch && LocallyOwns(r.map,r.building);
        return registryReady && registry.Exists(p=>Same(p,r)) && MultiplayerPartyManager.AreSameParty(LocalId,r.owner);
    }
    static List<MpPropertyRecord> Candidates(int map,int key,bool ships)
    {
        var list=new List<MpPropertyRecord>();
        foreach(var r in registry)
            if((ships ? IsShipMap(r.map)&&r.building==0 : r.map==map&&r.building==key) && IsAllowed(r) && !list.Exists(p=>Same(p,r))) list.Add(r);
        if(ships) { map=ShipMap(DaggerfallBankManager.OwnedShip); key=0; }
        if(map>0 && LocallyOwns(map,key))
        {
            var own=new MpPropertyRecord { owner=LocalId,epoch=localEpoch,map=map,building=key };
            if(!list.Exists(p=>Same(p,own))) list.Insert(0,own);
        }
        list.Sort((a,b)=>a.owner==LocalId ? (b.owner==LocalId?0:-1) : b.owner==LocalId?1:a.owner.CompareTo(b.owner));
        return list;
    }
    static string Name(MpPropertyRecord r,bool ship)
    {
        string name="Player "+r.owner;
        if(r.owner==LocalId) name="Your";
        else
        {
            MultiplayerPartyManager.PartyClientState s;
            if(MultiplayerPartyManager.TryGetClientPartyState(r.owner,out s) && !string.IsNullOrEmpty(s.PlayerName)) name=s.PlayerName+"'s";
        }
        return name+(ship ? (r.map==SmallShipMap?" small ship":" large ship") : " house");
    }
    // Read-only, temporary city map labels. Never add buildings to PlayerGPS discovery data.
    public static Dictionary<int,string> GetMapHouseLabels(int mapId, out HashSet<int> ownBuildings)
    {
        ownBuildings = new HashSet<int>();
        var result = new Dictionary<int,string>();
        if (!Connected || mapId <= 0 || !GameManager.HasInstance) return result;
        if (SaveLoadManager.HasInstance && SaveLoadManager.Instance.LoadInProgress) return result;
        foreach (var house in DaggerfallBankManager.Houses)
        {
            if (house == null || house.buildingKey <= 0 || house.mapID != mapId) continue;
            ownBuildings.Add(house.buildingKey);
            result[house.buildingKey] = "Your house";
        }
        if (!registryReady) return result;
        var remote = new List<MpPropertyRecord>();
        var seen = new HashSet<string>();
        foreach (var record in registry)
        {
            if (record.owner == 0 || record.owner == LocalId || record.map != mapId || record.building <= 0 ||
                !MultiplayerPartyManager.AreSameParty(LocalId, record.owner)) continue;
            if (seen.Add(record.owner + ":" + record.building)) remote.Add(record);
        }
        // Stable ordering prevents unnecessary redraws when server snapshot order changes.
        remote.Sort((a,b) => a.owner.CompareTo(b.owner));
        foreach (var record in remote)
        {
            MultiplayerPartyManager.PartyClientState state;
            string owner = "Player " + record.owner;
            if (MultiplayerPartyManager.TryGetClientPartyState(record.owner, out state) && !string.IsNullOrEmpty(state.PlayerName))
                owner = state.PlayerName;
            string label = owner + "'s house";
            string previous;
            result[record.building] = result.TryGetValue(record.building, out previous) ? previous + " / " + label : label;
        }
        return result;
    }

    static void Pick(List<MpPropertyRecord> list,bool ships,Action<MpPropertyRecord> onPick)
    {
        Action<MpPropertyRecord> choose=r=>{
            if(!Connected || !IsAllowed(r)) { DaggerfallUI.AddHUDText("Property access is no longer available."); return; }
            if(r.owner!=LocalId && CanVisit!=null)
                foreach(Func<MpPropertyRecord,bool> check in CanVisit.GetInvocationList()) if(!check(r)) return;
            onPick(r);
        };
        if(list.Count==1) { choose(list[0]); return; }
        var ui=DaggerfallUI.UIManager;
        var picker=new DaggerfallListPickerWindow(ui,ui.TopWindow);
        foreach(var r in list) picker.ListBox.AddItem(Name(r,ships));
        picker.ListBox.AddItem("Cancel");
        picker.OnItemPicked+=(i,label)=>{ ui.PopWindow(); if(i>=0&&i<list.Count) choose(list[i]); };
        ui.PushWindow(picker);
    }
    static void Select(MpPropertyRecord r,bool ship)
    {
        selected=r; guestSelected=r.owner!=LocalId; pendingHouse=!ship; pendingShip=ship;
        selectionTime=Time.realtimeSinceStartup;
        SendReport();
    }
    static void ClearSelection()
    {
        selected=default(MpPropertyRecord); guestSelected=false; pendingHouse=false; pendingShip=false;
        nextReport=0;
    }
    public static bool TryEnterHouse(int map,int key,Action enter)
    {
        if(!Connected || key<=0 || IsShipMap(map)) return false;
        if(!registryReady) { DaggerfallUI.AddHUDText("Waiting for property ownership information..."); return true; }
        var list=Candidates(map,key,false);
        // No accessible player property: use the normal NPC house entry.
        if(list.Count==0) return false;
        Pick(list,false,r=>{ Select(r,false); enter(); });
        return true;
    }
    public static bool IsOwnedLayout(int key)
    {
        if(!NetworkClient.active && !IsGuest) return false;
        var gm=GameManager.Instance;
        if(gm==null || gm.PlayerGPS==null) return false;
        int map=gm.PlayerGPS.CurrentMapID;
        if(selected.owner!=0 && selected.map==map && (selected.building==key || selected.building==0)) return true;
        return LocallyOwns(map,IsShipMap(map)?0:key);
    }
    public static bool HasAccessibleShip() { return Connected && Candidates(0,0,true).Count!=0; }
    public static bool TrySelectShip(Action board)
    {
        if(!Connected || pendingShip || GameManager.Instance.TransportManager.IsOnShip()) return false;
        if(!registryReady) { DaggerfallUI.AddHUDText("Waiting for property ownership information..."); return true; }
        var list=Candidates(0,0,true);
        if(list.Count==0) return false;
        Pick(list,true,r=>{ Select(r,true); board(); });
        return true;
    }
    public static DFPosition TravelShipCoords()
    {
        if(selected.owner!=0 && IsShipMap(selected.map) && (pendingShip || IsAt(selected) || IsGuestSelection)) return ShipCoords(selected.map);
        return DaggerfallBankManager.GetShipCoords();
    }
    public static bool IsGuestScene(string sceneName)
    {
        if(!IsGuest || string.IsNullOrEmpty(sceneName)) return false;
        int key=selected.building==0?BuildingDirectory.buildingKey0:selected.building;
        if(sceneName==DaggerfallInterior.GetSceneName(selected.map,key)) return true;
        if(IsGuestShip) { var pixel=ShipCoords(selected.map); return pixel!=null && sceneName==StreamingWorld.GetSceneName(pixel.X,pixel.Y); }
        return false;
    }
    public static bool IsGuestShip { get { return IsGuest && IsShipMap(selected.map); } }
    public static bool IsGuestShipTravel(int x,int y,int oldX,int oldY)
    {
        if(!IsGuestShip && Time.realtimeSinceStartup>=guestShipReturnUntil) return false;
        return (x==2&&y==2)||(x==5&&y==5)||(oldX==2&&oldY==2)||(oldX==5&&oldY==5);
    }
    public static void ShipReturned()
    {
        if(IsGuestShip) guestShipReturnUntil=Time.realtimeSinceStartup+5f;
        if(selected.owner!=0 && IsShipMap(selected.map)) ClearSelection();
    }
    static void EnteredInterior(PlayerEnterExit.TransitionEventArgs a) { if(pendingHouse) pendingHouse=false; SendReport(); }
    static void LeftInterior(PlayerEnterExit.TransitionEventArgs a) { if(selected.owner!=0 && !IsShipMap(selected.map)) ClearSelection(); SendReport(); }
    static void FailedTransition(PlayerEnterExit.TransitionEventArgs a) { if(pendingHouse) ClearSelection(); }
    static void StartLoad(SaveData_v1 s)
    {
        ClearSelection();
        storagePauses.Clear();
        ++localEpoch;
        if(localEpoch==0) localEpoch=1;
        if(Connected) NetworkClient.Send(new MpPropertyReport { epoch=localEpoch,deeds=new int[0],scope=string.Empty });
    }
    static void Loaded(SaveData_v1 s) { nextReport=0; }
    static void LeaveGuest()
    {
        var gm=GameManager.Instance;
        if(gm==null || gm.PlayerEnterExit==null) return;
        if(gm.PlayerEnterExit.IsPlayerInsideBuilding) gm.PlayerEnterExit.TransitionExterior(false);
        if(IsGuestShip && gm.TransportManager!=null && gm.TransportManager.IsOnShip()) gm.TransportManager.TransportMode=TransportModes.Ship;
        if(!IsAt(selected)) ClearSelection();
    }
}
