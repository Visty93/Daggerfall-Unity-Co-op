using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using Mirror;
using FullSerializer;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.Serialization;
using DaggerfallWorkshop.Game.UserInterface;
using DaggerfallWorkshop.Game.Utility.ModSupport;

// Optional reflection adapter for Decorator. No Decorator source or assembly is
// incorporated into Co-op. The vanilla property system works without this mod.
public struct MpDecoratorBegin : NetworkMessage { public string scope; public uint revision; public int count; }
public struct MpDecoratorObject : NetworkMessage { public string scope; public uint revision; public string id; public string data; }
public struct MpDecoratorEnd : NetworkMessage { public string scope; public uint revision; }
public struct MpDecoratorRequest : NetworkMessage { public string scope; }

// A session grants access to the editor, not exclusive ownership of the layout.
public struct MpDecoratorEditRequest : NetworkMessage { public string scope; }
public struct MpDecoratorEditState : NetworkMessage { public string scope; public uint token; public bool active; public string notice; }
public struct MpDecoratorBarrier : NetworkMessage { public string scope; public bool active; }
public struct MpDecoratorEditCancel : NetworkMessage { public string scope; public uint token; }
public struct MpDecoratorPing : NetworkMessage { public string scope; public uint token; }
public struct MpDecoratorSelect : NetworkMessage { public string scope; public uint token; public string id; }
public struct MpDecoratorSelected : NetworkMessage { public string scope; public uint token; public string id; public bool granted; }
public struct MpDecoratorPreview : NetworkMessage { public string scope; public uint token; public uint editor; public string id; public string data; }
public struct MpDecoratorChange : NetworkMessage { public string scope; public uint token; public uint sequence; public string id; public bool existed; public uint expected; public string data; }
public struct MpDecoratorApply : NetworkMessage { public string scope; public uint editor; public uint token; public uint sequence; public string id; public bool existed; public uint expected; public string data; }
public struct MpDecoratorApplied : NetworkMessage { public string scope; public uint token; public uint sequence; public string id; public bool accepted; public string data; public string notice; }

public sealed class DecoratorMultiplayerCompatibility : MonoBehaviour
{
    const uint PartyDecorationPermission=2u;
    const string Guid="6ab6179e-6d27-40c7-aa6a-648b7e8d997d";
    const int MaxObjects=2048, MaxObjectText=8192;
    const BindingFlags Fields=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance;
    static DecoratorMultiplayerCompatibility instance;
    Type managerType,placedType,dataType,helperType;
    FieldInfo dataList,lootField,positionField,rotationField,scaleField;
    MethodInfo getData,createObject,setObject;
    MonoBehaviour manager,disabledManager;
    bool originalEnabled;
    float nextProbe,nextTick,nextSend,nextRequest,nextInstall;
    string currentScope, sentScope;
    uint revision,objectCounter;
    bool serverWasActive,clientWasActive;
    readonly Dictionary<string,Manifest> serverLayouts=new Dictionary<string,Manifest>();
    readonly Dictionary<string,Manifest> serverStaging=new Dictionary<string,Manifest>();
    Manifest clientStage,waitingLayout;
    readonly Dictionary<string,Replica> replicas=new Dictionary<string,Replica>();
    readonly List<OwnerObject> owned=new List<OwnerObject>();
    Dictionary<string,string> lastSent=new Dictionary<string,string>();
    Transform replicaRoot;
    FieldInfo hotkeyField,containerField,previewField;
    MethodInfo getActive,pushWindow,resetPreview;
    uint nextToken,editToken,changeSequence;
    string editScope,requestScope,barrierScope,selectedId;
    float requestUntil,nextPing,nextPreview,nextPreviewKeepalive;
    int closedFrame=-1,selectionReleaseFrame=-1;
    bool submitted,selectionGranted;
    Transform editRoot,hiddenRoot;
    bool hiddenWasActive;
    IUserInterfaceWindow editWindow;
    Manifest editBase,knownLayout;
    readonly Dictionary<Component,string> editIds=new Dictionary<Component,string>();
    readonly Dictionary<string,Component> copies=new Dictionary<string,Component>();
    readonly Dictionary<string,string> copyBaseline=new Dictionary<string,string>();
    readonly Dictionary<string,uint> pendingLocal=new Dictionary<string,uint>();
    readonly Dictionary<string,EditGroup> serverGroups=new Dictionary<string,EditGroup>();
    readonly Dictionary<uint,Ghost> ghosts=new Dictionary<uint,Ghost>();
    string lastPreviewId,lastPreviewData;
    sealed class EditSession { public uint token,editor; public string selected; public float lastSeen,lastPreview; public bool closing; }
    sealed class PendingChange { public MpDecoratorChange change; public float deadline; }
    sealed class EditGroup
    {
        public string scope; public uint owner;
        public Dictionary<uint,EditSession> sessions=new Dictionary<uint,EditSession>();
        public Dictionary<string,uint> locks=new Dictionary<string,uint>();
        public Dictionary<string,PendingChange> pending=new Dictionary<string,PendingChange>();
    }
    sealed class Ghost
    {
        public GameObject go,hidden;
        public string id,style,model;
        public Vector3 position,scale;
        public Quaternion rotation;
        public float received;
        public readonly Dictionary<Renderer,bool> renderers=new Dictionary<Renderer,bool>();
        public readonly Dictionary<Collider,bool> colliders=new Dictionary<Collider,bool>();
        public readonly Dictionary<Light,bool> lights=new Dictionary<Light,bool>();
    }

