using System;
using System.Collections.Generic;
using UnityEngine;

// TEST70: direct rendering from the original, already-loaded replacement
// albedo, even if it is compressed/non-readable. Only native ARENA2-sized
// reference maps and small shared portrait overlays are ever generated.
// A new texture/pose does not require async preparation, a GPU readback,
// a full-frame processed texture, or displaying a different pose/colors.
internal sealed class PlayerSpriteImportedShader
{
    const long MaxMaskBytes=64L*1024*1024, MaxFaceBytes=24L*1024*1024;
    static readonly PlayerSpriteImportedMasks preparation=new PlayerSpriteImportedMasks();
    static readonly Dictionary<int,FrameEntry> frames=new Dictionary<int,FrameEntry>();
    static readonly Dictionary<FaceKey,FaceEntry> faces=new Dictionary<FaceKey,FaceEntry>();
    static readonly LinkedList<FrameEntry> frameLru=new LinkedList<FrameEntry>();
    static readonly LinkedList<FaceEntry> faceLru=new LinkedList<FaceEntry>();
    static long maskBytes,faceBytes;
    static readonly HashSet<string> reportedUnaligned=new HashSet<string>();
    static readonly HashSet<string> reportedDreamQuarter=new HashSet<string>();
    static int hits,misses,faceHits,faceMisses,evictions;
    static double maskMs,faceMs;
    static float nextReport;
    static Shader shader;
    static Texture2D clothLut;
    static bool triedShader,reportedUnsupported;
    static readonly int Enabled=Shader.PropertyToID("_CoopEnabled");
    static readonly int Mask=Shader.PropertyToID("_CoopMask");
    static readonly int MaskEnabled=Shader.PropertyToID("_CoopMaskEnabled");
    static readonly int MaskSize=Shader.PropertyToID("_CoopMaskSize");
    static readonly int Lut=Shader.PropertyToID("_CoopLut");
    static readonly int Blue=Shader.PropertyToID("_CoopBlue");
    static readonly int MagePale=Shader.PropertyToID("_CoopMagePale");
    static readonly int PaleHood=Shader.PropertyToID("_CoopPaleHood");
    static readonly int Face=Shader.PropertyToID("_CoopFace");
    static readonly int FaceRect=Shader.PropertyToID("_CoopFaceRect");
    static readonly int FaceEnabled=Shader.PropertyToID("_CoopFaceEnabled");
    static readonly int Dye1=Shader.PropertyToID("_CoopDye1");
    static readonly int Dye2=Shader.PropertyToID("_CoopDye2");
    static readonly int Metal=Shader.PropertyToID("_CoopMetal");
    static readonly int Skin=Shader.PropertyToID("_CoopSkin");
    static readonly int VE=Shader.PropertyToID("_CoopVE");
    static readonly int VeFaceEnabled=Shader.PropertyToID("_CoopVEFaceEnabled");
    static readonly int VeFaceMask=Shader.PropertyToID("_CoopVEFaceMask");
    static readonly int VeFaceBounds=Shader.PropertyToID("_CoopVEFaceBounds");
    static readonly int VeHeadRect=Shader.PropertyToID("_CoopVEHeadRect");
    static readonly int VePortrait=Shader.PropertyToID("_CoopVEPortrait");
    static readonly int VePortraitSize=Shader.PropertyToID("_CoopVEPortraitSize");
    static readonly int VePortraitFit=Shader.PropertyToID("_CoopVEPortraitFit");
    static readonly int DreamFaceRepair=Shader.PropertyToID("_CoopDreamFaceRepair");

    sealed class FrameEntry
    {
        internal readonly int Key;
        internal PlayerSpriteImportedMasks.PreparedFrame Stock;
        internal Texture2D Texture;
        internal LinkedListNode<FrameEntry> Node;
        internal long Bytes;
        internal int Pins,Width,Height;
        internal FrameEntry(int key){Key=key;}
    }
    struct FaceKey:IEquatable<FaceKey>
    {
        internal readonly int Frame,Portrait;
        internal readonly bool VE,DreamExact;
        internal FaceKey(int frame,int portrait,bool ve,bool dreamExact){Frame=frame;Portrait=portrait;VE=ve;DreamExact=dreamExact;}
        public bool Equals(FaceKey k){return Frame==k.Frame&&Portrait==k.Portrait&&VE==k.VE&&DreamExact==k.DreamExact;}
        public override bool Equals(object o){return o is FaceKey&&Equals((FaceKey)o);}
        public override int GetHashCode(){unchecked{return (Frame*397+Portrait)*4+(VE?1:0)+(DreamExact?2:0);}}
    }
    sealed class FaceEntry
    {
        internal readonly FaceKey Key;
        internal Texture2D Texture;
        internal Vector4 Rect;
        internal LinkedListNode<FaceEntry> Node;
        internal long Bytes;
        internal int Pins;
        internal FaceEntry(FaceKey key){Key=key;}
    }

