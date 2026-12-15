using System;
using System.Collections.Generic;
using UnityEngine;
using Mirror;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.Items;
using DaggerfallWorkshop.Game.Serialization;
using FullSerializer;

// Property-specific registration and persistence on top of the existing
// LootCatcher reservation, chunked snapshots and versioned commit protocol.
// A visitor never seeds a container. Native inventory remains in the deed
// owner's normal scene cache, not a server-side world save.
public sealed class MultiplayerPropertyStorage : MonoBehaviour
{
    const string Prefix="P1:";
    static MultiplayerPropertyStorage instance;
    sealed class Local
    {
        public string scope,key;
        public DaggerfallLoot loot;
        public uint id;
        public float nextRequest;
        public bool ready;
    }
    public sealed class ServerRecord
    {
        public string scope,key;
        public uint id;
        public int archive,record,image;
        public bool questItems;
    }
    sealed class Pending
    {
        public ServerRecord record;
        public int version;
        public string items;
    }
    static readonly Dictionary<string,Local> locals=new Dictionary<string,Local>();
    static readonly Dictionary<uint,Local> bindings=new Dictionary<uint,Local>();
    static readonly Dictionary<string,Action<ItemData_v1[]>> customPersistence=new Dictionary<string,Action<ItemData_v1[]>>();
    static readonly Dictionary<string,Pending> pendingOwner=new Dictionary<string,Pending>();
    static readonly Dictionary<string,ServerRecord> serverByKey=new Dictionary<string,ServerRecord>();
    static readonly Dictionary<uint,ServerRecord> serverById=new Dictionary<uint,ServerRecord>();
    // Generic exclusive property operation barrier. New reservations are denied
    // while active; acquisition requires that all existing reservations have ended.
    static readonly HashSet<string> serverExclusiveScopes=new HashSet<string>();
    static readonly HashSet<string> clientExclusiveScopes=new HashSet<string>();
    public static bool ServerTryBeginExclusive(string scope)
    {
        if(!NetworkServer.active || string.IsNullOrEmpty(scope) || serverExclusiveScopes.Contains(scope)) return false;
        foreach(var r in serverById.Values)
            if(r.scope==scope && LootCatcher.ServerHasLootEdit(r.id)) return false;
        serverExclusiveScopes.Add(scope); return true;
    }
    // A malformed or unavailable inventory is treated as non-empty, never
    // as permission to delete the corresponding object.
    public static string[] ServerProtectedCustomKeys(string scope)
    {
        var keys=new List<string>();
        foreach(var r in serverById.Values)
        {
            if(r.scope!=scope || !r.key.StartsWith("c:",StringComparison.Ordinal)) continue;
            int version; string items;
            try
            {
                if(LootCatcher.ServerReadWorldContainer(r.id,out version,out items) && Decode(items,false).Length==0) continue;
            }
            catch(Exception) { }
            keys.Add(r.key.Substring(2));
        }
        return keys.ToArray();
    }
    public static bool ServerRetireEmptyCustomContainer(string scope,string stableId)
    {
        if(!NetworkServer.active || !serverExclusiveScopes.Contains(scope)) return false;
        ServerRecord r; string full=FullKey(scope,"c:"+stableId);
        if(!serverByKey.TryGetValue(full,out r)) return true;
        if(LootCatcher.ServerHasLootEdit(r.id)) return false;
        int version; string items;
        try
        {
            if(!LootCatcher.ServerReadWorldContainer(r.id,out version,out items)||Decode(items,false).Length!=0) return false;
        }
        catch(Exception) { return false; }
        serverByKey.Remove(full); serverById.Remove(r.id); LootCatcher.ServerForgetWorldContainer(r.id);
        return true;
    }
    public static void ServerEndExclusive(string scope) { serverExclusiveScopes.Remove(scope); }
    public static void SetClientExclusive(string scope,bool active)
    { if(string.IsNullOrEmpty(scope)) return; if(active) clientExclusiveScopes.Add(scope); else clientExclusiveScopes.Remove(scope); }
    public static bool HasLocalPendingEdit(string scope)
    {
        foreach(var r in locals.Values)
            if(r.scope==scope && r.loot!=null)
            {
                var sync=r.loot.GetComponent<LootMultiplayer>();
                if(sync!=null && sync.EditPending) return true;
            }
        return false;
    }
    public static bool HasOpenPropertyInventory(string scope)
    {
        if(!GameManager.HasInstance || DaggerfallUI.UIManager==null || DaggerfallUI.Instance==null) return false;
        var inventory=DaggerfallUI.Instance.InventoryWindow;
        if(inventory==null || !DaggerfallUI.UIManager.ContainsWindow(inventory)) return false;
        foreach(var r in locals.Values) if(r.scope==scope && r.loot!=null && inventory.LootTarget==r.loot) return true;
        return false;
    }
    string scanScope;
    int scanAfterFrame;
    float nextScan,nextServerSweep;
    bool serverWasActive,clientWasActive;
    static string FullKey(string scope,string key) { return scope+"|"+key; }
    static bool Active { get { return MultiplayerPropertyManager.IsConnected && WorldContainerPolicy.Enabled; } }
    static bool Loading { get { return !SaveLoadManager.HasInstance || SaveLoadManager.Instance.LoadInProgress; } }
    static string NativeKey(ulong loadID) { return "n:"+loadID; }
    static bool NativeID(string key,out ulong loadId)
    {
        loadId=0; return key!=null && key.StartsWith("n:",StringComparison.Ordinal) && ulong.TryParse(key.Substring(2),out loadId) && loadId!=0;
    }
    static bool ValidKey(string key)
    {
        ulong native;
        if(NativeID(key,out native)) return true;
        if(string.IsNullOrEmpty(key)||key.Length>128||!key.StartsWith("c:",StringComparison.Ordinal)||key.Length<=2) return false;
        for(int i=2;i<key.Length;i++) if(!char.IsLetterOrDigit(key[i])&&key[i]!='_'&&key[i]!='-'&&key[i]!='.') return false;
        return true;
    }
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Install()
    {
        if(instance!=null) return;
        var go=new GameObject("MultiplayerPropertyStorage"); DontDestroyOnLoad(go);
        instance=go.AddComponent<MultiplayerPropertyStorage>();
    }
    void OnEnable() { SaveLoadManager.OnStartLoad+=StartLoad; }
    void OnDisable() { SaveLoadManager.OnStartLoad-=StartLoad; }
    static void StartLoad(SaveData_v1 data)
    {
        ClearLocal(); pendingOwner.Clear(); customPersistence.Clear();
    }
    void Update()
    {
        if(!NetworkServer.active && serverWasActive) { serverById.Clear(); serverByKey.Clear(); serverExclusiveScopes.Clear(); }
        if(!NetworkClient.active && clientWasActive) { ClearLocal(); clientExclusiveScopes.Clear(); }
        serverWasActive=NetworkServer.active; clientWasActive=NetworkClient.active;
        if(NetworkServer.active && Time.realtimeSinceStartup>=nextServerSweep)
        {
            nextServerSweep=Time.realtimeSinceStartup+1f;
            foreach(var r in new List<ServerRecord>(serverById.Values))
                if((!WorldContainerPolicy.Enabled || !MultiplayerPropertyManager.ServerOwnsScope(r.scope)) && !LootCatcher.ServerHasLootEdit(r.id))
                { serverById.Remove(r.id); serverByKey.Remove(FullKey(r.scope,r.key)); LootCatcher.ServerForgetWorldContainer(r.id); }
        }
        if(Loading || (!NetworkClient.active && pendingOwner.Count==0)) return;
        FlushOwnerSnapshots();
        string scope=MultiplayerPropertyManager.CurrentScope;
        if(!Active) scope=string.Empty;
        if(scope!=scanScope)
        {
            scanScope=scope;
            scanAfterFrame=Time.frameCount+3; // native scene cache restores at end of frame
            nextScan=0;
        }
        foreach(var pair in new List<KeyValuePair<string,Local>>(locals))
        {
            var r=pair.Value;
            if(r.loot==null || r.scope!=scope)
            {
                var sync=r.loot!=null?r.loot.GetComponent<LootMultiplayer>():null;
                if(sync!=null && sync.EditPending && NetworkClient.active) continue;
                RemoveLocal(pair.Key,r);
            }
        }
        if(!string.IsNullOrEmpty(scope) && MultiplayerPropertyManager.IsGuest &&
            !MultiplayerPropertyManager.ClientCanUsePermission(scope,MultiplayerPropertyManager.PartyStoragePermission))
        {
            foreach(var r in new List<Local>(locals.Values))
            {
                if(r.scope!=scope || r.loot==null) continue;
                var sync=r.loot.GetComponent<LootMultiplayer>();
                // An already-granted transfer must complete; do not remove its binding.
                if(sync!=null && sync.EditPending) continue;
                if(GameManager.HasInstance && DaggerfallUI.Instance!=null && DaggerfallUI.UIManager!=null &&
                    DaggerfallUI.Instance.InventoryWindow!=null && DaggerfallUI.UIManager.TopWindow==DaggerfallUI.Instance.InventoryWindow &&
                    DaggerfallUI.Instance.InventoryWindow.LootTarget==r.loot)
                    DaggerfallUI.UIManager.PopWindow();
                r.ready=false;
            }
        }
        if(string.IsNullOrEmpty(scope)||Time.frameCount<scanAfterFrame||Time.realtimeSinceStartup<nextScan) return;
        nextScan=Time.realtimeSinceStartup+0.35f;
        ScanNative(scope);
        foreach(var r in new List<Local>(locals.Values)) if(r.scope==scope && r.loot!=null && !r.ready) Request(r);
    }
    static void ScanNative(string scope)
    {
        var gm=GameManager.Instance;
        if(gm==null||gm.PlayerEnterExit==null) return;
        var ee=gm.PlayerEnterExit;
        if(!ee.IsPlayerInsideBuilding||ee.Interior==null) return;
        foreach(var loot in ee.Interior.GetComponentsInChildren<DaggerfallLoot>(true))
        {
            if(loot==null||loot.ContainerType!=LootContainerTypes.HouseContainers||loot.LoadID==0||loot.customDrop||loot.playerOwned) continue;
            AddLocal(scope,NativeKey(loot.LoadID),loot);
        }
    }
    static bool AddLocal(string scope,string key,DaggerfallLoot loot)
    {
        if(loot==null||!ValidKey(key)||string.IsNullOrEmpty(scope)) return false;
        string full=FullKey(scope,key); Local old;
        if(locals.TryGetValue(full,out old))
        {
            if(old.loot==loot) return true;
            if(old.loot!=null) { Debug.LogWarning("[PropertyStorage] Duplicate live container "+full); return false; }
            RemoveLocal(full,old);
        }
        locals[full]=new Local{scope=scope,key=key,loot=loot};
        return true;
    }
    // Generic API for compatibility helpers. The caller owns stable identity and
    // optionally persists a late update after its temporary object is unloaded.
    public static bool RegisterCustomContainer(string stableId,DaggerfallLoot loot,Action<ItemData_v1[]> persistOwner=null)
    {
        if(!Active || !MultiplayerPropertyManager.IsScoped) return false;
        string scope=MultiplayerPropertyManager.CurrentScope,key="c:"+stableId;
        if(!AddLocal(scope,key,loot)) return false;
        if(persistOwner!=null && MultiplayerPropertyManager.OwnsLocalScope(scope)) customPersistence[FullKey(scope,key)]=persistOwner;
        return true;
    }
    public static void UnregisterCustomContainer(string stableId,DaggerfallLoot loot)
    {
        foreach(var p in new List<KeyValuePair<string,Local>>(locals))
            if(p.Value.key=="c:"+stableId && p.Value.loot==loot)
            {
                var sync=loot!=null?loot.GetComponent<LootMultiplayer>():null;
                if(sync!=null && sync.EditPending) continue;
                RemoveLocal(p.Key,p.Value);
            }
    }
    static void RemoveLocal(string full,Local r)
    {
        if(r.id!=0) { LootCatcher.UnbindWorldContainer(r.id,r.loot); bindings.Remove(r.id); }
        locals.Remove(full);
    }
    static void ClearLocal()
    {
        foreach(var p in new List<KeyValuePair<string,Local>>(locals)) RemoveLocal(p.Key,p.Value);
        bindings.Clear(); locals.Clear();
    }
    static Local Find(DaggerfallLoot loot)
    {
        if(loot==null) return null;
        string scope=MultiplayerPropertyManager.CurrentScope;
        foreach(var r in locals.Values) if(r.loot==loot && r.scope==scope) return r;
        return null;
    }
    public static bool IsRegistered(DaggerfallLoot loot) { return Find(loot)!=null; }
    public static bool IsPropertyContainerObject(DaggerfallLoot loot)
    {
        if(loot==null) return false;
        foreach(var r in locals.Values) if(r.loot==loot) return true;
        return false;
    }
    public static bool IsBound(DaggerfallLoot loot) { var r=Find(loot); return r!=null && r.ready && r.id!=0; }
    public static bool IsBinding(uint id,DaggerfallLoot loot)
    {
        Local r; return bindings.TryGetValue(id,out r) && r.loot==loot && r.scope==MultiplayerPropertyManager.CurrentScope;
    }
    public static bool IsPropertyPayload(string items) { return items!=null && items.StartsWith(Prefix,StringComparison.Ordinal); }
    static LootCatcher LocalCatcher()
    {
        return NetworkClient.localPlayer!=null?NetworkClient.localPlayer.GetComponent<LootCatcher>():null;
    }
    static void Request(Local r)
    {
        if(!Active || r.loot==null || r.ready || Time.realtimeSinceStartup<r.nextRequest ||
            (!MultiplayerPropertyManager.OwnerStorageAvailable(r.scope) || clientExclusiveScopes.Contains(r.scope)) ||
            !MultiplayerPropertyManager.ClientCanUsePermission(r.scope,MultiplayerPropertyManager.PartyStoragePermission)) return;
        var catcher=LocalCatcher(); if(catcher==null) return;
        r.nextRequest=Time.realtimeSinceStartup+1f;
        var old=r.loot.GetComponent<LootMultiplayer>();
        if(old!=null && old.lootId!=0 && old.lootId!=r.id)
        {
            if(old.EditPending) return;
            LootCatcher.UnbindWorldContainer(old.lootId,r.loot); return;
        }
        bool owner=MultiplayerPropertyManager.OwnsLocalScope(r.scope);
        try
        {
            string seed=owner?Encode(r.loot.Items):null;
            if(owner && r.loot.ContainerType==LootContainerTypes.HouseContainers) r.loot.stockedDate=1;
            catcher.RequestPropertyContainer(r.scope,r.key,seed,r.loot.TextureArchive,r.loot.TextureRecord,(int)r.loot.ContainerImage);
        }
        catch(Exception ex) { Debug.LogError("[PropertyStorage] Seed failed: "+ex); }
    }
    // Called before vanilla's stocking/stealing and ordinary WCS activation.
    public static bool AllowActivate(DaggerfallLoot loot)
    {
        if(!MultiplayerPropertyManager.IsScoped) return true;
        bool guest=MultiplayerPropertyManager.IsGuest;
        var r=Find(loot);
        bool native=loot!=null&&loot.ContainerType==LootContainerTypes.HouseContainers;
        if(!native && r==null)
        {
            if(!guest) return true;
            DaggerfallUI.AddHUDText("This object is not shared property storage."); return false;
        }
        if(NetworkClient.active&&!NetworkServer.active&&!WorldContainerPolicy.HasRemotePolicy)
        { DaggerfallUI.AddHUDText("Waiting for container settings..."); return false; }
        if(!Active)
        {
            if(!guest) return true;
            DaggerfallUI.AddHUDText("Shared property storage is disabled."); return false;
        }
        if(guest && !MultiplayerPropertyManager.ClientCanUsePermission(MultiplayerPropertyManager.CurrentScope,MultiplayerPropertyManager.PartyStoragePermission))
        { DaggerfallUI.AddHUDText("The owner has not granted access to storage, or is not present."); return false; }
        if(clientExclusiveScopes.Contains(MultiplayerPropertyManager.CurrentScope))
        { DaggerfallUI.AddHUDText("Property storage is temporarily locked."); return false; }
        if(!MultiplayerPropertyManager.OwnerStorageAvailable(MultiplayerPropertyManager.CurrentScope))
        { DaggerfallUI.AddHUDText("The owner must be present to use shared storage."); return false; }
        if(r==null&&native && loot.LoadID!=0 && instance!=null && Time.frameCount>=instance.scanAfterFrame)
        {
            AddLocal(MultiplayerPropertyManager.CurrentScope,NativeKey(loot.LoadID),loot);
            r=Find(loot);
        }
        if(r==null||!r.ready)
        {
            if(r!=null) Request(r);
            DaggerfallUI.AddHUDText("Property storage is synchronizing. Please try again."); return false;
        }
        if(guest && ContainsQuestItems(loot.Items.SerializeItems()))
        { DaggerfallUI.AddHUDText("This container contains the owner's quest items."); return false; }
        return true;
    }
    public static bool AllowEdit(DaggerfallLoot loot)
    {
        if(!IsRegistered(loot)) return true;
        return AllowActivate(loot);
    }
    // Item save format (including non-equipment variants, custom class, poison,
    // enchantment, condition, recipe, etc.). UIDs are local; normalize on wire.
    public static string Encode(ItemCollection collection)
    {
        ItemData_v1[] data=collection.SerializeItems();
        foreach(var item in data) if(item!=null) item.uid=0;
        fsData json; var result=new fsSerializer().TrySerialize(typeof(ItemData_v1[]),data,out json);
        if(result.Failed) throw new InvalidOperationException("Property inventory serialization: "+result);
        return Prefix+fsJsonPrinter.CompressedJson(json);
    }
    static ItemData_v1[] Decode(string text,bool allocateUIDs)
    {
        if(!IsPropertyPayload(text)||text.Length>8*1024*1024) throw new InvalidOperationException("Invalid property inventory payload.");
        object result=null; var status=new fsSerializer().TryDeserialize(fsJsonParser.Parse(text.Substring(Prefix.Length)),typeof(ItemData_v1[]),ref result);
        if(status.Failed || !(result is ItemData_v1[])) throw new InvalidOperationException("Property inventory deserialization: "+status);
        var data=(ItemData_v1[])result;
        foreach(var item in data)
        {
            if(item==null||item.stackCount<1) throw new InvalidOperationException("Invalid property inventory item.");
            if(allocateUIDs) item.uid=DaggerfallUnity.NextUID;
        }
        return data;
    }
    static bool ContainsQuestItems(ItemData_v1[] items)
    { foreach(var item in items) if(item!=null&&item.isQuestItem) return true; return false; }
    public static bool ApplyExact(DaggerfallLoot loot,string payload)
    {
        if(Encode(loot.Items)==payload) return true; // preserve local UIDs on identical seed/reply
        // Validate and reconstruct into a temporary collection BEFORE touching
        // the owner's real inventory. Never clear a good inventory on bad data.
        var restored=new ItemCollection(); restored.DeserializeItems(Decode(payload,true));
        loot.Items.Clear();
        for(int i=0;i<restored.Count;i++) loot.Items.AddItem(restored.GetItem(i),noStack:true);
        return true;
    }
    public static bool ServerRequest(uint requester,string scope,string key,string seed,int archive,int record,int image,out ServerRecord r)
    {
        r=null;
        if(!NetworkServer.active || !WorldContainerPolicy.Enabled || !ValidKey(key) ||
            serverExclusiveScopes.Contains(scope)||!MultiplayerPropertyManager.ServerCanUsePermission(requester,scope,MultiplayerPropertyManager.PartyStoragePermission)||!MultiplayerPropertyManager.ServerStorageAvailable(scope)) return false;
        string full=FullKey(scope,key);
        if(serverByKey.TryGetValue(full,out r)) return true;
        MpPropertyRecord property;
        if(!MultiplayerPropertyManager.TryParseScope(scope,out property)||requester!=property.owner||seed==null) return false;
        try
        {
            var data=Decode(seed,false);
            uint id=LootCatcher.ServerRegisterWorldContainer(seed);
            if(id==0) return false;
            r=new ServerRecord{scope=scope,key=key,id=id,archive=archive,record=record,image=image,questItems=ContainsQuestItems(data)};
            serverByKey.Add(full,r); serverById.Add(id,r);
            return true;
        }
        catch(Exception ex) { Debug.LogWarning("[PropertyStorage] Rejected seed: "+ex.Message); return false; }
    }
    public static bool ServerCanEdit(uint id,uint requester)
    {
        ServerRecord r;
        if(!serverById.TryGetValue(id,out r)) return true;
        MpPropertyRecord property;
        return WorldContainerPolicy.Enabled && !serverExclusiveScopes.Contains(r.scope) && MultiplayerPropertyManager.ServerCanUsePermission(requester,r.scope,MultiplayerPropertyManager.PartyStoragePermission) && MultiplayerPropertyManager.ServerStorageAvailable(r.scope) &&
            MultiplayerPropertyManager.TryParseScope(r.scope,out property) && (requester==property.owner || !r.questItems);
    }
    public static bool ServerRecordFor(uint id,out ServerRecord r) { return serverById.TryGetValue(id,out r); }
    public static bool ServerAcceptCommit(uint id,string payload)
    {
        ServerRecord r; if(!serverById.TryGetValue(id,out r)) return !IsPropertyPayload(payload);
        try { r.questItems=ContainsQuestItems(Decode(payload,false)); return true; }
        catch(Exception ex) { Debug.LogError("[PropertyStorage] Invalid commit: "+ex.Message); return false; }
    }
    public static List<NetworkConnection> ServerRecipients(ServerRecord r)
    {
        var result=new List<NetworkConnection>(); MpPropertyRecord property;
        if(!MultiplayerPropertyManager.TryParseScope(r.scope,out property)) return result;
        foreach(var conn in NetworkServer.connections.Values)
            if(conn!=null && conn.isReady && conn.identity!=null &&
                (conn.identity.netId==property.owner || MultiplayerPropertyManager.ServerCanUsePermission(conn.identity.netId,r.scope,MultiplayerPropertyManager.PartyStoragePermission))) result.Add(conn);
        return result;
    }
    public static void ReceiveSnapshot(string scope,string key,uint id,int version,string items,int archive,int record,int image,bool persist)
    {
        if(!IsPropertyPayload(items)||id==0||Loading||!ValidKey(key)) return;
        bool owner=MultiplayerPropertyManager.OwnsLocalScope(scope);
        if(!owner && !MultiplayerPropertyManager.ClientCanUsePermission(scope,MultiplayerPropertyManager.PartyStoragePermission)) return;
        string full=FullKey(scope,key);
        Local local;
        if(locals.TryGetValue(full,out local)&&local.loot!=null&&scope==MultiplayerPropertyManager.CurrentScope)
        {
            if(local.id!=0 && local.id!=id) return;
            local.id=id; bindings[id]=local;
            if(LootCatcher.BindPropertyContainer(id,version,local.loot,items))
            {
                local.ready=true;
                if(local.loot.ContainerType==LootContainerTypes.HouseContainers) local.loot.stockedDate=1;
                var sync=local.loot.GetComponent<LootMultiplayer>();
                if(sync!=null && !sync.EditPending && sync.lootVersion>=version) return;
            }
        }
        if(!owner||!persist) return;
        Pending old;
        if(pendingOwner.TryGetValue(full,out old)&&old.version>=version) return;
        pendingOwner[full]=new Pending{record=new ServerRecord{scope=scope,key=key,id=id,archive=archive,record=record,image=image},version=version,items=items};
        FlushOwnerSnapshots();
    }
    // Late committed updates are applied to the owner's native permanent cache
    // if they have already left the property. Guest scene data is never saved.
    public static bool FlushOwnerSnapshots()
    {
        if(Loading) return pendingOwner.Count==0;
        foreach(var pair in new List<KeyValuePair<string,Pending>>(pendingOwner))
        {
            var p=pair.Value; var r=p.record;
            if(!MultiplayerPropertyManager.OwnsLocalScope(r.scope))
            {
                // On an ordinary disconnect the owner id is unavailable. Do not
                // guess a character; retain pending data and block saving.
                if(NetworkClient.active) pendingOwner.Remove(pair.Key);
                continue;
            }
            try
            {
                Local local;
                if(r.scope==MultiplayerPropertyManager.CurrentScope && locals.TryGetValue(pair.Key,out local) && local.loot!=null && local.id==r.id)
                {
                    var sync=local.loot.GetComponent<LootMultiplayer>();
                    if(sync!=null && sync.EditPending) continue;
                    if(sync!=null && sync.lootVersion>=p.version) { pendingOwner.Remove(pair.Key); continue; }
                    if(LootCatcher.BindPropertyContainer(r.id,p.version,local.loot,p.items)) pendingOwner.Remove(pair.Key);
                    continue;
                }
                ulong loadId;
                if(NativeID(r.key,out loadId) && MultiplayerPropertyManager.IsPhysicallyAtScope(r.scope))
                {
                    var ee=GameManager.Instance.PlayerEnterExit;
                    if(ee!=null&&ee.IsPlayerInsideBuilding&&ee.Interior!=null)
                    {
                        foreach(var loot in ee.Interior.GetComponentsInChildren<DaggerfallLoot>(true))
                            if(loot.LoadID==loadId&&loot.ContainerType==LootContainerTypes.HouseContainers)
                            { ApplyExact(loot,p.items); loot.stockedDate=1; pendingOwner.Remove(pair.Key); break; }
                        if(!pendingOwner.ContainsKey(pair.Key)) continue;
                    }
                }
                if(NativeID(r.key,out loadId))
                {
                    MpPropertyRecord property;
                    if(!MultiplayerPropertyManager.TryParseScope(r.scope,out property)) continue;
                    int building=property.building==0?BuildingDirectory.buildingKey0:property.building;
                    string scene=DaggerfallInterior.GetSceneName(property.map,building);
                    if(SaveLoadManager.StateManager.ApplyCachedPropertyInventory(scene,loadId,Decode(p.items,true),r.archive,r.record,r.image)) pendingOwner.Remove(pair.Key);
                }
                else
                {
                    Action<ItemData_v1[]> persist;
                    if(customPersistence.TryGetValue(pair.Key,out persist)) { persist(Decode(p.items,true)); pendingOwner.Remove(pair.Key); }
                }
            }
            catch(Exception ex) { Debug.LogError("[PropertyStorage] Persistence pending: "+ex.Message); }
        }
        return pendingOwner.Count==0;
    }
}