    sealed class Manifest
    {
        public string scope; public uint revision; public int expected;
        public Dictionary<string,string> objects=new Dictionary<string,string>();
    }
    sealed class Replica { public GameObject go; public string data; public DaggerfallLoot loot; }
    sealed class OwnerObject
    {
        public string scope,id,fingerprint;
        public object propertyData;
        public int index;
        public Component component;
        public bool retired;
    }
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Install()
    {
        if(instance!=null) return;
        var go=new GameObject("DecoratorMultiplayerCompatibility"); DontDestroyOnLoad(go);
        instance=go.AddComponent<DecoratorMultiplayerCompatibility>();
    }
    void OnEnable()
    {
        SaveLoadManager.OnStartLoad+=StartLoad;
        PlayerEnterExit.OnPreTransition+=BeforeTransition;
        MultiplayerPropertyManager.CanVisit+=CanVisit;
        MultiplayerPropertyManager.RegisterOptionalPermission(PartyDecorationPermission,"Allow party members to decorate",
            "Modify your house and ship decorations while you are present.",Probe);
        Mirror.NetworkManager.ServerExtensionsReady+=InstallServer;
        Mirror.NetworkManager.ClientExtensionsReady+=InstallClient;
    }
    void OnDisable()
    {
        SaveLoadManager.OnStartLoad-=StartLoad;
        PlayerEnterExit.OnPreTransition-=BeforeTransition;
        MultiplayerPropertyManager.CanVisit-=CanVisit;
        MultiplayerPropertyManager.UnregisterOptionalPermission(PartyDecorationPermission);
        Mirror.NetworkManager.ServerExtensionsReady-=InstallServer;
        Mirror.NetworkManager.ClientExtensionsReady-=InstallClient;
        if(NetworkServer.active) foreach(var g in new List<EditGroup>(serverGroups.Values)) EndGroup(g,"Decoration editing ended.");
        ResetClient();
    }
    void StartLoad(SaveData_v1 s) { ResetClient(); owned.Clear(); }
    void ResetClient()
    {
        AbortLocalEditor(false); ClearGhosts(); DestroyReplicas(); RestoreManager();
        currentScope=null; sentScope=null; lastSent.Clear(); clientStage=null; waitingLayout=null; knownLayout=null;
        SetBarrier(null); editScope=null; editToken=0; requestScope=null; pendingLocal.Clear();
    }
    void SetBarrier(string scope)
    {
        if(barrierScope==scope) return;
        if(!string.IsNullOrEmpty(barrierScope)) MultiplayerPropertyStorage.SetClientExclusive(barrierScope,false);
        barrierScope=scope;
        if(!string.IsNullOrEmpty(scope)) MultiplayerPropertyStorage.SetClientExclusive(scope,true);
    }
    bool Probe()
    {
        var mods=ModManager.Instance;
        if(mods==null) return false;
        var mod=mods.GetModFromGUID(Guid);
        if(mod==null||!mod.Enabled) return false;
        if(managerType==null)
        {
            foreach(var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                managerType=assembly.GetType("Decorator.DecoratorManager",false);
                if(managerType==null) continue;
                placedType=assembly.GetType("Decorator.PlacedObject",false);
                dataType=assembly.GetType("Decorator.PlacedObjectData_v2",false);
                helperType=assembly.GetType("Decorator.DecoratorHelper",false);
                break;
            }
            if(managerType==null||placedType==null||dataType==null||helperType==null) { managerType=null; return false; }
            dataList=managerType.GetField("decoratorData",Fields);
            lootField=dataType.GetField("lootData",Fields);
            positionField=dataType.GetField("localPosition",Fields);
            rotationField=dataType.GetField("localRotation",Fields);
            scaleField=dataType.GetField("localScale",Fields);
            hotkeyField=managerType.GetField("HotKeyKeyCode",Fields);
            containerField=dataType.GetField("isContainer",Fields);
            getActive=managerType.GetMethod("GetActive",Fields,null,Type.EmptyTypes,null);
            pushWindow=managerType.GetMethod("PushWindow",Fields,null,new[]{typeof(Transform)},null);
            getData=placedType.GetMethod("GetData",Type.EmptyTypes);
            createObject=helperType.GetMethod("CreatePlacedObject",BindingFlags.Public|BindingFlags.Static,null,new[]{dataType,typeof(Transform),typeof(bool)},null);
            setObject=helperType.GetMethod("SetPlacedObject",BindingFlags.Public|BindingFlags.Static,null,new[]{dataType,typeof(GameObject)},null);
        }
        if(hotkeyField==null||containerField==null||getActive==null||pushWindow==null||dataList==null||lootField==null||positionField==null||rotationField==null||scaleField==null||getData==null||createObject==null||setObject==null) return false;
        if(manager==null) manager=UnityEngine.Object.FindObjectOfType(managerType) as MonoBehaviour;
        return manager!=null;
    }
    bool CanVisit(MpPropertyRecord property)
    {
        var mods=ModManager.Instance;
        var mod=mods!=null?mods.GetModFromGUID(Guid):null;
        if(mod==null||!mod.Enabled) return true;
        if(Probe()) return true;
        DaggerfallUI.AddHUDText("This Decorator version is not supported for property visits."); return false;
    }
    void DisableManager()
    {
        if(manager==null||disabledManager==manager) return;
        RestoreManager(); disabledManager=manager; originalEnabled=manager.enabled; manager.enabled=false;
    }
    void RestoreManager()
    {
        if(disabledManager!=null) disabledManager.enabled=originalEnabled;
        disabledManager=null;
    }
    static object Field(object value,string name)
    { return value==null?null:value.GetType().GetField(name,Fields)?.GetValue(value); }
    IEnumerable<object> PropertyData()
    {
        var list=manager!=null?dataList.GetValue(manager) as IList:null;
        if(list!=null) foreach(var data in list) if(data!=null) yield return data;
    }
    object ActiveData()
    {
        foreach(var data in PropertyData()) if(Field(data,"IsActive") is bool && (bool)Field(data,"IsActive") && Field(data,"Parent") is Transform) return data;
        return null;
    }
    // If the visitor also owns the same deed locally, the unmodified mod may
    // activate their own decorations on entry. Let the mod itself serialize
    // and deactivate those original objects. Guest replicas are never in this list.
    void SuppressOwnDecorations()
    {
        foreach(var data in PropertyData())
            if(Field(data,"IsActive") is bool && (bool)Field(data,"IsActive") && (Field(data,"Parent") as Transform)!=null)
                data.GetType().GetMethod("SetActive",new[]{typeof(bool)})?.Invoke(data,new object[]{false});
    }
    static bool InCabinOrHouse()
    {
        if(!GameManager.HasInstance) return false;
        var gm=GameManager.Instance;
        return gm!=null&&gm.PlayerEnterExit!=null&&gm.PlayerEnterExit.IsPlayerInsideBuilding&&gm.PlayerEnterExit.Interior!=null;
    }
    static bool EditorOpen()
    {
        var ui=DaggerfallUI.UIManager;
        var window=ui!=null?ui.TopWindow:null;
        return window!=null && window.GetType().Namespace=="Decorator";
    }
    void BeforeTransition(PlayerEnterExit.TransitionEventArgs e)
    {
        if(editWindow!=null || editRoot!=null) AbortLocalEditor(true);
        ClearGhosts();
        if(MultiplayerPropertyManager.IsCurrentOwner&&InCabinOrHouse()&&Probe())
            try { CaptureOwnerLayout(MultiplayerPropertyManager.CurrentScope,false); } catch(Exception ex) { Debug.LogWarning("[DecoratorMP] Transition capture: "+ex.Message); }
    }
    void Update()
    {
        if(!NetworkServer.active&&serverWasActive) { serverLayouts.Clear(); serverStaging.Clear(); serverGroups.Clear(); }
        if(NetworkServer.active) SweepGroups();
        if(!NetworkClient.active&&clientWasActive) ResetClient();
        serverWasActive=NetworkServer.active; clientWasActive=NetworkClient.active;
        if(Time.realtimeSinceStartup>=nextInstall)
        {
            nextInstall=Time.realtimeSinceStartup+1f;
            if(NetworkServer.active)
            {
                InstallServer();
                foreach(var k in new List<string>(serverLayouts.Keys)) if(!MultiplayerPropertyManager.ServerOwnsScope(k)) serverLayouts.Remove(k);
                foreach(var k in new List<string>(serverStaging.Keys)) if(!MultiplayerPropertyManager.ServerOwnsScope(k)) serverStaging.Remove(k);
            }
            if(NetworkClient.active) InstallClient();
        }
        if(!NetworkClient.active||!MultiplayerPropertyManager.IsConnected) return;
        // Hotkeys and window lifecycle must be processed every frame, not at
        // the slower manifest polling interval.
        if(SaveLoadManager.HasInstance&&SaveLoadManager.Instance.LoadInProgress) return;
        if(manager!=null && hotkeyField!=null)
            try
            {
                if(MultiplayerPropertyManager.IsGuest||MultiplayerPropertyManager.IsCurrentOwner) DisableManager(); else RestoreManager();
                TickEditor();
            }
            catch(Exception ex) { Debug.LogWarning("[DecoratorMP] Editor tick: "+ex); AbortLocalEditor(true); }
        if(Time.realtimeSinceStartup<nextTick) return;
        nextTick=Time.realtimeSinceStartup+0.35f;
        if(Time.realtimeSinceStartup>=nextProbe) { nextProbe=Time.realtimeSinceStartup+3f; if(!Probe()) { ResetClient(); return; } }
        if(manager==null||getData==null) return;
        string scope=MultiplayerPropertyManager.CurrentScope;
        bool guest=MultiplayerPropertyManager.IsGuest;
        try
        {
            if(scope!=currentScope)
            {
                AbortLocalEditor(true);
                SetBarrier(null); editToken=0; editScope=null; pendingLocal.Clear(); ClearGhosts();
                DestroyReplicas(); clientStage=null; waitingLayout=null; knownLayout=null;
                currentScope=scope; nextRequest=0; nextSend=0; sentScope=null;
            }
            if(guest || MultiplayerPropertyManager.IsCurrentOwner) DisableManager(); else RestoreManager();
            if(editRoot!=null) return;
            if(guest)
            {
                SuppressOwnDecorations();
                if(!InCabinOrHouse()) { DestroyReplicas(); return; }
                if(waitingLayout!=null&&!HasOpenReplicaInventory()) { ApplyManifest(waitingLayout); waitingLayout=null; }
                if(Time.realtimeSinceStartup>=nextRequest)
                { nextRequest=Time.realtimeSinceStartup+3f; NetworkClient.Send(new MpDecoratorRequest{scope=scope}); }
            }
            else if(MultiplayerPropertyManager.IsCurrentOwner&&InCabinOrHouse()&&!EditorOpen()&&barrierScope==null)
            {
                CaptureOwnerLayout(scope,true);
            }
        }
        catch(Exception ex) { Debug.LogError("[DecoratorMP] "+ex); }
    }
    string SerializeVisual(object data)
    {
        object loot=lootField.GetValue(data);
        try
        {
            lootField.SetValue(data,null);
            fsData json; var result=new fsSerializer().TrySerialize(dataType,data,out json);
            if(result.Failed) throw new InvalidOperationException(result.ToString());
            return fsJsonPrinter.CompressedJson(json);
        }
        finally { lootField.SetValue(data,loot); }
    }
    object DeserializeVisual(string json)
    {
        object result=null; var status=new fsSerializer().TryDeserialize(fsJsonParser.Parse(json),dataType,ref result);
        if(status.Failed||result==null) throw new InvalidOperationException(status.ToString());
        lootField.SetValue(result,null); return result;
    }
    Dictionary<string,string> CaptureLayout(string scope)
    {
        object data=ActiveData();
        var parent=Field(data,"Parent") as Transform;
        var interior=GameManager.Instance.PlayerEnterExit.Interior.transform;
        var snapshot=new Dictionary<string,string>();
        if(parent!=null)
        {
            for(int i=0;i<parent.childCount;i++)
            {
                var child=parent.GetChild(i);
                if(!child.gameObject.activeSelf) continue;
                var placed=child.GetComponent(placedType);
                if(placed==null) continue;
                object raw=getData.Invoke(placed,null);
                string fingerprint=SerializeVisual(raw);
                var record=owned.Find(x=>!x.retired&&x.scope==scope&&x.component==placed);
                if(record==null)
                    record=owned.Find(x=>!x.retired&&x.scope==scope&&x.component==null&&ReferenceEquals(x.propertyData,data)&&x.index==i&&x.fingerprint==fingerprint);
                if(record==null)
                {
                    record=new OwnerObject{scope=scope,id="d"+(++objectCounter),propertyData=data}; owned.Add(record);
                }
                record.component=placed; record.index=i; record.fingerprint=fingerprint;
                positionField.SetValue(raw,interior.InverseTransformPoint(child.position));
                rotationField.SetValue(raw,Quaternion.Inverse(interior.rotation)*child.rotation);
                // Interior root and Decorator parent use the same unit scale.
                scaleField.SetValue(raw,child.localScale);
                string visual=SerializeVisual(raw);
                if(visual.Length>MaxObjectText) throw new InvalidOperationException("Decoration data exceeds wire limit.");
                snapshot[record.id]=visual;
                var loot=child.GetComponent<DaggerfallLoot>();
                if(loot!=null && (bool)containerField.GetValue(raw))
                {
                    var captured=record;
                    MultiplayerPropertyStorage.RegisterCustomContainer(record.id,loot,items=>PersistCustom(captured,items));
                }
            }
            // A missing component while its data parent is still active was
            // deleted, not unloaded. Do not reuse its identity for new furniture.
            foreach(var record in owned)
                if(record.scope==scope&&ReferenceEquals(record.propertyData,data)&&!record.retired&&!snapshot.ContainsKey(record.id)) record.retired=true;
        }
        return snapshot;
    }
    void CaptureOwnerLayout(string scope,bool transmit)
    {
        var snapshot=CaptureLayout(scope);
        if(!transmit) return;
        if(snapshot.Count>MaxObjects) throw new InvalidOperationException("Too many decorations.");
        bool changed=sentScope!=scope||snapshot.Count!=lastSent.Count;
        if(!changed) foreach(var p in snapshot) { string old; if(!lastSent.TryGetValue(p.Key,out old)||old!=p.Value) { changed=true;break; } }
        if(!changed&&Time.realtimeSinceStartup<nextSend) return;
        nextSend=Time.realtimeSinceStartup+5f; sentScope=scope; lastSent=snapshot;
        uint rev=++revision;
        NetworkClient.Send(new MpDecoratorBegin{scope=scope,revision=rev,count=snapshot.Count});
        foreach(var p in snapshot) NetworkClient.Send(new MpDecoratorObject{scope=scope,revision=rev,id=p.Key,data=p.Value});
        NetworkClient.Send(new MpDecoratorEnd{scope=scope,revision=rev});
    }
    void PersistCustom(OwnerObject record,ItemData_v1[] items)
    {
        if(record.retired) throw new InvalidOperationException("The original decorated container was removed.");
        if(record.component!=null)
        {
            var live=record.component.GetComponent<DaggerfallLoot>();
            if(live!=null) { live.Items.DeserializeItems(items); return; }
        }
        var list=Field(record.propertyData,"ObjectData") as IList;
        if(list==null||record.index<0||record.index>=list.Count) throw new InvalidOperationException("Decorated container is not in the owner's saved layout.");
        var data=list[record.index];
        if(SerializeVisual(data)!=record.fingerprint) throw new InvalidOperationException("Decorated container identity changed; refusing to overwrite another object.");
        var saved=lootField.GetValue(data) as LootContainerData_v1;
        if(saved==null) saved=new LootContainerData_v1{containerType=LootContainerTypes.Nothing,containerImage=InventoryContainerImages.Shelves};
        saved.items=items; lootField.SetValue(data,saved);
        // The data type can be a struct in a different build; assign back to list.
        list[record.index]=data;
    }
    bool HasOpenReplicaInventory()
    {
        foreach(var r in replicas.Values)
        {
            if(r.loot==null) continue;
            var sync=r.loot.GetComponent<LootMultiplayer>();
            if(sync!=null&&sync.EditPending) return true;
            if(DaggerfallUI.Instance!=null&&DaggerfallUI.UIManager!=null&&DaggerfallUI.UIManager.ContainsWindow(DaggerfallUI.Instance.InventoryWindow)&&DaggerfallUI.Instance.InventoryWindow.LootTarget==r.loot) return true;
        }
        return false;
    }
    void DestroyReplicas()
    {
        foreach(var p in replicas) if(p.Value.loot!=null) MultiplayerPropertyStorage.UnregisterCustomContainer(p.Key,p.Value.loot);
        replicas.Clear();
        if(replicaRoot!=null) Destroy(replicaRoot.gameObject);
        replicaRoot=null;
    }
    void ApplyManifest(Manifest manifest)
    {
        if(!MultiplayerPropertyManager.IsGuest||manifest.scope!=MultiplayerPropertyManager.CurrentScope||!InCabinOrHouse()||!Probe()) return;
        var interior=GameManager.Instance.PlayerEnterExit.Interior.transform;
        if(replicaRoot==null||replicaRoot.parent!=interior)
        { DestroyReplicas(); replicaRoot=new GameObject("MP Property Decorations").transform; replicaRoot.SetParent(interior,false); }
        foreach(var key in new List<string>(replicas.Keys))
            if(!manifest.objects.ContainsKey(key))
            {
                var r=replicas[key]; if(r.loot!=null) MultiplayerPropertyStorage.UnregisterCustomContainer(key,r.loot);
                if(r.go!=null) Destroy(r.go); replicas.Remove(key);
            }
        foreach(var pair in manifest.objects)
        {
            Replica r; replicas.TryGetValue(pair.Key,out r);
            if(r==null||r.go==null)
            {
                var data=DeserializeVisual(pair.Value);
                var go=createObject.Invoke(null,new object[]{data,replicaRoot,false}) as GameObject;
                if(go==null) continue;
                r=new Replica{go=go,data=pair.Value}; replicas[pair.Key]=r;
            }
            else if(r.data!=pair.Value)
            {
                var data=DeserializeVisual(pair.Value);
                // Decorator's own update method handles transforms, light and functional
                // flags. Null lootData deliberately does not replace a bound inventory.
                setObject.Invoke(null,new object[]{data,r.go}); r.data=pair.Value;
            }
            var loot=r.go.GetComponent<DaggerfallLoot>();
            if(r.loot!=null&&r.loot!=loot) MultiplayerPropertyStorage.UnregisterCustomContainer(pair.Key,r.loot);
            r.loot=loot;
            if(loot!=null) MultiplayerPropertyStorage.RegisterCustomContainer(pair.Key,loot);
        }
    }
    void InstallServer()
    {
        if(!NetworkServer.active) return;
        NetworkServer.ReplaceHandler<MpDecoratorBegin>(ServerBegin);
        NetworkServer.ReplaceHandler<MpDecoratorObject>(ServerObject);
        NetworkServer.ReplaceHandler<MpDecoratorEnd>(ServerEnd);
        NetworkServer.ReplaceHandler<MpDecoratorRequest>(ServerRequest);
        NetworkServer.ReplaceHandler<MpDecoratorEditRequest>(ServerEditRequest);
        NetworkServer.ReplaceHandler<MpDecoratorEditCancel>(ServerEditCancel);
        NetworkServer.ReplaceHandler<MpDecoratorPing>(ServerPing);
        NetworkServer.ReplaceHandler<MpDecoratorSelect>(ServerSelect);
        NetworkServer.ReplaceHandler<MpDecoratorPreview>(ServerPreview);
        NetworkServer.ReplaceHandler<MpDecoratorChange>(ServerChange);
        NetworkServer.ReplaceHandler<MpDecoratorApplied>(ServerApplied);
    }
    void InstallClient()
    {
        if(!NetworkClient.active) return;
        NetworkClient.ReplaceHandler<MpDecoratorBegin>(ClientBegin);
        NetworkClient.ReplaceHandler<MpDecoratorObject>(ClientObject);
        NetworkClient.ReplaceHandler<MpDecoratorEnd>(ClientEnd);
        NetworkClient.ReplaceHandler<MpDecoratorEditState>(ClientEditState);
        NetworkClient.ReplaceHandler<MpDecoratorBarrier>(ClientBarrier);
        NetworkClient.ReplaceHandler<MpDecoratorSelected>(ClientSelected);
        NetworkClient.ReplaceHandler<MpDecoratorPreview>(ClientPreview);
        NetworkClient.ReplaceHandler<MpDecoratorApply>(ClientApply);
        NetworkClient.ReplaceHandler<MpDecoratorApplied>(ClientApplied);
    }
    bool FromOwner(NetworkConnection conn,string scope)
    {
        MpPropertyRecord r;
        return conn!=null&&conn.isReady&&conn.identity!=null&&MultiplayerPropertyManager.TryParseScope(scope,out r)&&
            r.owner==conn.identity.netId&&MultiplayerPropertyManager.ServerCanUseScope(r.owner,scope);
    }
    void ServerBegin(NetworkConnection conn,MpDecoratorBegin m)
    {
        if(!FromOwner(conn,m.scope)||serverGroups.ContainsKey(m.scope)||m.count<0||m.count>MaxObjects) return;
        serverStaging[m.scope]=new Manifest{scope=m.scope,revision=m.revision,expected=m.count};
    }
    void ServerObject(NetworkConnection conn,MpDecoratorObject m)
    {
        Manifest stage;
        if(!FromOwner(conn,m.scope)||serverGroups.ContainsKey(m.scope)||!serverStaging.TryGetValue(m.scope,out stage)||stage.revision!=m.revision||stage.objects.Count>=stage.expected||
            string.IsNullOrEmpty(m.id)||m.id.Length>32||string.IsNullOrEmpty(m.data)||m.data.Length>MaxObjectText) return;
        stage.objects[m.id]=m.data;
    }
    void ServerEnd(NetworkConnection conn,MpDecoratorEnd m)
    {
        Manifest stage;
        if(!FromOwner(conn,m.scope)||serverGroups.ContainsKey(m.scope)||!serverStaging.TryGetValue(m.scope,out stage)||stage.revision!=m.revision||stage.objects.Count!=stage.expected) return;
        serverStaging.Remove(m.scope); serverLayouts[m.scope]=stage;
        foreach(var peer in NetworkServer.connections.Values)
            if(peer!=null&&peer.isReady&&peer.identity!=null&&peer.identity.netId!=conn.identity.netId&&MultiplayerPropertyManager.ServerCanUseScope(peer.identity.netId,m.scope,false)) SendManifest(peer,stage);
    }
    void ServerRequest(NetworkConnection conn,MpDecoratorRequest m)
    {
        Manifest layout;
        if(conn!=null&&conn.isReady&&conn.identity!=null&&MultiplayerPropertyManager.ServerCanUseScope(conn.identity.netId,m.scope,false))
        {
            conn.Send(new MpDecoratorBarrier{scope=m.scope,active=serverGroups.ContainsKey(m.scope)});
            if(serverLayouts.TryGetValue(m.scope,out layout)) SendManifest(conn,layout);
        }
    }
    static void SendManifest(NetworkConnection conn,Manifest m)
    {
        conn.Send(new MpDecoratorBegin{scope=m.scope,revision=m.revision,count=m.objects.Count});
        foreach(var p in m.objects) conn.Send(new MpDecoratorObject{scope=m.scope,revision=m.revision,id=p.Key,data=p.Value});
        conn.Send(new MpDecoratorEnd{scope=m.scope,revision=m.revision});
    }
    void ClientBegin(MpDecoratorBegin m)
    {
        if(m.scope!=MultiplayerPropertyManager.CurrentScope||m.count<0||m.count>MaxObjects) return;
        clientStage=new Manifest{scope=m.scope,revision=m.revision,expected=m.count};
    }
    void ClientObject(MpDecoratorObject m)
    {
        if(clientStage==null||clientStage.scope!=m.scope||clientStage.revision!=m.revision||clientStage.objects.Count>=clientStage.expected||string.IsNullOrEmpty(m.id)||m.id.Length>32||string.IsNullOrEmpty(m.data)||m.data.Length>MaxObjectText) return;
        clientStage.objects[m.id]=m.data;
    }
    void ClientEnd(MpDecoratorEnd m)
    {
        if(clientStage==null||clientStage.scope!=m.scope||clientStage.revision!=m.revision||clientStage.objects.Count!=clientStage.expected) return;
        knownLayout=clientStage; waitingLayout=clientStage; clientStage=null;
        if(editToken!=0 && !submitted && editRoot==null && requestScope==editScope) TryOpenEditor();
    }