    Renderer renderer;
    Material material;
    Shader originalShader;
    string[] originalKeywords;
    int originalQueue;
    FrameEntry boundFrame;
    FaceEntry boundFace;
    PlayerSpriteVeFaces.Entry boundVeFace;
    Texture2D lastSource;
    int lastArchive=-1,lastRecord=-1,lastFrame=-1,lastPortrait=-2;
    bool lastVE,valuesSet,reportedBind,reportedFallback,reportedAlias,veDeferred;
    int lastVeAttempt=-1;
    ulong lastVisual;
    uint lastMetal;
    Color32? lastSkin;
    float lastStrength;

    static bool EnsureShader()
    {
        if(!triedShader)
        {
            triedShader=true;
            shader=Resources.Load<Shader>("CoopPlayerSpriteAppearance");
            if(shader==null)shader=Shader.Find("Coop/PlayerSpriteAppearance");
        }
        bool ok=shader!=null&&shader.isSupported&&SystemInfo.SupportsTextureFormat(TextureFormat.RGBA32);
        if(!ok&&!reportedUnsupported)
        {
            reportedUnsupported=true;
            Debug.LogWarning("[PlayerAppearance] TEST70 shader unsupported; using automatic CPU compatibility fallback.");
        }
        return ok;
    }

    // One small lookup table (32^3) for all actors, classes and replacement
    // packs. These are our palette-classification codes, NOT any sprite art.
    // Quantization is at most four source RGB levels per channel.
    static Texture2D EnsureLut()
    {
        if(clothLut!=null)return clothLut;
        const int n=32;
        var pixels=new Color32[n*n*n];
        // RLE of the 32^3 palette classification values, generated from
        // PlayerSpriteDye.ImportedClothCode at the 32-level RGB grid.
        // No texture artwork is included. Avoid a million palette distance
        // tests on the first frame a player comes into view.
        const string encoded =
            "ogADAx0ABAMcAAUDGwAEAx0AAgMBAAIGHgACBx4AAgf/AP8A/wAdAAIDHQAEAxwABQMbAAYDGgAFAwIGGgADAwQGGgABAwYHGgAF" +
            "BwIIGQAEBwMIGgACBwMIAQkcAAIIAgn/AP8AmQABAx4AAwMcAAUDGwAGAxoABgMBBBkABgMCBhkABAMEBhkAAgMBBgQHAQgZAAYH" +
            "AggYAAQHBAgBCRgAAwcDCAMJGAABBwMIBAkaAAEIAwkCChwAAQkCCv8A/wB3AAIDAQIcAAQDAQIbAAUDAQIaAAYDAQQZAAUDAQQB" +
            "BQEGGAAEAwEFBAYYAAMDAgYDBwEIGQAFBwMIGAAEBwMIAgkXAAMHAwgECRcAAgcDCAMJAgoYAAIIAwkCCgELGQACCQMKAgsbAAIK" +
            "AwsdAAEL/wD/AFYAAwMCAhsABAMCAhoABQMCBBkABQMBBAEFAQYYAAQDAgUDBhgAAgMBBQIGAwcBCBkABQcDCBgABAcDCAIJFwAD" +
            "BwMIAwkBChcAAQcDCAMJAwoXAAIIAwkDCgILGAABCQQKAgsCDBgAAgoDCwMMGQADCwMMAQ0bAAMMAQ3/AP8ANgACIBsAAwMBAgIB" +
            "GgAEAwIBAQQZAAQDAgQCBRkAAgMDBQMGGQABAwIFAgYCBwEIGQAFBwIIAQkYAAQHAggDCRcAAwcDCAMJAQoXAAEHAwgCCQMKAQsX" +
            "AAIIAgkDCgMLGAABCQMKAwsCDBcAAwoCCwQMAQ0XAAEKAgsDDAMNGQADDAQNGgABDAQN/wD0AAEgHwACIB0ABCAaAAMDAwEBBBoA" +
            "AgMBAQIEAgUZAAIDBAUCBhkAAwUCBgEHAggZAAQHAwgBCRgABAcCCAMJGAACBwIIAwkCChgAAggDCQIKAgsYAAIJAwoDCwEMGAAD" +
            "CgMLAwwXAAIKAwsDDAINFwADCwMMAw0BDhcAAQsDDAMNAw4XAAEMBA0EDhkAAw0EDhwAAw7/ALIAASAeAAMgHQAEIBwABSAbAAUh" +
            "AQUaAAIiAyECBhkABSIBBwIIGAACIwMiAggCCRgAAiMBBwIIAwkBChgAASMDCAIJAwoZAAEIAgkDCgILGAABCQQKAgsCDBgAAgoD" +
            "CwMMAQ0XAAEKAwsDDAMNFwACCwMMAw0CDhcAAwwEDQMOFwABDAQNBQ4XAAMNBg4ZAAYOHAADDv8AkgABIB8AAiAdAAQgHAAFIRsA" +
            "AiIEIRoABiIBBhkAAiMEIgIIGAAEIwIiAQgCCRcABiMCCQIKFwABJAMjAgkDCgELFwACJAEAAQkDCgMLGQADCgMLAgwYAAIKAwsC" +
            "DAINGAACCwMMBA0XAAELAwwEDQIOFwACDAQNBA4XAAQNBg4XAAMNBg4ZAAcOAQ8ZAAUOAQ//ALAAAiAdAAQgHAACIgMhGwAGIhkA" +
            "AyMFIhgABSMDIhgAByMBIhkAAiQFIwEJAgoWAAYkAwoCCxYABCQBJQIKAwsBDBcAAiUBAAEKAwsDDBkAAwsDDAINGAACCwIMBA0B" +
            "DhgAAgwEDQMOFwABDAUNBA4XAAQNBg4XAAINBw4BDxgABg4DDxcABQ4FDxgAAg4FDx0AAg//AG8AAiAeAAEiAiEcAAUiGwACIwQi" +
            "GQAFIwMiGAAHIwIiFwACJAcjFwAHJAIlGAAFJAMlAQoCCxUAAyQEJQMLAgwVAAUlASYCCwMMAQ0XAAElAgABCwMMAw0ZAAMMBA0B" +
            "DhkAAQwEDQMOGAAEDQUOGAACDQYOAQ8YAAENBg4CDxgABQ4EDxcABA4GDxkAAQ4GDxoABQ//AI4AAyIcAAIjAyIbAAQjAiIZAAcj" +
            "ASIYAAIkByMXAAgkASUXAAYkAyUXAAQkBCUCJhcAASQFJQMmGAAEJQMmAQACDAINFQACJQQmAgwEDRYAAiYCAAEMBA0CDhoAAw0E" +
            "DhkAAw0FDhkAAQ0GDgEPGAAGDgMPGAAEDgUPGAACDgcPGQAIDxkABg8bAAQP/wBwAAEiHQADIwEiGwAGIxoAAiQFIxgAByQCJRcA" +
            "BiQDJRcABCQEJQImFgACJAUlAyYXAAUlBCYYAAMlBCYBJxkABCYDJwIAAQ0XAAImBCcBAAMNAg4WAAInAwACDQQOGgABDQYOGgAF" +
            "DgIPGQAEDgQPGQACDgYPGQABDgcPGQAHDwEQGAAGDwMQGQADDwQQHAAEEP8AbAADIxwAASQEIxoABiQBJRkABSQDJRcABCQEJQIm" +
            "FgACJAUlAyYXAAUlBCYXAAQlBCYCJxcAAiUEJgMnFwAEJgUnGAACJgUnASgaAAMnAigEAAMOFgACKAQABA4BDxsAAw4DDxoAAg4F" +
            "DxsABg8aAAcPGQAGDwIQGAAFDwQQGQACDwYQGgAGEBsABBD/AGwAAiQdAAQkASUaAAMkBCUZAAEkBSUDJhcABSUEJhcABCUEJgIn" +
            "FgADJQQmAycXAAQmBScXAAMmBScCKBcABScDKAEpGAADJwMoAikZAAEnAygCKQUAAg8WAAIpBQAEDxwABQ8bAAYPGgAGDwEQGQAF" +
            "DwMQGQADDwUQGQABDwcQGQAIEBkABhD/AIwAAiUcAAUlASYaAAQlAyYZAAMlBCYBJxgAAiUEJgMnFwAEJgUnFwADJgUnAigXAAUn" +
            "AygBKRcABCcDKAMpFwACJwMoAykZAAMoBCkaAAEoBCkBKgQAAw8dAAQPGwAGDxoABQ8CEBoAAw8EEBoAAQ8GEBoABxAZAAgQGQAG" +
            "EBwAAhD/AI8AASUdAAIlBCYaAAQmAycYAAQmBScXAAMmBScCKBcABScDKAEpFwAEJwMoAykWAAInBCgEKRcABCgEKQEqFwADKAQp" +
            "AyoYAAMpBCoFAAEPFAABKQUqBAADDxUAAioGAAMPARAcAAIPAxAbAAEPBRAbAAYQGgAHEBkABxABERkABRADERoAAhABAAQR/wCq" +
            "AAImHQACJgQnGQACJgUnASgYAAUnAygBKRcABCcDKAMpFgACJwQoBCkXAAQoBCkCKhYAAygEKQMqFwABKAQpBCoBKxcAAikFKgIr" +
            "GAAFKgMrGQAEKgMrBAACEBcAASsFAAQQHAAFEBsABhAaAAcQGgAFEAIRGQAEEAQRHAAFERsABREdAAER/wCNAAInHQADJwIoGgAD" +
            "JwMoAikYAAInAygDKRgABCgEKQEqFwADKAQpAyoWAAIoBCkEKgErFgADKQUqAysWAAEpBSoEKxYABioEKxcABCoFKwQAARAUAAEq" +
            "BSsEAAMQFgACKwUABBAbAAYQGwAFEAERGgAEEAMRGgACEAURGwAGERsABhEbAAQR/wCsAAIoHAABJwMoAikaAAMoBCkYAAMoBCkD" +
            "KhcAASgEKQQqASsWAAMpBSoDKxUAAikFKgQrFgAGKgUrFQAFKgYrFgADKgYrAiwXAAEqBSsDLAIAAhAUAAUrAywCAAMQHAAEEAER" +
            "HAACEAMRGwACEAQRGwAGERsABhEaAAcRGgAFEf8AzQACKRwAASgEKQEqGgADKQQqGQACKQUqAisXAAEpBSoEKxYABioFKxUABSoF" +
            "KwIsFQADKgYrAywUAAMqBSsELBYABisELBcABCsFLBoABSwEAAIRFwACLAUAAxEcAAURGwAGERsABhEaAAcRGgAFEf8A/wANAAEp" +
            "BSoaAAUqAysXAAYqBCsWAAUqBisWAAMqBisDLBQAAyoFKwQsFQABKgYrBSwVAAUrBSwBLRYAAysGLAEtGAAGLAItAgACERUABCwD" +
            "LQIAAxEZAAItAgAEERwABREbAAYRGgAHERoABRH/AP8ADwACKh0ABCoDKxgABCoFKxcAAyoGKwIsFQADKgUrBCwVAAEqBisFLBUA" +
            "BSsFLAItFAAEKwYsAi0VAAMrBSwDLRcABSwELQIAAREVAAQsBC0BAAMRFgABLAUtAQAEERgAAi0CAAURGwAGERsABhEbAAMR/wD/" +
            "ADMAASscAAEqBSsaAAEqBSsDLBcABisELBYABSsFLAEtFQAEKwYsAi0VAAMrBSwELRUAASsFLAUtFgAFLAUtFwADLAYtAQACERYA" +
            "ASwGLQEAAxEWAAUtAgAEERwABREcAAMR/wD/AHMAAiscAAUrAywYAAQrBSwXAAMrBiwBLRYAAysFLAMtFgABKwUsBS0WAAUsBi0V" +
            "AAQsBy0WAAMsBi0BLhgABi0CLgIAAREWAAUtAi4CAAIR/wD/APQABSwaAAYsAi0YAAUsBC0XAAUsBS0WAAQsBi0BLhYAAiwHLQIu" +
            "FgABLAYtAy4XAAUtBC4YAAQtBC4bAAUuHQABLv8A/wC7AAIsHAAELAEvAi0ZAAQsBC0YAAMsBi0XAAMsBS0CLhcAASwGLQMuFwAF" +
            "LQUuFgAELQYuFwADLQYuGQAHLhsABC7/AP8AuQAELxsABi8aAAYvAS0ZAAQvAy0BLhgAAy8DLQMuGAAELQUuFwAELQYuFwACLQgu" +
            "FwABLQguGAAHLhoABS7/AP8AmQADLxwABS8bAAYvGQAILxgACC8BLhgABi8DLhcABS8FLhcAAi8BLQcuGAAJLhgACC4YAAcuGgAF" +
            "Lv8A/wCZAAMvHAAFLxoABy8ZAAgvGAAHLwIwFwAGLwQwFwAFLwMwAi4XAAMvATAGLhkACC4YAAcuGQAHLhoABS7/AP8AmQADLxwA" +
            "BS8aAAcvGQAHLwEwGAAHLwIwFwAGLwQwFwAELwYwFwADLwYwAS4YAAUwAy4ZAAIwBS4aAAUuHQACLv8A/wCaAAMvHAAFLxoABy8Z" +
            "AAcvATAYAAYvAzAXAAYvBDAXAAQvBjAXAAIvCDAYAAgwGQAGMBsAAzABLkgA";
        byte[] runs=Convert.FromBase64String(encoded);
        int index=0;
        for(int i=0;i<runs.Length;i+=2)
        {
            int length=runs[i];byte code=runs[i+1];
            for(int j=0;j<length;j++)pixels[index++]=new Color32(0,0,0,code);
        }
        if(index!=pixels.Length)throw new InvalidOperationException("Bad cloth classification LUT.");
        clothLut=CreateDataTexture(n,n*n,pixels,"Co-op cloth classification LUT");
        return clothLut;
    }
    static Texture2D CreateDataTexture(int w,int h,Color32[] data,string name)
    {
        var t=new Texture2D(w,h,TextureFormat.RGBA32,false,true);
        t.name=name;t.filterMode=FilterMode.Point;t.wrapMode=TextureWrapMode.Clamp;
        try{t.SetPixels32(data);t.Apply(false,true);return t;}
        catch{UnityEngine.Object.Destroy(t);throw;}
    }

