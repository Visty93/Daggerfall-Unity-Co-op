using System;
using System.Collections.Generic;
using UnityEngine;
using DaggerfallWorkshop.Game.Utility.ModSupport;

// A VE variant is a baked whole sprite, not a separate face layer. Compare
// sibling variants of the same installed pose/outfit locally on the GPU.
// This creates only a small binary head stencil and a 1x1 bounds texture.
// No downloaded assets, third-party source, persistent copy, or readback.
internal static class PlayerSpriteVeFaces
{
    const int MaxEntries=1024;
    const long MaxBytes=8L*1024*1024;
    static Material geometry;
    static bool triedShader;
    static int created,unavailable,dreamCreated,dreamUnavailable,budgetFrame=-1,builtThisFrame;
    static long bytes;
    static readonly Dictionary<int,Entry> entries=new Dictionary<int,Entry>();
    static readonly LinkedList<Entry> lru=new LinkedList<Entry>();
    static readonly Dictionary<int,Texture2D> portraits=new Dictionary<int,Texture2D>();
    static readonly int Current=Shader.PropertyToID("_Current");
    static readonly int Alternate1=Shader.PropertyToID("_Alternate1");
    static readonly int Alternate2=Shader.PropertyToID("_Alternate2");
    static readonly int Head=Shader.PropertyToID("_Head");
    static readonly int Size=Shader.PropertyToID("_Size");
    static readonly int HasSecond=Shader.PropertyToID("_HasSecond");
    static readonly int DreamAllowed=Shader.PropertyToID("_DreamAllowed");
    static readonly int DreamMode=Shader.PropertyToID("_DreamMode");
    static readonly int VeEdgeAllowed=Shader.PropertyToID("_VeEdgeAllowed");
    static readonly string[] Alternatives={"1","4","7","2","3","X","5","6","8","9","10"};