    // Editor sessions are independent. The only property-wide barrier is on
    // real storage transactions; different objects may be edited concurrently.
    void TickEditor()
    {
        if(!GameManager.HasInstance) return;
        string scope=MultiplayerPropertyManager.CurrentScope;
        if(editToken!=0 && !submitted && Time.realtimeSinceStartup>=nextPing)
        {
            nextPing=Time.realtimeSinceStartup+2f;
            NetworkClient.Send(new MpDecoratorPing{scope=editScope,token=editToken});
        }
        if(editRoot!=null)
        {
            var ui=DaggerfallUI.UIManager;
            if(scope!=editScope || !MultiplayerPropertyManager.ClientCanUsePermission(editScope,PartyDecorationPermission) || !InCabinOrHouse())
            { AbortLocalEditor(true); return; }
            if(editWindow!=null && ui.ContainsWindow(editWindow) && ui.TopWindow==editWindow && Input.GetKeyUp((KeyCode)hotkeyField.GetValue(manager))) ui.PopWindow();
            return;
        }
        if(requestScope!=null && Time.realtimeSinceStartup>=requestUntil)
        { AbortLocalEditor(true); requestScope=null; }
        if(string.IsNullOrEmpty(scope)||scope!=currentScope||!InCabinOrHouse()||editToken!=0||requestScope!=null||submitted) return;
        if(GameManager.IsGamePaused||!GameManager.Instance.IsPlayerOnHUD) return;
        if(!Input.GetKeyUp((KeyCode)hotkeyField.GetValue(manager))) return;
        if(!MultiplayerPropertyManager.ClientCanUsePermission(scope,PartyDecorationPermission))
        { DaggerfallUI.AddHUDText("The owner must be present and allow party decoration."); return; }
        if(MultiplayerPropertyStorage.HasLocalPendingEdit(scope)||MultiplayerPropertyStorage.HasOpenPropertyInventory(scope)||HasOpenReplicaInventory())
        { DaggerfallUI.AddHUDText("Close storage before decorating."); return; }
        if(MultiplayerPropertyManager.IsCurrentOwner && barrierScope==null)
        {
            getActive.Invoke(manager,null);
            nextSend=0; CaptureOwnerLayout(scope,true);
        }
        requestScope=scope; requestUntil=Time.realtimeSinceStartup+8f;
        NetworkClient.Send(new MpDecoratorEditRequest{scope=scope});
    }
    void TryOpenEditor()
    {
        if(requestScope!=editScope||waitingLayout==null||waitingLayout.scope!=editScope||!InCabinOrHouse()||!GameManager.Instance.IsPlayerOnHUD||
            MultiplayerPropertyStorage.HasLocalPendingEdit(editScope)||MultiplayerPropertyStorage.HasOpenPropertyInventory(editScope)||!MultiplayerPropertyManager.ClientCanUsePermission(editScope,PartyDecorationPermission))
        { AbortLocalEditor(true); return; }
        try
        {
            editBase=new Manifest{scope=editScope,objects=new Dictionary<string,string>(waitingLayout.objects)};
            waitingLayout=null; requestScope=null; closedFrame=-1; selectionGranted=false;
            var interior=GameManager.Instance.PlayerEnterExit.Interior.transform;
            editRoot=new GameObject("MP Property Edit Copies").transform;
            editRoot.SetParent(interior,false);
            editIds.Clear(); copies.Clear(); copyBaseline.Clear(); pendingLocal.Clear();
            foreach(var pair in editBase.objects) SetCopy(pair.Key,pair.Value);
            // Even a previously empty house needs a real owner root, so a
            // guest can add furniture while the owner is also editing.
            if(MultiplayerPropertyManager.IsCurrentOwner) getActive.Invoke(manager,null);
            hiddenRoot=MultiplayerPropertyManager.IsGuest?replicaRoot:(Field(ActiveData(),"Parent") as Transform);
            if(hiddenRoot!=null) { hiddenWasActive=hiddenRoot.gameObject.activeSelf; hiddenRoot.gameObject.SetActive(false); }
            pushWindow.Invoke(manager,new object[]{editRoot});
            editWindow=DaggerfallUI.UIManager.TopWindow;
            if(editWindow==null || editWindow.GetType().FullName!="Decorator.DecoratorWindow") throw new InvalidOperationException("Editor did not open.");
            previewField=editWindow.GetType().GetField("previewGo",Fields);
            resetPreview=editWindow.GetType().GetMethod("ResetPreview",Fields,null,Type.EmptyTypes,null);
            if(previewField==null||resetPreview==null) throw new InvalidOperationException("Unsupported Decorator editor version.");
        }
        catch(Exception ex) { Debug.LogWarning("[DecoratorMP] Editor open: "+ex); AbortLocalEditor(true); }
    }
    string CopyVisual(Component c) { return SerializeVisual(getData.Invoke(c,null)); }
    void SetCopy(string id,string visual)
    {
        if(editRoot==null) return;
        Component c; copies.TryGetValue(id,out c);
        if(visual==null)
        {
            if(c!=null) { editIds.Remove(c); c.gameObject.SetActive(false); c.transform.SetParent(null); Destroy(c.gameObject); }
            copies.Remove(id); copyBaseline.Remove(id); return;
        }
        var raw=DeserializeVisual(visual);
        if(c==null)
        {
            var go=createObject.Invoke(null,new object[]{raw,editRoot,false}) as GameObject;
            if(go==null) throw new InvalidOperationException("Unable to create editing copy.");
            c=go.GetComponent(placedType);
            if(c==null) { Destroy(go); throw new InvalidOperationException("Missing placed object on copy."); }
            copies[id]=c; editIds[c]=id;
        }
        else setObject.Invoke(null,new object[]{raw,c.gameObject});
        copyBaseline[id]=CopyVisual(c);
    }
    GameObject CurrentPreview()
    { return editWindow!=null&&previewField!=null?previewField.GetValue(editWindow) as GameObject:null; }
    string CopyId(GameObject go)
    {
        if(go==null||editRoot==null||go.transform.parent!=editRoot) return null;
        var c=go.GetComponent(placedType); string id;
        return c!=null&&editIds.TryGetValue(c,out id)?id:null;
    }
    void CancelSelection(string id,string visual)
    {
        if(selectedId==id)
        {
            if(CopyId(CurrentPreview())==id) resetPreview.Invoke(editWindow,null);
            selectedId=null; selectionGranted=false; selectionReleaseFrame=-1;
            SendPreview(null,null,true);
            if(NetworkClient.active&&editToken!=0) NetworkClient.Send(new MpDecoratorSelect{scope=editScope,token=editToken,id=null});
        }
        SetCopy(id,visual);
    }
    void ClearEditingCopies()
    {
        if(hiddenRoot!=null) hiddenRoot.gameObject.SetActive(hiddenWasActive);
        hiddenRoot=null;
        if(editRoot!=null) { editRoot.gameObject.SetActive(false); Destroy(editRoot.gameObject); }
        editRoot=null; editWindow=null; editIds.Clear(); copies.Clear(); copyBaseline.Clear(); editBase=null; closedFrame=-1;
        selectedId=null; selectionGranted=false; selectionReleaseFrame=-1; lastPreviewId=null; lastPreviewData=null;
    }
    void AbortLocalEditor(bool notifyServer)
    {
        var ui=editWindow!=null&&GameManager.HasInstance?DaggerfallUI.UIManager:null;
        if(editWindow!=null&&ui!=null)
            while(ui.ContainsWindow(editWindow)&&ui.WindowCount>0) ui.PopWindow();
        ClearEditingCopies();
        if(notifyServer&&NetworkClient.active&&editToken!=0&&!submitted)
        {
            NetworkClient.Send(new MpDecoratorEditCancel{scope=editScope,token=editToken}); submitted=true;
        }
        requestScope=null;
        if(!notifyServer) submitted=false;
    }
    static uint Fingerprint(string data)
    {
        if(data==null) return 0;
        unchecked { uint h=2166136261; foreach(char c in data) { h^=c; h*=16777619; } return h; }
    }
    void SubmitChange(string id,bool existed,string old,string data)
    {
        if(pendingLocal.ContainsKey(id)||editToken==0||submitted) return;
        if(data!=null&&data.Length>MaxObjectText) throw new InvalidOperationException("Decoration data exceeds limit.");
        uint seq=++changeSequence; pendingLocal[id]=seq;
        NetworkClient.Send(new MpDecoratorChange{scope=editScope,token=editToken,sequence=seq,id=id,existed=existed,expected=Fingerprint(old),data=data});
    }
    void CommitSelection(string id)
    {
        if(id==null||editBase==null||pendingLocal.ContainsKey(id)) return;
        string old,baseline; Component c;
        if(!editBase.objects.TryGetValue(id,out old)||!copies.TryGetValue(id,out c)) return;
        string visual=c!=null?CopyVisual(c):null;
        copyBaseline.TryGetValue(id,out baseline);
        if(visual!=baseline) SubmitChange(id,true,old,visual);
    }
    void ScanNewObjects()
    {
        foreach(Transform child in editRoot)
        {
            var c=child.GetComponent(placedType);
            if(c==null||editIds.ContainsKey(c)) continue;
            // Decorator creates confirmed new objects under Parent; the unconfirmed
            // placement preview is parented to the player, never to editRoot.
            string id="e"+editToken+"_"+(++objectCounter);
            string visual=CopyVisual(c); editIds[c]=id; copies[id]=c; copyBaseline[id]=visual;
            SubmitChange(id,false,null,visual);
        }
    }
    void LateUpdate()
    {
        if(!NetworkClient.active||!MultiplayerPropertyManager.IsConnected||!GameManager.HasInstance) return;
        try
        {
            if(editRoot!=null&&editWindow!=null)
            {
                if(!MultiplayerPropertyManager.ClientCanUsePermission(editScope,PartyDecorationPermission))
                { AbortLocalEditor(true); return; }
                bool open=DaggerfallUI.UIManager.ContainsWindow(editWindow);
                if(!open&&closedFrame<0) closedFrame=Time.frameCount;
                else
                {
                    var preview=open?CurrentPreview():null;
                    string id=CopyId(preview);
                    if(id!=selectedId)
                    {
                        // Delete uses Unity Destroy(), which may not have
                        // completed in the same frame as the UI callback.
                        // Keep the old server lock until that frame settles.
                        if(selectedId!=null && selectionReleaseFrame<0)
                        {
                            selectionReleaseFrame=Time.frameCount;
                            SendPreview(null,null,true); ScanNewObjects(); TickGhosts(); return;
                        }
                        if(selectionReleaseFrame==Time.frameCount) { TickGhosts(); return; }
                        selectionReleaseFrame=-1;
                        CommitSelection(selectedId);
                        selectedId=id; selectionGranted=false;
                        SendPreview(null,null,true);
                        if(id!=null && pendingLocal.ContainsKey(id))
                        {
                            string original; editBase.objects.TryGetValue(id,out original);
                            CancelSelection(id,original);
                            preview=null;
                        }
                        else NetworkClient.Send(new MpDecoratorSelect{scope=editScope,token=editToken,id=id});
                    }
                    else selectionReleaseFrame=-1;
                    ScanNewObjects();
                    if(open)
                    {
                        if(preview!=null && (selectedId==null||selectionGranted)) SendLivePreview(preview);
                        else SendPreview(null,null,false);
                    }
                    else
                    {
                        SendPreview(null,null,true);
                        ClearEditingCopies();
                        NetworkClient.Send(new MpDecoratorEditCancel{scope=editScope,token=editToken}); submitted=true;
                    }
                }
            }
            TickGhosts();
        }
        catch(Exception ex) { Debug.LogWarning("[DecoratorMP] Live editor: "+ex); AbortLocalEditor(true); }
    }
    void SendLivePreview(GameObject go)
    {
        if(Time.realtimeSinceStartup<nextPreview) return;
        var c=go.GetComponent(placedType); if(c==null||!InCabinOrHouse()) return;
        var raw=getData.Invoke(c,null); var interior=GameManager.Instance.PlayerEnterExit.Interior.transform;
        positionField.SetValue(raw,interior.InverseTransformPoint(go.transform.position));
        rotationField.SetValue(raw,Quaternion.Inverse(interior.rotation)*go.transform.rotation);
        scaleField.SetValue(raw,go.transform.localScale);
        // Preview lighting is driven directly by the editor, not its saved data.
        var light=go.GetComponentInChildren<Light>(true);
        if(light!=null)
        {
            SetDataField(raw,"isLight",light.enabled);
            SetDataField(raw,"lightType",light.type); SetDataField(raw,"lightColor",light.color);
            SetDataField(raw,"lightIntensity",light.intensity); SetDataField(raw,"lightSpotAngle",light.spotAngle);
            SetDataField(raw,"lightVerticalRotation",light.transform.localEulerAngles.x);
            SetDataField(raw,"lightHorizontalRotation",light.transform.localEulerAngles.y);
        }
        string data=SerializeVisual(raw);
        if(data.Length<=MaxObjectText) SendPreview(selectedId,data,false);
    }
    void SetDataField(object raw,string name,object value) { dataType.GetField(name,Fields)?.SetValue(raw,value); }
    void SendPreview(string id,string data,bool force)
    {
        if(editToken==0||submitted||!NetworkClient.active) return;
        if(data==null && lastPreviewData==null) return;
        if(!force && data!=null && Time.realtimeSinceStartup<nextPreview) return;
        // 12.5 Hz maximum while moving; stationary previews use a slower
        // keepalive. Reliable ordering prevents stale previews after a commit.
        nextPreview=Time.realtimeSinceStartup+0.08f;
        if(!force&&data!=null&&id==lastPreviewId&&data==lastPreviewData&&Time.realtimeSinceStartup<nextPreviewKeepalive) return;
        nextPreviewKeepalive=Time.realtimeSinceStartup+0.5f;
        lastPreviewId=id; lastPreviewData=data;
        NetworkClient.Send(new MpDecoratorPreview{scope=editScope,token=editToken,id=id,data=data});
    }