    static FrameEntry GetFrame(int archive,int record,int frame)
    {
        if(record<0||frame<0||frame>9)return null;
        int key=archive*1000+record*10+frame;
        FrameEntry e;
        if(frames.TryGetValue(key,out e))
        {
            hits++;frameLru.Remove(e.Node);frameLru.AddLast(e.Node);return e;
        }
        misses++;
        var watch=System.Diagnostics.Stopwatch.StartNew();
        e=new FrameEntry(key);
        UnityEngine.Profiling.Profiler.BeginSample("CoopSprite.DirectNativeMask");
        try
        {
            e.Stock=preparation.PrepareFrame(archive,record,frame);
            if(e.Stock!=null&&e.Stock.Pixels!=null)
            {
                var stock=e.Stock.Pixels;int w=e.Stock.Width,h=e.Stock.Height;
                e.Width=w;e.Height=h;
                var skin=PlayerSpriteSkinMasks.Get(archive,record,frame);
                var metal=PlayerSpriteMetalMasks.Get(archive,record,frame);
                if(skin!=null&&!skin.Matches(stock,w,h,0))skin=null;
                if(metal!=null&&!metal.Matches(stock,w,h,0))metal=null;
                var data=new Color32[stock.Length];
                for(int y=0;y<h;y++)for(int x=0;x<w;x++)
                {
                    int i=(h-1-y)*w+x;Color32 c=stock[i];
                    int code=PlayerSpriteDye.StockClothCode(c,archive);
                    if(c.a>=128)
                    {
                        if(metal!=null&&metal.Has(x,y))code|=64;
                        if(skin!=null&&skin.Has(x,y))code|=128;
                    }
                    c.a=(byte)code;data[i]=c;
                }
                e.Texture=CreateDataTexture(w,h,data,"Co-op native mask "+archive+" "+record+"-"+frame);
                // Only face-bearing frames retain the little native reference
                // buffer. Body-only frames can discard it after their upload.
                var face=PlayerSpriteFaceMasks.Get(archive,record,frame);
                if(face==null||face.HalfGeometry==null)e.Stock=null;
                e.Bytes=(e.Stock!=null?8L:4L)*stock.Length;
            }
        }
        catch(Exception ex)
        {
            e.Stock=null;
            Debug.LogWarning("[PlayerAppearance] TEST70 native mask unavailable "+archive+" "+record+"-"+frame+": "+ex.Message);
        }
        finally{UnityEngine.Profiling.Profiler.EndSample();}
        frames.Add(key,e);e.Node=frameLru.AddLast(e);maskBytes+=e.Bytes;
        maskMs=watch.Elapsed.TotalMilliseconds;
        return e;
    }
    static FaceEntry GetFace(FrameEntry e,int archive,int record,int frame,PlayerSpriteFace.Portrait portrait,bool ve,bool dreamExact)
    {
        if(e==null||e.Stock==null||e.Stock.Pixels==null||portrait==null||portrait.HalfSpec==null)return null;
        var f=PlayerSpriteFaceMasks.Get(archive,record,frame);
        if(f==null||f.HalfGeometry==null)return null;
        var key=new FaceKey(e.Key,portrait.HalfIndex,ve,dreamExact);
        FaceEntry entry;
        if(faces.TryGetValue(key,out entry))
        {
            faceHits++;faceLru.Remove(entry.Node);faceLru.AddLast(entry.Node);return entry;
        }
        faceMisses++;
        var watch=System.Diagnostics.Stopwatch.StartNew();
        entry=new FaceEntry(key);
        UnityEngine.Profiling.Profiler.BeginSample("CoopSprite.DirectFacePatch");
        try
        {
            PlayerSpriteImportedMasks.Result result;
            var patch=PlayerSpriteImportedMasks.PrepareDirectFace(e.Stock,archive,record,frame,portrait,ve,dreamExact,out result);
            if(patch!=null)
            {
                entry.Texture=CreateDataTexture(patch.W,patch.H,patch.Pixels,"Co-op native portrait overlay");
                entry.Rect=new Vector4((float)patch.X/patch.FullWidth,(float)patch.Y/patch.FullHeight,
                    (float)patch.W/patch.FullWidth,(float)patch.H/patch.FullHeight);
                entry.Bytes=4L*patch.W*patch.H;
            }
            if(archive==483&&(record==11||record==16)&&frame==0)
                PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST70 female thief GPU reference "+record+"-0: "+
                    result.Face+" face pixels, visible="+result.FaceVisible+"/"+result.FaceCandidates+", mode="+result.FaceMode+", VE="+ve+".");
        }
        catch(Exception ex)
        {Debug.LogWarning("[PlayerAppearance] TEST70 small portrait overlay unavailable: "+ex.Message);}
        finally{UnityEngine.Profiling.Profiler.EndSample();}
        faces.Add(key,entry);entry.Node=faceLru.AddLast(entry);faceBytes+=entry.Bytes;
        faceMs=watch.Elapsed.TotalMilliseconds;
        return entry;
    }
    static void Trim()
    {
        // Only evict unused entries. A frame currently rendered by another
        // actor stays pinned. Small per-portrait patches share their key.
        var n=frameLru.First;
        while((maskBytes>MaxMaskBytes||frames.Count>1600)&&n!=null)
        {
            var next=n.Next;var e=n.Value;
            if(e.Pins==0)
            {
                frameLru.Remove(n);frames.Remove(e.Key);maskBytes-=e.Bytes;
                if(e.Texture!=null)UnityEngine.Object.Destroy(e.Texture);
                evictions++;
            }
            n=next;
        }
        var p=faceLru.First;
        while((faceBytes>MaxFaceBytes||faces.Count>12000)&&p!=null)
        {
            var next=p.Next;var e=p.Value;
            if(e.Pins==0)
            {
                faceLru.Remove(p);faces.Remove(e.Key);faceBytes-=e.Bytes;
                if(e.Texture!=null)UnityEngine.Object.Destroy(e.Texture);
                evictions++;
            }
            p=next;
        }
    }

    internal bool TryApply(Renderer target,Material current,Texture2D source,Texture2D[][] albedo,int archive,
        int record,int frame,ulong visual,uint metal,Color32? skin,float strength,
        PlayerSpriteFace.Portrait portrait,bool ve)
    {
        if(target==null||current==null||source==null||!EnsureShader())
        {Suspend();return false;}
        if(material!=null&&(renderer!=target||target.sharedMaterial!=material||material.shader!=shader))
            Suspend();
        if(material==null)
        {
            if(current.shader==null||current.shader.name!="Daggerfall/Billboard"||
                (current.mainTextureScale-Vector2.one).sqrMagnitude>.000001f||
                current.mainTextureOffset.sqrMagnitude>.000001f)
            {
                if(!reportedFallback)
                {
                    reportedFallback=true;
                    PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST70 nonstandard billboard shader "+
                        (current.shader!=null?current.shader.name:"none")+"; using automatic CPU compatibility fallback.");
                }
                return false;
            }
            Texture2D lut;
            try{lut=EnsureLut();}catch(Exception ex)
            {Debug.LogWarning("[PlayerAppearance] TEST70 palette setup failed: "+ex.Message);return false;}
            Material owned=target.material;
            if(owned==null||owned.shader==null||owned.shader.name!="Daggerfall/Billboard")return false;
            renderer=target;material=owned;originalShader=owned.shader;
            originalQueue=owned.renderQueue;originalKeywords=owned.shaderKeywords;
            owned.shader=shader;owned.shaderKeywords=originalKeywords;owned.renderQueue=originalQueue;
            if(owned.mainTexture!=source)owned.mainTexture=source;
            owned.SetTexture(Lut,lut);
            // Below every pose is bound synchronously before rendering.
            owned.SetFloat(Enabled,1);
            valuesSet=false;
            if(!reportedBind)
            {
                reportedBind=true;
                PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST70 direct GPU active, archive "+archive+" "+source.width+"x"+
                    source.height+" "+source.format+" VE="+ve+" (no replacement readbacks).");
            }
        }
        int portraitIndex=portrait!=null&&portrait.HalfSpec!=null?portrait.HalfIndex:-1;
        if(lastSource!=source||lastArchive!=archive||lastRecord!=record||lastFrame!=frame||
            lastPortrait!=portraitIndex||lastVE!=ve||(veDeferred&&lastVeAttempt!=Time.frameCount))
        {
            int mappedRecord=PlayerSpriteImportedMasks.ProjectionRecord(archive,record,frame,source.width,source.height,ve);
            var e=GetFrame(archive,mappedRecord,frame);
            bool mapped=e!=null&&e.Texture!=null&&PlayerSpriteImportedMasks.FitsStock(e.Width,e.Height,source.width,source.height);
            if(!mapped&&reportedUnaligned.Count<48)
            {
                string key=archive+" "+record+"-"+frame+" "+source.width+"x"+source.height+" VE="+ve;
                if(reportedUnaligned.Add(key))
                    PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST70 geometry unavailable "+key+
                        "; direct cloth only (no skin/metal/face projection).");
            }
            bool exactDreamSource=!ve&&mapped&&source.width==e.Width*8&&source.height==e.Height*8;
            bool dreamOpening=exactDreamSource&&PlayerSpriteVeFaces.DreamTarget(archive,mappedRecord,frame,portrait);
            bool dreamExact=exactDreamSource&&(dreamOpening||PlayerSpriteImportedMasks.DreamMaleHoodFix(archive,mappedRecord,portrait)||
                PlayerSpriteImportedMasks.DreamFemaleFrontHelm(archive,mappedRecord,frame,portrait));
            FaceEntry patch=mapped?GetFace(e,archive,mappedRecord,frame,portrait,ve,dreamExact):null;
            if(boundFrame!=e){if(boundFrame!=null)boundFrame.Pins--;boundFrame=e;if(e!=null)e.Pins++;}
            if(boundFace!=patch){if(boundFace!=null)boundFace.Pins--;boundFace=patch;if(patch!=null)patch.Pins++;}
            material.SetTexture(Mask,mapped?e.Texture:Texture2D.blackTexture);
            material.SetFloat(MaskEnabled,mapped?1:0);
            material.SetVector(MaskSize,mapped?new Vector4(e.Width,e.Height,0,0):Vector4.one);
            material.SetFloat(Blue,!ve&&PlayerSpriteDye.SupportsDreamBlue(archive)?1:0);
            material.SetFloat(MagePale,!ve&&archive==485&&(record==15||record==16)?1:0);
            material.SetFloat(PaleHood,!ve&&record==15&&(archive==476||archive==485||archive==486)?1:0);
            material.SetTexture(Face,patch!=null&&patch.Texture!=null?patch.Texture:Texture2D.blackTexture);
            material.SetVector(FaceRect,patch!=null&&patch.Texture!=null?patch.Rect:Vector4.zero);
            material.SetFloat(FaceEnabled,patch!=null&&patch.Texture!=null?1:0);
            // VE's baked variants have different face locations from ARENA2.
            // The local texture-difference stencil takes precedence only when
            // it is valid on GPU; otherwise the pose-matched stock patch stays.
            PlayerSpriteVeFaces.Entry veFace=null;Texture2D vePortrait=null;
            veDeferred=false;lastVeAttempt=Time.frameCount;
            bool dreamTarget=dreamOpening&&portraitIndex>=0&&e.Stock!=null;
            if((ve||dreamTarget)&&mapped&&portraitIndex>=0&&e.Stock!=null)
            {
                try
                {
                    veFace=ve?PlayerSpriteVeFaces.Get(source,archive,mappedRecord,frame,e.Stock,out veDeferred):
                        PlayerSpriteVeFaces.GetDream(source,archive,mappedRecord,frame,e.Stock,out veDeferred);
                    // The actual hood stencil clips the portrait. Never pre-cut the
                    // Thief portrait to one half: it can remove its visible eye
                    // and mouth when the narrow opening is also offset.
                    if(veFace!=null&&veFace.Available)vePortrait=PlayerSpriteVeFaces.PortraitTexture(portrait);
                }
                catch(Exception ex){Debug.LogWarning("[PlayerAppearance] TEST70 VE setup fallback: "+ex.Message);}
            }
            if(boundVeFace!=veFace){if(boundVeFace!=null)boundVeFace.Pins--;boundVeFace=veFace;if(veFace!=null)veFace.Pins++;}
            bool veReady=veFace!=null&&veFace.Available&&vePortrait!=null;
            material.SetFloat(VeFaceEnabled,veReady?1:0);
            material.SetTexture(VeFaceMask,veReady?(Texture)veFace.Mask:Texture2D.blackTexture);
            material.SetTexture(VeFaceBounds,veReady?(Texture)veFace.Bounds:Texture2D.blackTexture);
            material.SetVector(VeHeadRect,veReady?veFace.Rect:Vector4.zero);
            material.SetTexture(VePortrait,veReady?vePortrait:Texture2D.blackTexture);
            material.SetVector(VePortraitSize,veReady?new Vector4(vePortrait.width,vePortrait.height,
                dreamTarget&&archive==483 ? .76f : (PlayerSpriteFace.IsHood(archive) ? .64f : .88f),0):Vector4.one);
            bool veHood=ve&&veReady&&PlayerSpriteFace.IsHood(archive);
            int veView=mappedRecord%5;
            bool veMaleFront=ve&&veReady&&archive%2==0&&(veView==0||veView==1);
            // The texture's actual opening is measured per pose. These are
            // portrait-only proportional adjustments, never stencil shifts.
            // TEST70 VE fit is tied to sprite gender, not a particular race.
            // Retain the successful male hood fit; give female hoods more
            // surrounding shadow and raise low male helmet faces.
            bool veFemaleHood=veHood&&archive%2!=0;
            Vector4 fit=new Vector4(veFemaleHood ? .74f : (veHood ? .86f : 1f),
                veMaleFront ? (veHood ? .065f : .13f) : 0f,0f,0f);
            if(dreamTarget&&veReady)
            {
                // Recenter on the actual removed face; additional small
                // portrait-only adjustments reflect the specific reports.
                if(archive==488)fit=new Vector4(.96f,.20f,0,0);
                else if(archive==487)fit=new Vector4(.96f,.11f,0,0);
                else if(archive==481)fit=new Vector4(.96f,.02f,.02f,0);
                else if(archive==483)fit=new Vector4(.95f,.02f,.12f,0);
                else if(archive==485)fit=new Vector4(.94f,.035f,-.08f,0);
                else fit=new Vector4(.98f,.055f,0,0);
                // Keep the relative native portrait scale, independent of
                // the 8x texture density and the race-wide opening repair.
                fit.x*=PlayerSpriteImportedMasks.DreamPortraitRelativeScale(portrait);
            }
            material.SetVector(VePortraitFit,fit);
            material.SetFloat(DreamFaceRepair,!ve&&(((exactDreamSource||(portraitIndex>=20&&portraitIndex<30))&&
                PlayerSpriteImportedMasks.DreamMaleHoodFix(archive,mappedRecord,portrait))||
                (dreamExact&&archive==483))?1:0);
            PlayerSpriteVeFaces.Trim();
            // Report the actual idle record and matched replacement record
            // once per distinct tested portrait/texture geometry. GPU bounds
            // validity remains GPU-only; never introduce a readback for logs.
            if(!ve&&archive==483&&(record==11||record==16)&&frame==0&&portraitIndex>=0&&reportedDreamQuarter.Count<24)
            {
                string key=record+"/"+mappedRecord+"/"+source.width+"x"+source.height+"/"+portraitIndex;
                if(reportedDreamQuarter.Add(key))
                    PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST70 DREAM female Thief quarter: actual="+record+"-0, mapped="+
                        mappedRecord+"-0, source="+source.width+"x"+source.height+" "+source.format+", portrait="+portraitIndex+
                        ", exact8x="+exactDreamSource+", live stencil allocated="+veReady+" (GPU validates bounds), proxy="+
                        (patch!=null&&patch.Texture!=null)+", fit="+fit+"; no readback.");
            }
            if(!reportedAlias&&archive==483&&record==11&&frame==0)
            {
                reportedAlias=true;
                PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST70 female thief actual 483/11-0 uses stock "+
                    mappedRecord+"-0 ("+source.width+"x"+source.height+"), compatible="+mapped+
                    ", face="+(patch!=null&&patch.Texture!=null)+".");
            }
            lastSource=source;lastArchive=archive;lastRecord=record;lastFrame=frame;
            lastPortrait=portraitIndex;lastVE=ve;
            material.SetFloat(VE,ve?1:0);
            Trim();
        }
        if(!valuesSet||lastVisual!=visual||lastMetal!=metal||!Nullable.Equals(lastSkin,skin)||lastStrength!=strength)
        {
            material.SetVector(Dye1,DyeVector(visual,0));
            material.SetVector(Dye2,DyeVector(visual,1));
            uint validMetal=PlayerVisualOptions.ValidateMetalVisual(metal);
            material.SetVector(Metal,ToneVector(PlayerVisualOptions.VisualMetalColor(validMetal),
                validMetal==0?0:PlayerVisualOptions.VisualMetalStrength(validMetal)));
            material.SetVector(Skin,skin.HasValue?ToneVector(skin.Value,strength):Vector4.zero);
            lastVisual=visual;lastMetal=metal;lastSkin=skin;lastStrength=strength;valuesSet=true;
        }
        Report();
        return true;
    }

    static Vector4 ToneVector(Color c,float strength)
    {return new Vector4(c.r,c.g,c.b,Mathf.Clamp01(strength));}
    static Vector4 DyeVector(ulong visual,int group)
    {return ToneVector(PlayerVisualOptions.VisualDyeColor(visual,group),
        PlayerVisualOptions.VisualDyeEnabled(visual,group)?PlayerVisualOptions.VisualDyeStrength(visual,group):0);}
    [System.Diagnostics.Conditional("UNITY_EDITOR"), System.Diagnostics.Conditional("DEVELOPMENT_BUILD")]
    static void Report()
    {
        if(Time.realtimeSinceStartup<nextReport)return;
        nextReport=Time.realtimeSinceStartup+10f;
        PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST70 direct GPU: "+hits+" mask hits "+misses+" misses, "+
            faceHits+" face hits "+faceMisses+" misses, "+evictions+" evictions, "+
            frames.Count+" frames, native masks "+(maskBytes/1048576f).ToString("F2")+
            "MiB, face patches "+(faceBytes/1048576f).ToString("F2")+"MiB; last native setup "+
            maskMs.ToString("F2")+"ms, face "+faceMs.ToString("F2")+"ms, replacement readbacks=0; "+PlayerSpriteVeFaces.Stats+".");
    }
    internal void Suspend()
    {
        if(boundFrame!=null){boundFrame.Pins--;boundFrame=null;}
        if(boundFace!=null){boundFace.Pins--;boundFace=null;}
        if(boundVeFace!=null){boundVeFace.Pins--;boundVeFace=null;}
        if(material!=null&&material.shader==shader&&originalShader!=null)
        {
            material.SetFloat(Enabled,0);material.SetFloat(FaceEnabled,0);material.SetFloat(VeFaceEnabled,0);
            material.SetTexture(Mask,null);material.SetTexture(Face,null);material.SetTexture(Lut,null);
            material.SetTexture(VeFaceMask,null);material.SetTexture(VeFaceBounds,null);material.SetTexture(VePortrait,null);
            material.shader=originalShader;material.shaderKeywords=originalKeywords;
            material.renderQueue=originalQueue;
        }
        material=null;renderer=null;originalShader=null;originalKeywords=null;
        lastSource=null;lastArchive=lastRecord=lastFrame=-1;lastPortrait=-2;veDeferred=false;lastVeAttempt=-1;
        valuesSet=false;
    }
}

// Diagnostic-only output. Conditional call sites (including argument
// formatting) are omitted by the compiler in ordinary player/server builds.
internal static class PlayerAppearanceDiagnostics
{
    [System.Diagnostics.Conditional("UNITY_EDITOR"), System.Diagnostics.Conditional("DEVELOPMENT_BUILD")]
    internal static void Trace(string message) { UnityEngine.Debug.Log(message); }
}
