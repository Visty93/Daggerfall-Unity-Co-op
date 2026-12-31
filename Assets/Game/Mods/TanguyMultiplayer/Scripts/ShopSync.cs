// Independent party shop registry. Never touches LootCatcher, LootMultiplayer or WorldContainerSync.
using System;
using System.Collections.Generic;
using System.Text;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.Entity;
using DaggerfallWorkshop.Game.Items;
using DaggerfallWorkshop.Game.Serialization;
using DaggerfallWorkshop.Utility;
using DaggerfallConnect;
using FullSerializer;
using Mirror;
using UnityEngine;

public struct MpShopRequest : NetworkMessage
{
    public ulong request, party, epoch, revision;
    public int map, building;
    public string key;
    public int[] rows, amounts; // null = open; otherwise consume these exact stock lines
}
public struct MpShopReply : NetworkMessage
{
    public ulong request, revision, generation;
    public int status; // 1 generate, 2 snapshot follows, 3 rejected, 4 consumed
    public string reason;
}
public struct MpShopChunk : NetworkMessage
{
    public ulong request;
    public int index, total;
    public string text;
}

public struct MpShopChanged : NetworkMessage
{
    public ulong party, generation, revision;
    public string key;
    public int[] ids, counts;
}

public sealed class ShopSync : MonoBehaviour
{
    const int MaxRows = 512, MaxChunk = 3500, MaxChunks = 400, MaxCommitRows = 128;
    const int MaxShops = 4096;
    static ShopSync instance;
    bool serverRegistered, clientRegistered;
    ulong sequence, nextRevision;
    sealed class Clock { public ulong Epoch, Day; }
    sealed class Stock
    {
        public ulong Party, Day, Revision, Generation;
        public Row[] Rows;
        public uint Seeder;
        public ulong SeedRequest, SeedEpoch, SeedDay;
        public int SeedMap, SeedBuilding;
        public float SeedExpires;
        public Buffer SeedBuffer;
    }
    [Serializable] public sealed class Row
    {
        public int id, template, group, groupIndex, count;
        public string fingerprint, typeName, payload, potionEffect;
    }
    [Serializable] sealed class Batch { public Row[] rows; }
    sealed class Buffer
    {
        int total = -1, next;
        StringBuilder builder = new StringBuilder();
        public bool Accept(MpShopChunk c)
        {
            if (c.total < 1 || c.total > MaxChunks || c.index != next || c.text == null || c.text.Length > MaxChunk ||
                (total != -1 && total != c.total)) return false;
            total = c.total; next++; builder.Append(c.text); return true;
        }
        public bool Complete { get { return total > 0 && next == total; } }
        public Row[] Decode()
        {
            if (!Complete) return null;
            try
            {
                var batch = JsonUtility.FromJson<Batch>(Encoding.UTF8.GetString(Convert.FromBase64String(builder.ToString())));
                return batch == null ? null : batch.rows;
            }
            catch { return null; }
        }
    }
    internal sealed class Visible
    {
        public int Id, Count;
        public ulong Uid;
        public DaggerfallUnityItem Item;
        public bool Stackable;
    }
    public sealed class Session
    {
        public readonly ItemCollection View = new ItemCollection();
        internal ulong Party, Epoch, Revision, Generation;
        internal int Map, Building;
        internal string Key;
        internal DaggerfallLoot Shelf;
        internal bool Closed, Stale;
        internal bool Waiting;
        public Action Changed;
        public ItemCollection Basket;
        internal readonly List<Visible> Rows = new List<Visible>();
        public bool Pending { get { return Waiting; } }
        public void Close() { Closed = true; Changed = null; Basket = null; }
    }
    sealed class Pending
    {
        public ulong Id;
        public float Deadline;
        public Session Session;
        public Action<ItemCollection> Generate;
        public Action<Session> Open;
        public Action<bool> Commit;
        public Buffer Buffer;
        public int[] Ids, Counts;
    }
    readonly Dictionary<ulong, Clock> clocks = new Dictionary<ulong, Clock>();
    readonly Dictionary<string, Stock> stocks = new Dictionary<string, Stock>();
    readonly Dictionary<uint, ulong> requests = new Dictionary<uint, ulong>();
    readonly Dictionary<uint, Stock> seeding = new Dictionary<uint, Stock>();
    Pending pending;
    Session activeSession;
    float nextSweep;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Boot()
    {
        if (instance != null) return;
        var go = new GameObject("MP Party Shops"); DontDestroyOnLoad(go); go.AddComponent<ShopSync>();
    }
    void Awake()
    {
        if (instance != null && instance != this) { Destroy(gameObject); return; }
        instance = this;
        Mirror.NetworkManager.ServerExtensionsReady += RegisterServer;
        Mirror.NetworkManager.ClientExtensionsReady += RegisterClient;
        Mirror.NetworkManager.SessionStopped += ResetSession;
        SaveLoadManager.OnStartLoad += Loading;
        if (NetworkServer.active) RegisterServer(); if (NetworkClient.active) RegisterClient();
    }
    void OnDestroy()
    {
        if (instance != this) return;
        Mirror.NetworkManager.ServerExtensionsReady -= RegisterServer;
        Mirror.NetworkManager.ClientExtensionsReady -= RegisterClient;
        Mirror.NetworkManager.SessionStopped -= ResetSession;
        SaveLoadManager.OnStartLoad -= Loading;
        if (serverRegistered && NetworkServer.active) { NetworkServer.UnregisterHandler<MpShopRequest>(); NetworkServer.UnregisterHandler<MpShopChunk>(); }
        if (clientRegistered && NetworkClient.active) { NetworkClient.UnregisterHandler<MpShopReply>(); NetworkClient.UnregisterHandler<MpShopChunk>(); NetworkClient.UnregisterHandler<MpShopChanged>(); }
        instance = null;
    }
    void RegisterServer()
    {
        if (serverRegistered) return; serverRegistered = true;
        NetworkServer.RegisterHandler<MpShopRequest>(OnRequest);
        NetworkServer.RegisterHandler<MpShopChunk>(OnSeedChunk);
    }
    void RegisterClient()
    {
        if (clientRegistered) return; clientRegistered = true;
        NetworkClient.RegisterHandler<MpShopReply>(OnReply);
        NetworkClient.RegisterHandler<MpShopChunk>(OnSnapshotChunk);
        NetworkClient.RegisterHandler<MpShopChanged>(OnChanged);
    }
    void ResetSession()
    {
        if(activeSession!=null)activeSession.Close();activeSession=null;
        FailPending("Shop session ended."); serverRegistered = clientRegistered = false;
        stocks.Clear(); clocks.Clear(); requests.Clear(); seeding.Clear(); sequence = nextRevision = 0;
    }
    void Loading(SaveData_v1 data) { if(activeSession!=null)activeSession.Close();activeSession=null; if (pending != null) { pending.Session.Close(); FailPending(null); } }
    void Update()
    {
        if (pending != null && Time.unscaledTime > pending.Deadline) FailPending("Shop request timed out. Reopen the shelf.");
        if (!NetworkServer.active || Time.unscaledTime < nextSweep) return;
        nextSweep = Time.unscaledTime + 15;
        foreach (var pair in new List<KeyValuePair<uint, Stock>>(seeding))
            if (Time.unscaledTime > pair.Value.SeedExpires || !NetworkServer.spawned.ContainsKey(pair.Key)) ReleaseSeed(pair.Value);
        foreach (var id in new List<uint>(requests.Keys)) if (!NetworkServer.spawned.ContainsKey(id)) requests.Remove(id);
        // Do not clean up stock on area exit or leadership change, only dissolved parties.
        foreach (ulong party in new List<ulong>(clocks.Keys))
            if (MultiplayerPartyManager.ServerGetPartyConnectionsByPartyId(party).Count == 0)
            {
                clocks.Remove(party);
                foreach (var pair in new List<KeyValuePair<string, Stock>>(stocks))
                    if (pair.Value.Party == party) { ReleaseSeed(pair.Value); stocks.Remove(pair.Key); }
            }
    }
    public static void ObservePartyDate(ulong party, ulong epoch, ulong seconds)
    {
        if (instance == null || !NetworkServer.active || party == 0 || epoch == 0) return;
        Clock c;
        if (!instance.clocks.TryGetValue(party, out c)) instance.clocks.Add(party, c = new Clock());
        c.Epoch = epoch;
        ulong newDay = Math.Max(c.Day, seconds / (ulong)DaggerfallDateTime.SecondsPerDay);
        if(newDay>c.Day)
        {
            c.Day=newDay;
            // Old days need not occupy memory; high-water time prevents rollback restocking.
            foreach(var pair in new List<KeyValuePair<string,Stock>>(instance.stocks))
                if(pair.Value.Party==party && pair.Value.Day<newDay)
                { instance.ReleaseSeed(pair.Value);instance.stocks.Remove(pair.Key); }
        }
    }
    static bool Identity(DaggerfallLoot shelf, out int map, out int building, out string key)
    {
        map = building = 0; key = null;
        if (shelf == null || shelf.ContainerType != LootContainerTypes.ShopShelves || !GameManager.HasInstance || MultiplayerPropertyManager.IsScoped) return false;
        var ee = GameManager.Instance.PlayerEnterExit; var gps = GameManager.Instance.PlayerGPS;
        if (ee == null || gps == null || !ee.IsPlayerInsideBuilding || ee.Interior == null || !shelf.transform.IsChildOf(ee.Interior.transform)) return false;
        map = gps.CurrentMapID; building = ee.BuildingDiscoveryData.buildingKey;
        if (map < 0 || building <= 0 || shelf.LoadID == 0) return false;
        Vector3 p = shelf.transform.position - ee.Interior.transform.position;
        key = map + ":" + building + ":" + shelf.LoadID + ":" + Mathf.RoundToInt(p.x * 20) + ":" + Mathf.RoundToInt(p.y * 20) + ":" + Mathf.RoundToInt(p.z * 20);
        return true;
    }
    static bool StillValid(Session s)
    {
        int map, building; string key; ulong party, epoch;
        return s != null && !s.Closed && NetworkClient.active && Identity(s.Shelf, out map, out building, out key) && key == s.Key &&
            MultiplayerPartyManager.TryGetLocalShopRoute(out party, out epoch) && party == s.Party && epoch == s.Epoch && TimeCatcher.IsPostLoadAuthoritativeTimeReady;
    }
    // True means intercepted; false leaves the existing single-player/disabled path untouched.
    public static bool TryOpen(DaggerfallLoot shelf, Action<ItemCollection> generate, Action<Session> opened)
    {
        if (!NetworkClient.active || !NetworkClient.ready) return false;
        ulong party, epoch; int map, building; string key;
        MultiplayerPartyManager.PartyClientState route;
        if (!MultiplayerPartyManager.TryGetLocalWorldSimulationState(out route) || route == null)
        { DaggerfallUI.AddHUDText("Party settings are still synchronizing. Try again."); return true; }
        if (!route.ShopSyncEnabled || route.MemberCount < 2) return false;
        if (!Identity(shelf, out map, out building, out key)) return false;
        if (instance == null || !MultiplayerPartyManager.TryGetLocalShopRoute(out party, out epoch) || !TimeCatcher.IsPostLoadAuthoritativeTimeReady)
        { DaggerfallUI.AddHUDText("Party shop time is synchronizing. Try again."); return true; }
        if (instance.pending != null) { DaggerfallUI.AddHUDText("Shop synchronization in progress."); return true; }
        var s = new Session { Party = party, Epoch = epoch, Map = map, Building = building, Key = key, Shelf = shelf };
        var p = new Pending { Id = ++instance.sequence, Deadline = Time.unscaledTime + 15, Session = s, Generate = generate, Open = opened };
        instance.pending = p;
        NetworkClient.Send(Request(p));
        return true;
    }
    static MpShopRequest Request(Pending p)
    {
        var s = p.Session;
        return new MpShopRequest { request = p.Id, party = s.Party, epoch = s.Epoch, key = s.Key, map = s.Map, building = s.Building,
            revision = s.Generation, rows = p.Ids, amounts = p.Counts };
    }
    static bool Route(NetworkConnection conn, MpShopRequest m, out Clock clock)
    {
        clock = null; ulong party, epoch;
        if (conn == null || conn.identity == null || !conn.isReady || m.request == 0 || string.IsNullOrEmpty(m.key) || m.key.Length > 128 ||
            m.building <= 0 || m.map < 0 || !m.key.StartsWith(m.map + ":" + m.building + ":", StringComparison.Ordinal)) return false;
        var pos = conn.identity.GetComponent<PositionMultiplayer>();
        if (pos == null || pos.EnemyInterestState != PositionMultiplayer.PartyLocationState.BuildingInterior ||
            pos.EnemyInterestBuildingKey != m.building || pos.NpcBuildingRevealMapID != m.map) return false;
        return MultiplayerPartyManager.ServerTryGetShopRoute(conn.identity.netId, out party, out epoch) && party == m.party && epoch == m.epoch &&
            instance.clocks.TryGetValue(party, out clock) && clock.Epoch == epoch;
    }
    static void Reply(NetworkConnection conn, ulong request, int status, ulong revision = 0, string reason = null, ulong generation = 0)
    { if (conn != null && conn.isReady) conn.Send(new MpShopReply { request = request, status = status, revision = revision, reason = reason, generation=generation }); }
    void OnRequest(NetworkConnection conn, MpShopRequest m)
    {
        Clock clock;
        if (!Route(conn, m, out clock)) { Reply(conn, m.request, 3, 0, "Party shop location/time changed or not ready. Reopen the shelf."); return; }
        uint player = conn.identity.netId; ulong last;
        if (requests.TryGetValue(player, out last) && m.request <= last) { Reply(conn, m.request, 3); return; }
        requests[player] = m.request;
        string key = m.party + "|" + m.key;
        Stock stock;
        if (!stocks.TryGetValue(key, out stock))
        {
            if (m.rows != null || stocks.Count >= MaxShops) { Reply(conn,m.request,3); return; }
            stocks[key] = stock = new Stock { Party = m.party };
        }
        if (m.rows != null)
        {
            // No client-provided replacement inventory or prices. Validate ALL lines before removing any.
            if (stock.Rows == null || stock.Day != clock.Day || stock.Generation != m.revision || m.amounts == null ||
                m.rows.Length == 0 || m.rows.Length > MaxCommitRows || m.rows.Length != m.amounts.Length)
            { Reply(conn,m.request,3,0,"Shop stock changed. No gold was taken; reopen the shelf."); return; }
            var seen = new HashSet<int>();
            for (int i=0;i<m.rows.Length;i++)
            {
                int id=m.rows[i], n=m.amounts[i];
                if (id < 0 || id >= stock.Rows.Length || !seen.Add(id) || n <= 0 || stock.Rows[id].count < n)
                { Reply(conn,m.request,3,0,"An item is no longer available. Reopen the shelf."); return; }
            }
            for (int i=0;i<m.rows.Length;i++) stock.Rows[m.rows[i]].count -= m.amounts[i];
            stock.Revision = ++nextRevision;
            Debug.Log("[ShopSync] Consumed " + m.rows.Length + " stock lines party=" + stock.Party + " shelf=" + m.key + " revision=" + stock.Revision);
            Reply(conn,m.request,4,stock.Revision);
            var counts=new int[m.rows.Length];for(int i=0;i<counts.Length;i++)counts[i]=stock.Rows[m.rows[i]].count;
            // Other clients can continue browsing and can buy unrelated lines; server validates quantities, not stale snapshots.
            foreach(var peer in MultiplayerPartyManager.ServerGetPartyConnectionsByPartyId(stock.Party))
                if(peer!=null && peer.isReady && peer.identity!=null && peer.identity.netId!=player)
                    peer.Send(new MpShopChanged{party=stock.Party,key=m.key,generation=stock.Generation,revision=stock.Revision,ids=m.rows,counts=counts});
            return;
        }
        if (stock.Rows != null && stock.Day == clock.Day) { SendSnapshot(conn,m.request,stock); return; }
        if (stock.Seeder != 0 && stock.SeedExpires > Time.unscaledTime) { Reply(conn,m.request,3,0,"Another party member is stocking this shelf. Try again.");return; }
        ReleaseSeed(stock); Stock old;
        if (seeding.TryGetValue(player,out old)) ReleaseSeed(old);
        stock.Seeder=player; stock.SeedRequest=m.request; stock.SeedDay=clock.Day; stock.SeedEpoch=m.epoch;
        stock.SeedMap=m.map; stock.SeedBuilding=m.building; stock.SeedExpires=Time.unscaledTime+15; stock.SeedBuffer=new Buffer(); seeding[player]=stock;
        Reply(conn,m.request,1);
    }
    void ReleaseSeed(Stock stock)
    {
        if (stock.Seeder != 0) seeding.Remove(stock.Seeder);
        stock.Seeder=0; stock.SeedBuffer=null;
    }
    void OnSeedChunk(NetworkConnection conn, MpShopChunk chunk)
    {
        Stock s; ulong party, epoch; Clock clock;
        if (conn == null || conn.identity == null || !seeding.TryGetValue(conn.identity.netId,out s) || s.SeedRequest != chunk.request) return;
        var pos=conn.identity.GetComponent<PositionMultiplayer>();
        if (pos==null || pos.EnemyInterestState!=PositionMultiplayer.PartyLocationState.BuildingInterior || pos.EnemyInterestBuildingKey!=s.SeedBuilding || pos.NpcBuildingRevealMapID!=s.SeedMap || Time.unscaledTime>s.SeedExpires || !MultiplayerPartyManager.ServerTryGetShopRoute(conn.identity.netId,out party,out epoch) || party!=s.Party || epoch!=s.SeedEpoch ||
            !clocks.TryGetValue(party,out clock) || clock.Epoch!=epoch || clock.Day!=s.SeedDay || !s.SeedBuffer.Accept(chunk))
        { ReleaseSeed(s); Reply(conn,chunk.request,3);return; }
        if (!s.SeedBuffer.Complete) return;
        Row[] rows=s.SeedBuffer.Decode();
        if (!ValidSeed(rows)) { ReleaseSeed(s); Reply(conn,chunk.request,3,0,"Invalid shop stock.");return; }
        for (int i=0;i<rows.Length;i++) rows[i].id=i;
        s.Rows=rows;s.Day=s.SeedDay;s.Revision=++nextRevision;s.Generation=s.Revision;ReleaseSeed(s);
        Debug.Log("[ShopSync] Stock generated party=" + s.Party + " day=" + s.Day + " lines=" + rows.Length + " generation=" + s.Generation);
        SendSnapshot(conn,chunk.request,s);
    }
    static bool ValidSeed(Row[] rows)
    {
        if(rows==null || rows.Length>MaxRows) return false;
        foreach(var row in rows)
            if(row==null || row.count<=0 || row.count>100000 || row.template<0 || row.groupIndex<0 || !Enum.IsDefined(typeof(ItemGroups),row.group) ||
                string.IsNullOrEmpty(row.payload) || row.payload.Length>16384 || row.fingerprint==null || row.fingerprint.Length>4096 || row.typeName==null || row.typeName.Length>512 || (row.potionEffect!=null && row.potionEffect.Length>512)) return false;
        return true;
    }
    static string Encode(Row[] rows) { return Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonUtility.ToJson(new Batch { rows=rows }))); }
    static void SendChunks(ulong request,string text,Action<MpShopChunk> send)
    {
        int total=(text.Length+MaxChunk-1)/MaxChunk;
        if(total<1 || total>MaxChunks) throw new InvalidOperationException("Shop stock exceeds the transfer limit");
        for(int i=0;i<total;i++) send(new MpShopChunk { request=request,index=i,total=total,text=text.Substring(i*MaxChunk,Math.Min(MaxChunk,text.Length-i*MaxChunk)) });
    }
    void SendSnapshot(NetworkConnection conn,ulong request,Stock stock)
    {
        string text=Encode(stock.Rows); if((text.Length+MaxChunk-1)/MaxChunk>MaxChunks){Reply(conn,request,3);return;}
        Reply(conn,request,2,stock.Revision,null,stock.Generation); SendChunks(request,text,c=>conn.Send(c));
    }
    // Only the concrete save schema is accepted; arbitrary serialized type/reference
    // metadata is not needed for non-quest shop items and must not be instantiated.
    static bool SafeItemJson(string json)
    {
        return !string.IsNullOrEmpty(json) && json.Length<=16384 &&
            !json.Contains("\"$type\"") && !json.Contains("\"$ref\"") && !json.Contains("\"$id\"");
    }
    static Row[] Capture(ItemCollection items)
    {
        var list=new List<Row>();
        for(int i=0;i<items.Count;i++)
        {
            var item=items.GetItem(i); if(item==null || item.IsQuestItem || item.IsSummoned) continue;
            try
            {
            var data=item.GetSaveData(); data.uid=0;
            fsData serialized; var result=new fsSerializer().TrySerialize(typeof(ItemData_v1),data,out serialized);
            if(result.Failed) continue;
            string savedJson=fsJsonPrinter.CompressedJson(serialized);
            if(!SafeItemJson(savedJson))continue;
            var row=new Row { template=item.TemplateIndex, group=(int)item.ItemGroup, groupIndex=item.GroupIndex,count=item.stackCount,
                fingerprint=item.TemplateIndex>ItemHelper.LastDFTemplate?JsonUtility.ToJson(item.ItemTemplate):"",
                typeName=item.GetType().FullName+"|"+item.GetType().Assembly.GetName().Name, payload=Convert.ToBase64String(Encoding.UTF8.GetBytes(savedJson)) };
            if(data.potionRecipe!=0)
            {
                var broker=GameManager.Instance.EntityEffectBroker;
                var recipe=broker.GetPotionRecipe(data.potionRecipe);
                var effect=recipe==null?null:broker.GetPotionRecipeEffect(recipe);
                if(effect==null) continue;
                row.potionEffect=effect.Key;
            }
            if(ValidSeed(new[]{row})) list.Add(row);
            }
            catch(Exception ex){Debug.LogWarning("[ShopSync] Skipping unrepresentable shop item: "+ex.Message);}
        }
        return list.ToArray();
    }
    static DaggerfallUnityItem Materialize(Row row)
    {
        if(row==null || row.count<=0) return null;
        var helper=DaggerfallUnity.Instance.ItemHelper; ItemGroups group=(ItemGroups)row.group;
        var entity=GameManager.Instance.PlayerEntity; bool custom=row.template>ItemHelper.LastDFTemplate;
        if(group==ItemGroups.MensClothing && entity.Gender==Genders.Female || group==ItemGroups.WomensClothing && entity.Gender==Genders.Male) return null;
        try
        {
            if(custom && Array.IndexOf(helper.GetCustomItemsForGroup(group),row.template)<0) return null;
            var template=helper.GetItemTemplate(group,row.groupIndex);
            if(template.index!=row.template || custom && JsonUtility.ToJson(template)!=row.fingerprint) return null;
            Type type=typeof(DaggerfallUnityItem), registered;
            if(custom && helper.GetCustomItemClass(row.template,out registered) && registered!=null) type=registered;
            if(type.FullName+"|"+type.Assembly.GetName().Name!=row.typeName || !typeof(DaggerfallUnityItem).IsAssignableFrom(type)) return null;
            string savedJson=Encoding.UTF8.GetString(Convert.FromBase64String(row.payload));
            if(!SafeItemJson(savedJson))return null;
            object obj=null; var result=new fsSerializer().TryDeserialize(fsJsonParser.Parse(savedJson),typeof(ItemData_v1),ref obj);
            var data=obj as ItemData_v1;
            if(result.Failed || data==null || data.itemGroup!=group || data.groupIndex!=row.groupIndex || data.isQuestItem) return null;
            // Missing potion/effect mods must not create broken base-game items.
            var broker=GameManager.Instance.EntityEffectBroker;
            if(data.potionRecipe!=0)
            {
                var recipe=broker==null?null:broker.GetPotionRecipe(data.potionRecipe);
                var effect=recipe==null?null:broker.GetPotionRecipeEffect(recipe);
                if(effect==null || effect.Key!=row.potionEffect)return null;
            }
            if(data.customMagic!=null)foreach(var magic in data.customMagic)
                if(!string.IsNullOrEmpty(magic.EffectKey) && (broker==null || broker.GetEffectTemplate(magic.EffectKey)==null))return null;
            data.uid=DaggerfallUnity.NextUID; data.stackCount=row.count;
            if(!custom && data.artifactIndexBitfield==0)
            {
                // Absolute archive assignment, not repeated SetRace or material/stat recalculation.
                int morphology=-1;
                if(group==ItemGroups.Armor || group==ItemGroups.MensClothing || group==ItemGroups.WomensClothing)
                    try { morphology=(int)ItemBuilder.GetBodyMorphology(entity.Race); } catch { }
                if(group==ItemGroups.Armor && morphology>=0) data.playerTextureArchive=(entity.Gender==Genders.Female?ItemBuilder.firstFemaleArchive:ItemBuilder.firstMaleArchive)+morphology;
                else if((group==ItemGroups.MensClothing || group==ItemGroups.WomensClothing) && morphology>=0) data.playerTextureArchive=template.playerTextureArchive+morphology;
                else if(group==ItemGroups.Weapons && row.template!=(int)Weapons.Arrow) data.playerTextureArchive=template.playerTextureArchive-(entity.Gender==Genders.Female?1:0);
            }
            DaggerfallUnityItem item;
            if(type==typeof(DaggerfallUnityItem)) item=new DaggerfallUnityItem(data);
            else { item=(DaggerfallUnityItem)Activator.CreateInstance(type);item.FromItemData(data); }
            return item.TemplateIndex==row.template && item.ItemGroup==group && item.stackCount==row.count ? item : null;
        }
        catch(Exception ex){Debug.LogWarning("[ShopSync] Skipping incompatible stock template "+row.template+": "+ex.Message);return null;}
    }
    void OnReply(MpShopReply reply)
    {
        var p=pending;if(p==null || p.Id!=reply.request) return;
        if(!StillValid(p.Session)){FailPending(null);return;}
        if(reply.status==3){FailPending(reply.reason??"Shop request rejected. Reopen the shelf.");return;}
        if(reply.status==1 && p.Generate!=null)
        {
            try{var items=new ItemCollection();p.Generate(items);var rows=Capture(items);if(!ValidSeed(rows))throw new InvalidOperationException("Stock limit");string text=Encode(rows);
                SendChunks(p.Id,text,c=>NetworkClient.Send(c));p.Deadline=Time.unscaledTime+15;}
            catch(Exception ex){Debug.LogWarning("[ShopSync] Generation failed: "+ex);FailPending("Shop generation failed. Try again.");}
        }
        else if(reply.status==2 && p.Open!=null){p.Session.Revision=reply.revision;p.Session.Generation=reply.generation;p.Buffer=new Buffer();}
        else if(reply.status==4 && p.Commit!=null)
        {
            pending=null;p.Session.Waiting=false;p.Session.Revision=reply.revision;
            for(int i=0;i<p.Ids.Length;i++)foreach(var row in p.Session.Rows)if(row.Id==p.Ids[i]){row.Count-=p.Counts[i];break;}
            try { p.Commit(true); if(!p.Session.Closed){Reconcile(p.Session);p.Session.Changed?.Invoke();} }
            catch(Exception ex){Debug.LogError("[ShopSync] Stock committed but local transfer failed: "+ex);p.Session.Close();}
        }
    }
    void OnSnapshotChunk(MpShopChunk chunk)
    {
        var p=pending;if(p==null || p.Id!=chunk.request || p.Buffer==null)return;
        if(!p.Buffer.Accept(chunk)){FailPending("Invalid shop snapshot.");return;}
        if(!p.Buffer.Complete)return;
        var rows=p.Buffer.Decode();if(rows==null || rows.Length>MaxRows || !StillValid(p.Session)){FailPending("Shop changed. Try again.");return;}
        foreach(var row in rows)
        {
            var item=Materialize(row);if(item==null)continue;
            p.Session.View.AddItem(item,noStack:true);p.Session.Rows.Add(new Visible{Id=row.id,Count=row.count,Uid=item.UID,Item=item,Stackable=item.IsStackable()});
        }
        pending=null;activeSession=p.Session;
        try{p.Open(p.Session);}catch(Exception ex){p.Session.Close();Debug.LogWarning("[ShopSync] Shop open failed: "+ex);}
    }
    static bool SameStack(DaggerfallUnityItem a,DaggerfallUnityItem b)
    {
        return a.GetType()==b.GetType() && a.ItemGroup==b.ItemGroup && a.GroupIndex==b.GroupIndex && a.message==b.message && a.PotionRecipeKey==b.PotionRecipeKey && a.TimeForItemToDisappear==b.TimeForItemToDisappear;
    }
    void OnChanged(MpShopChanged message)
    {
        var s=activeSession;
        if(s==null || s.Closed || s.Party!=message.party || s.Key!=message.key || s.Generation!=message.generation || message.revision<=s.Revision ||
            message.ids==null || message.counts==null || message.ids.Length!=message.counts.Length || message.ids.Length>MaxCommitRows)return;
        s.Revision=message.revision;
        for(int i=0;i<message.ids.Length;i++) foreach(var row in s.Rows) if(row.Id==message.ids[i]){row.Count=Math.Max(0,Math.Min(row.Count,message.counts[i]));break;}
        if(!s.Waiting){Reconcile(s);s.Changed?.Invoke();}
    }

    // Clamp only the local shop view. Basket items are not silently taken away:
    // an unavailable selection is rejected before any personal inventory/gold change.
    public static void Reconcile(Session s)
    {
        if(s==null || s.Closed || s.Waiting)return;
        var remaining=new Dictionary<int,int>();foreach(var row in s.Rows) remaining[row.Id]=row.Count;
        if(s.Basket!=null)
            for(int i=0;i<s.Basket.Count;i++)
            {
                var item=s.Basket.GetItem(i);int n=item.stackCount;
                for(int pass=0;pass<2 && n>0;pass++)foreach(var row in s.Rows)
                {
                    if(pass==0?row.Uid!=item.UID:row.Uid==item.UID || !row.Stackable || !SameStack(row.Item,item))continue;
                    int used=Math.Min(n,remaining[row.Id]);remaining[row.Id]-=used;n-=used;if(n==0)break;
                }
            }
        // Process by exact UID first and fall back only for native stack split/merge.
        for(int i=s.View.Count-1;i>=0;i--)
        {
            var item=s.View.GetItem(i);int allowed=0,n=item.stackCount;
            for(int pass=0;pass<2 && n>0;pass++)foreach(var row in s.Rows)
            {
                if(pass==0?row.Uid!=item.UID:row.Uid==item.UID || !row.Stackable || !SameStack(row.Item,item))continue;
                int used=Math.Min(n,remaining[row.Id]);allowed+=used;remaining[row.Id]-=used;n-=used;if(n==0)break;
            }
            if(allowed==0)s.View.RemoveItem(item);else if(allowed<item.stackCount)item.stackCount=allowed;
        }
    }

    public static bool Consume(Session s,ItemCollection basket,Action<bool> completed)
    {
        var items=new List<DaggerfallUnityItem>();for(int i=0;i<basket.Count;i++)items.Add(basket.GetItem(i));return Consume(s,items,completed);
    }
    public static bool Consume(Session s,DaggerfallUnityItem item,Action<bool> completed)
    { return Consume(s,new List<DaggerfallUnityItem>{item},completed); }
    static bool Consume(Session s,List<DaggerfallUnityItem> items,Action<bool> completed)
    {
        if(s==null)return false;
        if(instance==null || !StillValid(s) || s.Stale){DaggerfallUI.AddHUDText("Shop changed. Reopen the shelf.");completed(false);return true;}
        if(s.Waiting || instance.pending!=null)return true;
        var chosen=new Dictionary<int,int>();
        foreach(var item in items)
        {
            if(item==null || item.stackCount<=0){completed(false);return true;}
            int remaining=item.stackCount;
            // Exact UID first; split or remerged vanilla stacks follow ItemCollection's own equivalence.
            for(int pass=0;pass<2 && remaining>0;pass++)foreach(var row in s.Rows)
            {
                if(pass==0 ? row.Uid!=item.UID : row.Uid==item.UID || !row.Stackable || !SameStack(row.Item,item))continue;
                int used;chosen.TryGetValue(row.Id,out used);int n=Math.Min(remaining,row.Count-used);
                if(n<=0)continue;chosen[row.Id]=used+n;remaining-=n;if(remaining==0)break;
            }
            if(remaining>0){DaggerfallUI.AddHUDText("Shop selection changed. Reopen the shelf.");completed(false);return true;}
        }
        if(chosen.Count==0 || chosen.Count>MaxCommitRows){completed(false);return true;}
        var p=new Pending{Id=++instance.sequence,Session=s,Deadline=Time.unscaledTime+15,Commit=completed,Ids=new int[chosen.Count],Counts=new int[chosen.Count]};
        int index=0;foreach(var pair in chosen){p.Ids[index]=pair.Key;p.Counts[index++]=pair.Value;}
        s.Waiting=true;instance.pending=p;NetworkClient.Send(Request(p));return true;
    }
    void FailPending(string reason)
    {
        var p=pending;pending=null;if(p==null)return;
        p.Session.Waiting=false;p.Session.Stale=true;
        if(!string.IsNullOrEmpty(reason) && NetworkClient.active)DaggerfallUI.AddHUDText(reason);
        if(p.Commit!=null)p.Commit(false);
    }
}