    static NetworkConnection FindPeer(uint id)
    {
        foreach(var c in NetworkServer.connections.Values) if(c!=null&&c.isReady&&c.identity!=null&&c.identity.netId==id) return c;
        return null;
    }
    static bool ValidId(string id)
    {
        if(string.IsNullOrEmpty(id)||id.Length>32) return false;
        foreach(char c in id) if(!char.IsLetterOrDigit(c)&&c!='_') return false;
        return true;
    }
    static bool ValidVisual(string data) { return data!=null && data.Length>0 && data.Length<=MaxObjectText; }
    void BroadcastBarrier(EditGroup g,bool active)
    {
        foreach(var peer in NetworkServer.connections.Values)
            if(peer!=null&&peer.isReady&&peer.identity!=null&&MultiplayerPropertyManager.ServerAtScope(peer.identity.netId,g.scope))
                peer.Send(new MpDecoratorBarrier{scope=g.scope,active=active});
    }
    void BroadcastPreview(EditGroup g,EditSession session,string id,string data)
    {
        var msg=new MpDecoratorPreview{scope=g.scope,token=session.token,editor=session.editor,id=id,data=data};
        foreach(var peer in NetworkServer.connections.Values)
            if(peer!=null&&peer.isReady&&peer.identity!=null&&peer.identity.netId!=session.editor&&MultiplayerPropertyManager.ServerCanUseScope(peer.identity.netId,g.scope,false)) peer.Send(msg);
    }
    void ReleaseSelection(EditGroup g,EditSession e)
    {
        uint token;
        if(e.selected!=null&&g.locks.TryGetValue(e.selected,out token)&&token==e.token) g.locks.Remove(e.selected);
        e.selected=null; BroadcastPreview(g,e,null,null);
    }
    void CloseSession(EditGroup g,EditSession e,string notice)
    {
        if(!e.closing) { e.closing=true; ReleaseSelection(g,e); }
        foreach(var p in g.pending.Values) if(p.change.token==e.token) return;
        g.sessions.Remove(e.token);
        var peer=FindPeer(e.editor);
        if(peer!=null) peer.Send(new MpDecoratorEditState{scope=g.scope,token=e.token,active=false,notice=notice});
    }
    void EndGroup(EditGroup g,string notice)
    {
        serverGroups.Remove(g.scope);
        foreach(var e in g.sessions.Values)
        {
            BroadcastPreview(g,e,null,null);
            var peer=FindPeer(e.editor); if(peer!=null) peer.Send(new MpDecoratorEditState{scope=g.scope,token=e.token,active=false,notice=notice});
        }
        g.sessions.Clear(); g.pending.Clear(); g.locks.Clear();
        MultiplayerPropertyStorage.ServerEndExclusive(g.scope); BroadcastBarrier(g,false);
    }
    void SweepGroups()
    {
        float now=Time.realtimeSinceStartup;
        foreach(var g in new List<EditGroup>(serverGroups.Values))
        {
            if(!MultiplayerPropertyManager.ServerCanUseScope(g.owner,g.scope)||FindPeer(g.owner)==null)
            { EndGroup(g,"Property owner left; decoration editing ended."); continue; }
            foreach(var p in new List<PendingChange>(g.pending.Values))
                if(now>=p.deadline) CompleteChange(g,p,false,null,"The owner did not acknowledge the change.");
            foreach(var e in new List<EditSession>(g.sessions.Values))
                if(e.closing||now-e.lastSeen>30f||FindPeer(e.editor)==null||!MultiplayerPropertyManager.ServerCanUsePermission(e.editor,g.scope,PartyDecorationPermission)) CloseSession(g,e,"Decoration editing ended.");
            if(g.sessions.Count==0&&g.pending.Count==0) EndGroup(g,null);
        }
    }
    void ServerEditRequest(NetworkConnection conn,MpDecoratorEditRequest m)
    {
        if(conn==null||!conn.isReady||conn.identity==null||string.IsNullOrEmpty(m.scope)) return;
        uint editor=conn.identity.netId; MpPropertyRecord r; Manifest layout;
        if(!MultiplayerPropertyManager.TryParseScope(m.scope,out r)||!MultiplayerPropertyManager.ServerCanUsePermission(editor,m.scope,PartyDecorationPermission)||!serverLayouts.TryGetValue(m.scope,out layout))
        { conn.Send(new MpDecoratorEditState{scope=m.scope,notice="The owner must allow party decoration, and the property must be ready."}); return; }
        EditGroup g;
        if(!serverGroups.TryGetValue(m.scope,out g))
        {
            if(!MultiplayerPropertyStorage.ServerTryBeginExclusive(m.scope))
            { conn.Send(new MpDecoratorEditState{scope=m.scope,notice="Property storage is busy."}); return; }
            g=new EditGroup{scope=m.scope,owner=r.owner}; serverGroups.Add(m.scope,g); serverStaging.Remove(m.scope); BroadcastBarrier(g,true);
        }
        foreach(var old in g.sessions.Values) if(old.editor==editor)
        { conn.Send(new MpDecoratorEditState{scope=m.scope,notice="Your previous editing session is still finishing."}); return; }
        uint token=++nextToken; if(token==0) token=++nextToken;
        var e=new EditSession{token=token,editor=editor,lastSeen=Time.realtimeSinceStartup}; g.sessions.Add(token,e);
        conn.Send(new MpDecoratorBarrier{scope=m.scope,active=true});
        conn.Send(new MpDecoratorEditState{scope=m.scope,token=token,active=true});
        SendManifest(conn,layout);
    }
    bool Session(NetworkConnection conn,string scope,uint token,out EditGroup g,out EditSession e)
    {
        g=null; e=null;
        return conn!=null&&conn.isReady&&conn.identity!=null&&scope!=null&&serverGroups.TryGetValue(scope,out g)&&g.sessions.TryGetValue(token,out e)&&
            !e.closing&&e.editor==conn.identity.netId&&MultiplayerPropertyManager.ServerCanUsePermission(e.editor,scope,PartyDecorationPermission);
    }
    void ServerPing(NetworkConnection conn,MpDecoratorPing m)
    { EditGroup g; EditSession e; if(Session(conn,m.scope,m.token,out g,out e)) e.lastSeen=Time.realtimeSinceStartup; }
    void ServerEditCancel(NetworkConnection conn,MpDecoratorEditCancel m)
    {
        EditGroup g; EditSession e;
        if(conn!=null && conn.identity!=null && m.scope!=null && serverGroups.TryGetValue(m.scope,out g) &&
            g.sessions.TryGetValue(m.token,out e) && e.editor==conn.identity.netId) CloseSession(g,e,null);
    }
    void ServerSelect(NetworkConnection conn,MpDecoratorSelect m)
    {
        EditGroup g; EditSession e; if(!Session(conn,m.scope,m.token,out g,out e)) return;
        e.lastSeen=Time.realtimeSinceStartup; ReleaseSelection(g,e);
        if(string.IsNullOrEmpty(m.id)) return;
        Manifest layout; bool grant=ValidId(m.id)&&serverLayouts.TryGetValue(m.scope,out layout)&&layout.objects.ContainsKey(m.id)&&!g.locks.ContainsKey(m.id)&&!g.pending.ContainsKey(m.id);
        if(grant) { g.locks.Add(m.id,e.token); e.selected=m.id; }
        conn.Send(new MpDecoratorSelected{scope=m.scope,token=m.token,id=m.id,granted=grant});
    }
    void ServerPreview(NetworkConnection conn,MpDecoratorPreview m)
    {
        EditGroup g; EditSession e; if(!Session(conn,m.scope,m.token,out g,out e)) return;
        if(m.data==null) { BroadcastPreview(g,e,null,null); return; }
        if(!ValidVisual(m.data)||m.id!=e.selected||Time.realtimeSinceStartup-e.lastPreview<0.045f) return;
        e.lastSeen=e.lastPreview=Time.realtimeSinceStartup; BroadcastPreview(g,e,m.id,m.data);
    }
    void RejectChange(NetworkConnection peer,MpDecoratorChange m,string current,string notice)
    { if(peer!=null) peer.Send(new MpDecoratorApplied{scope=m.scope,token=m.token,sequence=m.sequence,id=m.id,data=current,accepted=false,notice=notice}); }
    void ServerChange(NetworkConnection conn,MpDecoratorChange m)
    {
        EditGroup g; EditSession e; Manifest layout;
        if(!Session(conn,m.scope,m.token,out g,out e)||!ValidId(m.id)||!serverLayouts.TryGetValue(m.scope,out layout)) return;
        string current; bool exists=layout.objects.TryGetValue(m.id,out current);
        uint lockToken;
        bool allowed=exists?m.existed&&e.selected==m.id&&g.locks.TryGetValue(m.id,out lockToken)&&lockToken==e.token&&Fingerprint(current)==m.expected:
            !m.existed&&m.data!=null&&m.id.StartsWith("e"+m.token+"_",StringComparison.Ordinal)&&layout.objects.Count+g.pending.Count<MaxObjects;
        if(!allowed||g.pending.ContainsKey(m.id)||(m.data!=null&&!ValidVisual(m.data)))
        { RejectChange(conn,m,current,"Furniture changed or is being edited by another player."); return; }
        if(m.data==null)
        {
            foreach(var protectedId in MultiplayerPropertyStorage.ServerProtectedCustomKeys(m.scope)) if(protectedId==m.id)
            { RejectChange(conn,m,current,"Empty the storage container before removing it."); return; }
        }
        var owner=FindPeer(g.owner);
        if(owner==null) { RejectChange(conn,m,current,"Property owner left."); return; }
        e.lastSeen=Time.realtimeSinceStartup;
        g.pending.Add(m.id,new PendingChange{change=m,deadline=Time.realtimeSinceStartup+25f});
        owner.Send(new MpDecoratorApply{scope=m.scope,editor=e.editor,token=m.token,sequence=m.sequence,id=m.id,existed=m.existed,expected=m.expected,data=m.data});
    }
    void ServerApplied(NetworkConnection conn,MpDecoratorApplied m)
    {
        EditGroup g; PendingChange pending;
        if(conn==null||conn.identity==null||m.scope==null||!serverGroups.TryGetValue(m.scope,out g)||g.owner!=conn.identity.netId||!ValidId(m.id)||
           !g.pending.TryGetValue(m.id,out pending)||pending.change.token!=m.token||pending.change.sequence!=m.sequence) return;
        bool ok=m.accepted&&m.data==pending.change.data;
        string notice=m.notice;
        if(notice!=null&&notice.Length>512) notice=notice.Substring(0,512);
        CompleteChange(g,pending,ok,m.data,notice);
    }
    void CompleteChange(EditGroup g,PendingChange pending,bool ok,string visual,string notice)
    {
        var m=pending.change; g.pending.Remove(m.id);
        Manifest layout; if(!serverLayouts.TryGetValue(g.scope,out layout)) ok=false;
        if(ok && visual==null && !MultiplayerPropertyStorage.ServerRetireEmptyCustomContainer(g.scope,m.id))
        { ok=false; notice="Storage container could not be retired."; }
        if(ok)
        {
            if(visual==null) layout.objects.Remove(m.id); else layout.objects[m.id]=visual;
            layout.revision++;
            var result=new MpDecoratorApplied{scope=g.scope,token=m.token,sequence=m.sequence,id=m.id,accepted=true,data=visual};
            foreach(var peer in NetworkServer.connections.Values)
                if(peer!=null&&peer.isReady&&peer.identity!=null&&MultiplayerPropertyManager.ServerCanUseScope(peer.identity.netId,g.scope,false)) peer.Send(result);
        }
        else
        {
            string current=null; if(layout!=null) layout.objects.TryGetValue(m.id,out current);
            EditSession sender; if(g.sessions.TryGetValue(m.token,out sender)) RejectChange(FindPeer(sender.editor),m,current,notice??"The owner rejected the change.");
        }
        EditSession e; if(g.sessions.TryGetValue(m.token,out e)&&e.closing) CloseSession(g,e,null);
    }
    void ClientBarrier(MpDecoratorBarrier m)
    {
        if(m.active&&m.scope==MultiplayerPropertyManager.CurrentScope) SetBarrier(m.scope);
        else if(!m.active&&barrierScope==m.scope) { SetBarrier(null); nextSend=0; nextRequest=0; ClearGhosts(); }
    }
    void ClientEditState(MpDecoratorEditState m)
    {
        if(m.scope!=MultiplayerPropertyManager.CurrentScope&&m.scope!=editScope) return;
        if(m.active)
        {
            if(editToken==m.token&&editScope==m.scope) return;
            editScope=m.scope; editToken=m.token; submitted=false; waitingLayout=null; nextPing=0;
            if(requestScope!=m.scope) AbortLocalEditor(true);
        }
        else if(m.token==0) requestScope=null;
        else if(m.token==editToken&&m.scope==editScope)
        { AbortLocalEditor(false); editScope=null; editToken=0; pendingLocal.Clear(); nextRequest=0; }
        if(!string.IsNullOrEmpty(m.notice)) DaggerfallUI.AddHUDText(m.notice);
    }
    void ClientSelected(MpDecoratorSelected m)
    {
        if(m.scope!=editScope||m.token!=editToken||editRoot==null||selectedId!=m.id) return;
        selectionGranted=m.granted;
        if(!m.granted)
        {
            string visual; editBase.objects.TryGetValue(m.id,out visual); CancelSelection(m.id,visual);
            DaggerfallUI.AddHUDText("Another player is editing this object, or it is still synchronizing.");
        }
    }
    static IEnumerable<Transform> Children(Transform parent)
    { foreach(Transform child in parent) yield return child; }
    static bool AnyInventoryOpen()
    {
        return DaggerfallUI.Instance!=null&&DaggerfallUI.UIManager!=null&&DaggerfallUI.Instance.InventoryWindow!=null&&
            DaggerfallUI.UIManager.ContainsWindow(DaggerfallUI.Instance.InventoryWindow);
    }
    void ClientApply(MpDecoratorApply m)
    {
        bool ok=false; string visual=null,notice=null;
        try
        {
            if(m.editor!=MultiplayerPropertyManager.LocalPlayerId && !MultiplayerPropertyManager.GetLocalPermission(PartyDecorationPermission))
                throw new InvalidOperationException("The owner no longer allows party decoration.");
            if(m.scope!=MultiplayerPropertyManager.CurrentScope||barrierScope!=m.scope||!MultiplayerPropertyManager.IsCurrentOwner||!InCabinOrHouse()||!Probe()||
                MultiplayerPropertyStorage.HasLocalPendingEdit(m.scope)||AnyInventoryOpen()||!MultiplayerPropertyStorage.FlushOwnerSnapshots())
                throw new InvalidOperationException("The owner's property or storage is busy.");
            // Restore rendering/collision state before changing the real object.
            foreach(var pair in new List<KeyValuePair<uint,Ghost>>(ghosts)) if(pair.Value.id==m.id) RemoveGhost(pair.Key);
            // Resolve one object only. Other players' changes must never be
            // undone by applying an editor's old whole-layout snapshot.
            var parent=getActive.Invoke(manager,null) as Transform; var property=ActiveData();
            if(parent==null||property==null) throw new InvalidOperationException("Owner's decoration data is unavailable.");
            string published;
            if(sentScope!=m.scope || (m.existed ? !lastSent.TryGetValue(m.id,out published)||Fingerprint(published)!=m.expected : lastSent.ContainsKey(m.id)))
                throw new InvalidOperationException("The owner's published layout does not match the edit baseline.");
            var record=owned.Find(x=>x.scope==m.scope&&x.id==m.id&&!x.retired&&x.component!=null&&x.component.transform.parent==parent);
            if(m.existed!=(record!=null)) throw new InvalidOperationException("Owner's decoration identity changed.");
            if(record!=null && !string.IsNullOrEmpty(record.fingerprint) && CopyVisual(record.component)!=record.fingerprint)
                throw new InvalidOperationException("The owner's furniture changed outside the editing protocol.");
            var interior=GameManager.Instance.PlayerEnterExit.Interior.transform;
            object raw=m.data!=null?DeserializeVisual(m.data):null;
            if(record!=null)
            {
                var loot=record.component.GetComponent<DaggerfallLoot>();
                if(loot!=null && (raw==null ? loot.Items.Count>0 : !(bool)containerField.GetValue(raw)))
                    throw new InvalidOperationException("Storage containers cannot be deleted while nonempty or converted to other objects.");
                if(raw!=null)
                {
                    var old=getData.Invoke(record.component,null);
                    foreach(string field in new[]{"modelID","archive","record"}) if(!Equals(Field(old,field),Field(raw,field))) throw new InvalidOperationException("Changing an existing object's model is not supported.");
                }
            }
            if(raw==null)
            {
                if(record==null) throw new InvalidOperationException("Missing decoration.");
                var loot=record.component.GetComponent<DaggerfallLoot>();
                if(loot!=null) MultiplayerPropertyStorage.UnregisterCustomContainer(m.id,loot);
                record.retired=true; record.component.gameObject.SetActive(false); record.component.transform.SetParent(null); Destroy(record.component.gameObject);
            }
            else
            {
                var pos=(Vector3)positionField.GetValue(raw); var rot=(Quaternion)rotationField.GetValue(raw);
                positionField.SetValue(raw,parent.InverseTransformPoint(interior.TransformPoint(pos)));
                rotationField.SetValue(raw,Quaternion.Inverse(parent.rotation)*interior.rotation*rot);
                if(record==null)
                {
                    var previousChildren=new HashSet<Transform>(); foreach(Transform child in parent) previousChildren.Add(child);
                    try
                    {
                        var go=createObject.Invoke(null,new object[]{raw,parent,false}) as GameObject;
                        if(go==null) throw new InvalidOperationException("Unable to create decoration.");
                        var c=go.GetComponent(placedType); if(c==null) throw new InvalidOperationException("Missing placed object.");
                        record=new OwnerObject{scope=m.scope,id=m.id,propertyData=property,component=c}; owned.Add(record);
                    }
                    catch
                    {
                        foreach(Transform child in new List<Transform>(Children(parent)))
                            if(!previousChildren.Contains(child)) { child.gameObject.SetActive(false); child.SetParent(null); Destroy(child.gameObject); }
                        throw;
                    }
                }
                else
                {
                    var before=getData.Invoke(record.component,null);
                    try { setObject.Invoke(null,new object[]{raw,record.component.gameObject}); }
                    catch
                    {
                        try { setObject.Invoke(null,new object[]{before,record.component.gameObject}); }
                        catch(Exception rollback) { Debug.LogError("[DecoratorMP] Could not restore furniture after a failed change: "+rollback); }
                        throw;
                    }
                }
                var loot=record.component.GetComponent<DaggerfallLoot>();
                if(loot!=null)
                {
                    var captured=record;
                    MultiplayerPropertyStorage.RegisterCustomContainer(m.id,loot,items=>PersistCustom(captured,items));
                }
                // The wire representation is in interior-local coordinates;
                // applying it does not depend on the owner's floating origin.
                visual=m.data;
            }
            if(visual==null) lastSent.Remove(m.id); else lastSent[m.id]=visual;
            ok=true;
            // Keep the owner's unloaded-container persistence index/fingerprint
            // correct even if they leave immediately after this commit.
            try { CaptureLayout(m.scope); }
            catch(Exception capture) { Debug.LogWarning("[DecoratorMP] Owner metadata refresh: "+capture); }
        }
        catch(Exception ex) { notice=ex.Message; Debug.LogWarning("[DecoratorMP] Owner change: "+ex); }
        NetworkClient.Send(new MpDecoratorApplied{scope=m.scope,token=m.token,sequence=m.sequence,id=m.id,accepted=ok,data=visual,notice=ok?null:"The owner could not apply the decoration change: "+notice});
    }
    void ClientApplied(MpDecoratorApplied m)
    {
        if(m.scope!=MultiplayerPropertyManager.CurrentScope||!ValidId(m.id)) return;
        try
        {
            // Clear preview suppression before updating a visible object.
            foreach(var pair in new List<KeyValuePair<uint,Ghost>>(ghosts)) if(pair.Value.id==m.id) RemoveGhost(pair.Key);
            bool mine=m.token==editToken; uint seq;
            if(mine&&pendingLocal.TryGetValue(m.id,out seq)&&seq==m.sequence) pendingLocal.Remove(m.id);
            if(knownLayout!=null&&knownLayout.scope==m.scope)
            {
                if(m.data==null) knownLayout.objects.Remove(m.id); else knownLayout.objects[m.id]=m.data;
                if(MultiplayerPropertyManager.IsGuest) waitingLayout=knownLayout;
            }
            if(editRoot!=null&&editBase!=null)
            {
                if(m.data==null) editBase.objects.Remove(m.id); else editBase.objects[m.id]=m.data;
                if(selectedId==m.id) CancelSelection(m.id,m.data); else SetCopy(m.id,m.data);
            }
            if(!m.accepted&&mine&&!string.IsNullOrEmpty(m.notice)) DaggerfallUI.AddHUDText(m.notice);
        }
        catch(Exception ex) { Debug.LogWarning("[DecoratorMP] Change receipt: "+ex); AbortLocalEditor(true); }
    }