    internal sealed class Entry
    {
        internal int Id,Pins;
        internal Vector4 Rect;
        internal RenderTexture Mask,Bounds;
        internal long Bytes;
        internal LinkedListNode<Entry> Node;
        internal bool Available {get{return Mask!=null&&Bounds!=null&&Mask.IsCreated()&&Bounds.IsCreated();}}
    }
    static bool Ensure()
    {
        if(!triedShader)
        {
            triedShader=true;
            var shader=Resources.Load<Shader>("CoopVeFaceGeometry");
            if(shader==null)shader=Shader.Find("Hidden/Coop/VeFaceGeometry");
            if(shader!=null&&shader.isSupported&&SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGB32))
                geometry=new Material(shader){hideFlags=HideFlags.HideAndDontSave};
        }
        return geometry!=null&&geometry.passCount>=3;
    }
    // Derive candidates from the actual asset name, holding every character
    // except the face identifier fixed (region, settings, outfit and pose).
    static bool FindAlternates(Texture2D source,int archive,out Texture2D a,out Texture2D b)
    {
        a=b=null;
        if(ModManager.Instance==null||source==null)return false;
        string name=source.name;
        if(string.IsNullOrEmpty(name))return false;
        int slash=Math.Max(name.LastIndexOf('/'),name.LastIndexOf('\\'));
        if(slash>=0)name=name.Substring(slash+1);
        if(name.EndsWith("(Clone)",StringComparison.Ordinal))name=name.Substring(0,name.Length-7).TrimEnd();
        if(name.EndsWith(".png",StringComparison.OrdinalIgnoreCase))name=name.Substring(0,name.Length-4);
        string prefix=archive.ToString("000")+".";
        if(!name.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))return false;
        int start=prefix.Length,end=start;
        if(end<name.Length&&(name[end]=='X'||name[end]=='x'))end++;
        else while(end<name.Length&&char.IsDigit(name[end]))end++;
        if(end==start||end>=name.Length||(name[end]!='.'&&name[end]!='_'))return false;
        string old=name.Substring(start,end-start),tail=name.Substring(end);
        // A real numbered/stock face sibling, not a generic stock texture.
        if(!tail.Contains("_")||!tail.Contains("-"))return false;
        foreach(string variant in Alternatives)
        {
            if(string.Equals(old,variant,StringComparison.OrdinalIgnoreCase))continue;
            Texture2D candidate;
            string candidateName=prefix+variant+tail;
            if(!ModManager.Instance.TryGetAsset<Texture2D>(candidateName,null,out candidate)||candidate==null||
                candidate==source||candidate.width!=source.width||candidate.height!=source.height)continue;
            if(a==null)a=candidate;
            else if(candidate!=a){b=candidate;break;}
        }
        return a!=null;
    }
    static RenderTexture NewTarget(int w,int h,string name)
    {
        var r=new RenderTexture(w,h,0,RenderTextureFormat.ARGB32,RenderTextureReadWrite.Linear)
        {name=name,filterMode=FilterMode.Point,wrapMode=TextureWrapMode.Clamp,
            useMipMap=false,autoGenerateMips=false,hideFlags=HideFlags.HideAndDontSave};
        if(!r.Create()){UnityEngine.Object.Destroy(r);return null;}
        return r;
    }
    static void DestroyTarget(RenderTexture r)
    {if(r!=null){r.Release();UnityEngine.Object.Destroy(r);}}
    static void Free(Entry e)
    {DestroyTarget(e.Mask);DestroyTarget(e.Bounds);e.Mask=e.Bounds=null;bytes-=e.Bytes;e.Bytes=0;}
    internal static Entry Get(Texture2D source,int archive,int record,int frame,
        PlayerSpriteImportedMasks.PreparedFrame stock,out bool deferred)
    {
        deferred=false;
        if(source==null||stock==null||stock.Pixels==null||!Ensure())return null;
        var f=PlayerSpriteFaceMasks.Get(archive,record,frame);
        if(f==null||f.HalfGeometry==null||!f.Matches(stock.Pixels,stock.Width,stock.Height,0))return null;
        // This path is for VE's native 1.5x sprites, not DREAM/HD packs.
        float sx=(float)source.width/stock.Width,sy=(float)source.height/stock.Height;
        if(Mathf.Abs(sx-1.5f)>1f/stock.Width||Mathf.Abs(sy-1.5f)>1f/stock.Height)return null;
        int id=source.GetInstanceID();Entry e;
        if(entries.TryGetValue(id,out e))
        {lru.Remove(e.Node);lru.AddLast(e.Node);return e;}
        // Bound the initial local asset lookups in crowded scenes. Until a
        // slot is ready, the existing current-pose proxy remains visible.
        if(budgetFrame!=Time.frameCount){budgetFrame=Time.frameCount;builtThisFrame=0;}
        if(builtThisFrame>=2){deferred=true;return null;}
        builtThisFrame++;
        e=new Entry{Id=id};entries.Add(id,e);e.Node=lru.AddLast(e);
        RenderTexture raw=null,filled=null;Texture2D edgeAllowed=null;
        RenderTexture previous=RenderTexture.active;
        try
        {
            Texture2D a,b;
            if(!FindAlternates(source,archive,out a,out b))
            {
                if(unavailable++<24)PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST67 VE sibling unavailable: "+source.name+"; stock reference fallback.");
                return e;
            }
            int x0=Mathf.Max(0,Mathf.FloorToInt((f.X-5)*sx));
            int x1=Mathf.Min(source.width,Mathf.CeilToInt((f.X+f.W+5)*sx));
            int y0=Mathf.Max(0,Mathf.FloorToInt((f.Y-5)*sy));
            int y1=Mathf.Min(source.height,Mathf.CeilToInt((f.Y+f.H+2)*sy));
            int w=x1-x0,h=y1-y0;
            if(w<3||h<4||w>64||h>64)return e;
            e.Rect=new Vector4((float)x0/source.width,(float)(source.height-y1)/source.height,
                (float)w/source.width,(float)h/source.height);
            raw=RenderTexture.GetTemporary(w,h,0,RenderTextureFormat.ARGB32,RenderTextureReadWrite.Linear);
            raw.filterMode=FilterMode.Point;raw.wrapMode=TextureWrapMode.Clamp;
            e.Mask=NewTarget(w,h,"Co-op VE face stencil");
            e.Bounds=NewTarget(1,1,"Co-op VE face bounds");
            if(e.Mask==null||e.Bounds==null){Free(e);return e;}
            geometry.SetFloat(DreamMode,0);
            geometry.SetTexture(Current,source);geometry.SetTexture(Alternate1,a);
            geometry.SetTexture(Alternate2,b!=null?b:a);geometry.SetFloat(HasSecond,b!=null?1:0);
            geometry.SetVector(Head,e.Rect);geometry.SetVector(Size,new Vector4(w,h,0,0));
            Graphics.Blit(null,raw,geometry,0);
            // Female reports show possible original facial pixels outside
            // the identity-difference mask. Measure the same original
            // stencil first so edge cleanup cannot make the portrait larger.
            int edgePass=geometry.FindPass("VE_EDGE_REPAIR");
            bool repairFemale=archive%2!=0&&edgePass>=0;
            if(repairFemale)
            {
                filled=RenderTexture.GetTemporary(w,h,0,RenderTextureFormat.ARGB32,RenderTextureReadWrite.Linear);
                filled.filterMode=FilterMode.Point;filled.wrapMode=TextureWrapMode.Clamp;
                Graphics.Blit(raw,filled,geometry,1);
                Graphics.Blit(filled,e.Bounds,geometry,2);
                // Only an adjacent, actual warm pixel may be removed.
                // The verified native aperture and non-cloth/non-metal
                // continuation provide a hard, small local allowance.
                var metal=PlayerSpriteMetalMasks.Get(archive,record,frame);
                if(metal!=null&&!metal.Matches(stock.Pixels,stock.Width,stock.Height,0))metal=null;
                var allowance=new Color32[w*h];
                for(int y=0;y<h;y++)for(int x=0;x<w;x++)
                {
                    int nx=Mathf.Clamp(Mathf.FloorToInt((x0+x+.5f)/sx),0,stock.Width-1);
                    int ny=Mathf.Clamp(Mathf.FloorToInt((y0+y+.5f)/sy),0,stock.Height-1);
                    int px=nx-f.X,py=ny-f.Y;
                    bool core=f.Has(px,py);
                    bool near=core||(f.Has(px-1,py)||f.Has(px+1,py)||f.Has(px,py-1)||f.Has(px,py+1)||
                        f.Has(px,py-2)||f.Has(px,py+2));
                    // VE's face has a slightly different position; a
                    // two-native-pixel vertical continuation is sufficient
                    // for the small forehead/chin residues. Preserve
                    // known hood/helmet materials and silhouette.
                    Color32 c=stock.Pixels[(stock.Height-1-ny)*stock.Width+nx];
                    if(c.a<128||!near)continue;
                    if(!core&&(PlayerSpriteDye.StockClothCode(c,archive)!=0||(metal!=null&&metal.Has(nx,ny))))continue;
                    allowance[(h-1-y)*w+x]=new Color32(255,255,255,255);
                }
                edgeAllowed=new Texture2D(w,h,TextureFormat.RGBA32,false,true)
                    {name="Co-op VE edge geometry",filterMode=FilterMode.Point,wrapMode=TextureWrapMode.Clamp};
                edgeAllowed.SetPixels32(allowance);edgeAllowed.Apply(false,true);
                geometry.SetTexture(VeEdgeAllowed,edgeAllowed);
                Graphics.Blit(filled,e.Mask,geometry,edgePass);
            }
            else
            {
                Graphics.Blit(raw,e.Mask,geometry,1);
                Graphics.Blit(e.Mask,e.Bounds,geometry,2);
            }
            e.Bytes=4L*(w*h+1);bytes+=e.Bytes;
            if(created++<40)PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST69 VE local variant stencil: "+source.name+" vs "+a.name+
                (b!=null?", "+b.name:"")+" ("+w+"x"+h+" head, GPU only; no readback).");
        }
        catch(Exception ex)
        {Free(e);if(unavailable++<24)Debug.LogWarning("[PlayerAppearance] TEST67 VE stencil fallback: "+ex.Message);}
        finally
        {
            RenderTexture.active=previous;
            if(raw!=null)RenderTexture.ReleaseTemporary(raw);
            if(filled!=null)RenderTexture.ReleaseTemporary(filled);
            // The helper retains no source replacement texture references.
            if(geometry!=null){geometry.SetTexture(Current,null);geometry.SetTexture(Alternate1,null);geometry.SetTexture(Alternate2,null);geometry.SetTexture(VeEdgeAllowed,null);geometry.SetTexture("_MainTex",null);}
            if(edgeAllowed!=null)UnityEngine.Object.Destroy(edgeAllowed);
        }
        return e;
    }
    // TEST69: use actual DREAM head colors only for reported idle poses.
    // Gate on exact DREAM-sized 8x artwork, valid original pose fingerprint,
    // original aperture geometry, and matching portrait/sprite gender.
    // The local native aperture acts as a hard stencil on possible growth.
    internal static bool DreamTarget(int archive,int record,int frame,PlayerSpriteFace.Portrait portrait)
    {
        if(frame!=0||portrait==null||portrait.HalfSpec==null)return false;
        int index=portrait.HalfIndex;
        bool male=index>=0&&index<80;
        bool female=index>=80&&index<160;
        // Shared physical openings across all races of a gender.
        // Only the quarter-view female Thief/Mage human portrait crop
        // remains anatomy-specific, since the beast fits were accepted.
        return PlayerSpriteImportedMasks.DreamFemaleAngle(archive,record,portrait)||(male&&((record==16&&(archive==476||archive==484||archive==490))||
                   (record==15&&(archive==484||archive==488))))||
            (female&&record==15&&(archive==481||archive==487));
    }
    internal static Entry GetDream(Texture2D source,int archive,int record,int frame,
        PlayerSpriteImportedMasks.PreparedFrame stock,out bool deferred)
    {
        deferred=false;
        if(source==null||stock==null||stock.Pixels==null||!Ensure()||geometry.passCount<5)return null;
        int sw=stock.Width,sh=stock.Height;
        if(source.width!=sw*8||source.height!=sh*8)return null;
        var f=PlayerSpriteFaceMasks.Get(archive,record,frame);
        if(f==null||f.HalfGeometry==null||!f.Matches(stock.Pixels,sw,sh,0))return null;
        int id=source.GetInstanceID();Entry e;
        if(entries.TryGetValue(id,out e)){lru.Remove(e.Node);lru.AddLast(e.Node);return e;}
        if(budgetFrame!=Time.frameCount){budgetFrame=Time.frameCount;builtThisFrame=0;}
        if(builtThisFrame>=2){deferred=true;return null;}
        builtThisFrame++;
        e=new Entry{Id=id};entries.Add(id,e);e.Node=lru.AddLast(e);
        RenderTexture raw=null;Texture2D allowed=null;
        RenderTexture previous=RenderTexture.active;
        try
        {
            // Upper extension is narrower than a bounding box: it must be
            // a continuation in the same column of the validated face.
            // No new stock art is stored or sampled on the GPU; only the
            // two boolean geometry channels in this little head map.
            int lift=archive==488?4:(record==16&&archive%2==0?3:2);
            int left=Mathf.Max(0,f.X-2),right=Mathf.Min(sw,f.X+f.W+2);
            int top=Mathf.Max(0,f.Y-lift-1),bottom=Mathf.Min(sh,f.Y+f.H+1);
            bool partial=archive==483&&(record==11||record==16);
            int cw=right-left,ch=bottom-top;
            // Thief's narrow, dark exposed cheek needs finer stencil
            // sampling to avoid leaving speckles of the old face.
            int w=partial?Mathf.Min(cw*4,64):cw*3,h=partial?Mathf.Min(ch*4,64):ch*3;
            if(w<6||h<12||w>64||h>64)return e;
            var bytesMask=new Color32[cw*ch];
            var metal=PlayerSpriteMetalMasks.Get(archive,record,frame);
            if(metal!=null&&!metal.Matches(stock.Pixels,sw,sh,0))metal=null;
            for(int y=0;y<ch;y++)for(int x=0;x<cw;x++)
            {
                int sx=left+x,sy=top+y,px=sx-f.X,py=sy-f.Y;
                bool core=f.Has(px,py)||(f.Has(px-1,py)&&f.Has(px+1,py))||
                    (f.Has(px,py-1)&&f.Has(px,py+1));
                bool extension=f.Has(px-1,py)||f.Has(px+1,py)||f.Has(px,py-1);
                for(int d=1;d<=lift&&!extension;d++)extension=f.Has(px,py+d);
                Color32 c=stock.Pixels[(sh-1-sy)*sw+sx];
                if(c.a<128)continue;
                // Leave original colored hood/armor outside the aperture
                // intact; actual live warm color is also tested in shader.
                if(!core&&(PlayerSpriteDye.StockClothCode(c,archive)!=0||(metal!=null&&metal.Has(sx,sy))))extension=false;
                bytesMask[(ch-1-y)*cw+x]=new Color32(core?(byte)255:(byte)0,
                    core||extension?(byte)255:(byte)0,0,255);
            }
            allowed=new Texture2D(cw,ch,TextureFormat.RGBA32,false,true)
            {name="Co-op DREAM aperture allowance",filterMode=FilterMode.Point,wrapMode=TextureWrapMode.Clamp};
            allowed.SetPixels32(bytesMask);allowed.Apply(false,true);
            e.Rect=new Vector4((float)left/sw,(float)(sh-bottom)/sh,(float)cw/sw,(float)ch/sh);
            raw=RenderTexture.GetTemporary(w,h,0,RenderTextureFormat.ARGB32,RenderTextureReadWrite.Linear);
            raw.filterMode=FilterMode.Point;raw.wrapMode=TextureWrapMode.Clamp;
            e.Mask=NewTarget(w,h,"Co-op DREAM live face stencil");e.Bounds=NewTarget(1,1,"Co-op DREAM face bounds");
            if(e.Mask==null||e.Bounds==null){Free(e);return e;}
            geometry.SetTexture(Current,source);geometry.SetTexture(DreamAllowed,allowed);geometry.SetFloat(DreamMode,partial?2:1);
            geometry.SetVector(Head,e.Rect);geometry.SetVector(Size,new Vector4(w,h,0,0));
            Graphics.Blit(null,raw,geometry,3);
            Graphics.Blit(raw,e.Mask,geometry,4);
            Graphics.Blit(e.Mask,e.Bounds,geometry,2);
            e.Bytes=4L*(w*h+1);bytes+=e.Bytes;
            if(dreamCreated++<32)PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST69 DREAM live opening "+archive+"/"+record+"-"+frame+" "+w+"x"+h+"; no readback.");
        }
        catch(Exception ex)
        {Free(e);if(dreamUnavailable++<24)Debug.LogWarning("[PlayerAppearance] TEST69 DREAM opening fallback: "+ex.Message);}
        finally
        {
            RenderTexture.active=previous;
            if(raw!=null)RenderTexture.ReleaseTemporary(raw);
            if(geometry!=null){geometry.SetTexture(Current,null);geometry.SetTexture(DreamAllowed,null);geometry.SetTexture("_MainTex",null);geometry.SetFloat(DreamMode,0);}
            if(allowed!=null)UnityEngine.Object.Destroy(allowed);
        }
        return e;
    }
    internal static Texture2D PortraitTexture(PlayerSpriteFace.Portrait p,bool quarter=false)
    {
        if(p==null||p.HalfSpec==null)return null;
        int key=p.HalfIndex+(quarter?160:0);
        Texture2D t;if(portraits.TryGetValue(key,out t)&&t!=null)return t;
        var s=p.HalfSpec;int w=s.HalfWidth*2,h=s.HalfHeight*2;
        var colors=new Color32[w*h];
        for(int y=0;y<h;y++)for(int x=0;x<w;x++)
            colors[(h-1-y)*w+x]=s.SampleRescaled(p.Pixels,(x+.5f)*.5f,(y+.5f)*.5f,quarter,2f);
        t=new Texture2D(w,h,TextureFormat.RGBA32,false,true)
        {name="Co-op local portrait crop",filterMode=FilterMode.Point,wrapMode=TextureWrapMode.Clamp,hideFlags=HideFlags.HideAndDontSave};
        t.SetPixels32(colors);t.Apply(false,true);portraits[key]=t;return t;
    }
    internal static void Trim()
    {
        var n=lru.First;
        while((entries.Count>MaxEntries||bytes>MaxBytes)&&n!=null)
        {
            var next=n.Next;var e=n.Value;
            if(e.Pins==0){lru.Remove(n);entries.Remove(e.Id);Free(e);}
            n=next;
        }
    }
    internal static string Stats {get{return created+" VE stencils, "+dreamCreated+" DREAM openings, "+(unavailable+dreamUnavailable)+" unavailable, "+(bytes/1048576f).ToString("F2")+"MiB";}}
}