    // Preview replicas never participate in loot, interaction or save data.
    GameObject VisibleOriginal(string id)
    {
        if(string.IsNullOrEmpty(id)) return null;
        if(editRoot!=null) { Component c; return copies.TryGetValue(id,out c)&&c!=null?c.gameObject:null; }
        if(MultiplayerPropertyManager.IsGuest) { Replica r; return replicas.TryGetValue(id,out r)?r.go:null; }
        var owner=owned.Find(x=>x.scope==MultiplayerPropertyManager.CurrentScope&&x.id==id&&!x.retired&&x.component!=null);
        return owner!=null?owner.component.gameObject:null;
    }
    void RestoreGhostOriginal(Ghost g)
    {
        foreach(var p in g.renderers) if(p.Key!=null) p.Key.enabled=p.Value;
        foreach(var p in g.colliders) if(p.Key!=null) p.Key.enabled=p.Value;
        foreach(var p in g.lights) if(p.Key!=null) p.Key.enabled=p.Value;
        g.renderers.Clear(); g.colliders.Clear(); g.lights.Clear(); g.hidden=null;
    }
    void HideGhostOriginal(Ghost g)
    {
        var target=VisibleOriginal(g.id); if(target==g.hidden) return;
        RestoreGhostOriginal(g); if(target==null) return;
        g.hidden=target;
        foreach(var r in target.GetComponentsInChildren<Renderer>(true)) { g.renderers[r]=r.enabled; r.enabled=false; }
        foreach(var c in target.GetComponentsInChildren<Collider>(true)) { g.colliders[c]=c.enabled; c.enabled=false; }
        foreach(var l in target.GetComponentsInChildren<Light>(true)) { g.lights[l]=l.enabled; l.enabled=false; }
    }
    void RemoveGhost(uint token)
    {
        Ghost g; if(!ghosts.TryGetValue(token,out g)) return;
        RestoreGhostOriginal(g); if(g.go!=null) { g.go.SetActive(false); Destroy(g.go); } ghosts.Remove(token);
    }
    void ClearGhosts() { foreach(var token in new List<uint>(ghosts.Keys)) RemoveGhost(token); }
    void ClientPreview(MpDecoratorPreview m)
    {
        if(m.scope!=MultiplayerPropertyManager.CurrentScope||m.editor==MultiplayerPropertyManager.LocalPlayerId) return;
        if(m.data==null) { RemoveGhost(m.token); return; }
        if(!ValidVisual(m.data)||!InCabinOrHouse()||!Probe()) return;
        try
        {
            var raw=DeserializeVisual(m.data);
            // A ghost never carries container or service capabilities, even
            // if the selected real piece is a wardrobe or spellmaker.
            containerField.SetValue(raw,false); SetDataField(raw,"isPotionMaker",false); SetDataField(raw,"isSpellMaker",false); SetDataField(raw,"isItemMaker",false);
            var pos=(Vector3)positionField.GetValue(raw); var rot=(Quaternion)rotationField.GetValue(raw); var scale=(Vector3)scaleField.GetValue(raw);
            positionField.SetValue(raw,Vector3.zero); rotationField.SetValue(raw,Quaternion.identity); scaleField.SetValue(raw,Vector3.one);
            string style=SerializeVisual(raw);
            string model=Field(raw,"modelID")+":"+Field(raw,"archive")+":"+Field(raw,"record");
            Ghost g; ghosts.TryGetValue(m.token,out g);
            if(g==null||g.go==null||g.id!=m.id||g.model!=model)
            {
                // Recreate only if model or selected object changes, not for motion.
                Vector3 start=pos; Quaternion startRot=rot; Vector3 startScale=scale;
                if(g!=null&&g.go!=null&&g.id==m.id) { start=g.go.transform.localPosition; startRot=g.go.transform.localRotation; startScale=g.go.transform.localScale; }
                RemoveGhost(m.token);
                var interior=GameManager.Instance.PlayerEnterExit.Interior.transform;
                var go=createObject.Invoke(null,new object[]{raw,interior,false}) as GameObject;
                if(go==null) return;
                DisablePreviewInteraction(go);
                go.transform.localPosition=start; go.transform.localRotation=startRot; go.transform.localScale=startScale;
                g=new Ghost{go=go,id=m.id,style=style,model=model}; ghosts[m.token]=g;
            }
            else if(g.style!=style)
            {
                var t=g.go.transform;
                var start=t.localPosition; var startRot=t.localRotation; var startScale=t.localScale;
                setObject.Invoke(null,new object[]{raw,g.go}); DisablePreviewInteraction(g.go);
                t.localPosition=start; t.localRotation=startRot; t.localScale=startScale; g.style=style;
            }
            g.position=pos; g.rotation=rot; g.scale=scale; g.received=Time.realtimeSinceStartup; HideGhostOriginal(g);
        }
        catch(Exception ex) { RemoveGhost(m.token); Debug.LogWarning("[DecoratorMP] Preview: "+ex.Message); }
    }
    static void DisablePreviewInteraction(GameObject go)
    {
        foreach(var collider in go.GetComponentsInChildren<Collider>(true)) collider.enabled=false;
        foreach(var t in go.GetComponentsInChildren<Transform>(true)) t.gameObject.layer=2;
    }
    void TickGhosts()
    {
        float amount=1f-Mathf.Exp(-18f*Time.unscaledDeltaTime);
        foreach(var pair in new List<KeyValuePair<uint,Ghost>>(ghosts))
        {
            var g=pair.Value;
            if(g.go==null||!InCabinOrHouse()||Time.realtimeSinceStartup-g.received>2f) { RemoveGhost(pair.Key); continue; }
            HideGhostOriginal(g);
            g.go.transform.localPosition=Vector3.Lerp(g.go.transform.localPosition,g.position,amount);
            g.go.transform.localRotation=Quaternion.Slerp(g.go.transform.localRotation,g.rotation,amount);
            g.go.transform.localScale=Vector3.Lerp(g.go.transform.localScale,g.scale,amount);
        }
    }
}
