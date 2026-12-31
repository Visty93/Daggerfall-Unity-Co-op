using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.Rendering;
using UnityEngine;

// Appearance of the *currently displayed* imported human sprite frame.
// Prefer direct GPU appearance on compatible Modded custom renderers. Only
// use the bounded CPU frame cache for automatic compatibility fallback or
// Vanilla custom stock art. DFU owns the source textures and animation.
internal sealed class PlayerSpriteImportedCloth
{
    const int MaxFrames=40;
    const int MaxConcurrentBakes=2;
    const long MaxSinglePixels=2L*1024*1024;
    const long AsyncThresholdPixels=128L*1024;
    const long MaxActorBytes=80L*1024*1024;
    const long MaxGlobalBytes=160L*1024*1024;
    static readonly LinkedList<Entry> GlobalFrames=new LinkedList<Entry>();
    static long globalCachedBytes;
    static int activeBakes,lastUploadFrame=-1;
    static readonly int MainTex = Shader.PropertyToID("_MainTex");
    static readonly int EmissionMap=Shader.PropertyToID("_EmissionMap");
    static readonly int EmissionColor=Shader.PropertyToID("_EmissionColor");
    readonly List<Vector2> uvCheck=new List<Vector2>(4);
    bool stockArtMode, reportedStockUV;

    sealed class Entry
    {
        internal readonly PlayerSpriteImportedCloth Owner;
        internal readonly Texture2D Source;
        internal Texture2D Dyed;
        internal bool Pending;
        internal long Bytes;
        internal LinkedListNode<Entry> GlobalNode;
        internal readonly int Record, Frame;
        internal Entry(PlayerSpriteImportedCloth owner,Texture2D source,int record,int frame)
        { Owner=owner;Source=source;Record=record;Frame=frame; }
    }

    // Oldest first. Null results are cached as well, so an unmatched or
    // unreadable frame does not log / perform GPU readback every game tick.
    readonly List<Entry> frames = new List<Entry>();
    long cachedBytes;
    BakeJob pendingJob;
    bool forceSyncReadback;
    int cacheHits,cacheMisses,bakedFrames,evictedFrames;
    double lastCpuMs,lastSyncReadMs,lastUploadMs;
    Texture2D lastRequested;
    int lastRequestedRecord=-1,lastRequestedFrame=-1;
    float nextStats;
    int archive = -1;
    ulong visual;
    uint metalVisual;
    Color32? skinTone;
    float skinStrength;
    PlayerSpriteFace.Portrait face;
    bool centerFace;
    readonly PlayerSpriteImportedMasks projected = new PlayerSpriteImportedMasks();
    readonly PlayerSpriteImportedShader gpu = new PlayerSpriteImportedShader();
    bool loggedMetal, loggedSkin, loggedFace, loggedProjection, loggedFrontIdle, loggedAngle;
    bool reportedSuccess, reportedEmpty, reportedFailure, reportedUnlisted, reportedOverride;
    Renderer boundRenderer;
    Material boundMaterial;
    Texture2D displayed;
    MaterialPropertyBlock originalBlock, workingBlock;

    internal void Apply(Renderer renderer, Material material, Texture2D source,
        Texture2D[][] albedo, int recordHint, int humanArchive, ulong settings,
        uint metal, Color32? skin, float strength, PlayerSpriteFace.Portrait portrait, bool centerFrontIdle, bool stockArt)
    {
        if (renderer == null || material == null || source == null ||
            !material.HasProperty(MainTex) ||
            !PlayerSpriteDye.IsSupportedArchive(humanArchive) ||
            (!stockArt && !PlayerVisualOptions.HasAnyDye(settings) && metal==0 && !skin.HasValue && portrait==null))
        {
            Reset();
            return;
        }

        if (archive != humanArchive || visual != settings || metalVisual!=metal ||
            !Nullable.Equals(skinTone,skin) || skinStrength!=strength || face!=portrait || centerFace!=centerFrontIdle ||
            stockArtMode!=stockArt)
        {
            // Color/portrait slider changes should only update uniforms in
            // the GPU path; keep its private shader attached to this actor.
            Reset(archive==humanArchive&&!stockArt&&!stockArtMode);
            archive = humanArchive;
            visual = settings;
            metalVisual=metal; skinTone=skin; skinStrength=strength; face=portrait; centerFace=centerFrontIdle;
            stockArtMode=stockArt;
        }

        if (boundRenderer != null && (boundRenderer != renderer || boundMaterial != material))
            Suspend();

        // Only accept textures actually supplied by DFU's current imported
        // mobile archive, not an unrelated renderer/material override.
        int record, frame;
        if (!ResolveFrame(albedo, source, recordHint, out record, out frame))
        {
            if (!reportedUnlisted)
            {
                reportedUnlisted = true;
                PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] Imported cloth TEST55 archive " + archive +
                    ": displayed texture not in the real mobile Albedo list: " + source.name + ".");
            }
            Suspend();
            return;
        }

        // A stock frame has full-frame UVs. Never bind it to a custom atlas
        // or a mesh with nonstandard coordinates. This is a safe fallback,
        // not an attempt to globally disable a replacer.
        if(stockArt && !FullFrameUV(renderer))
        {
            if(!reportedStockUV)
            {
                reportedStockUV=true;
                Debug.LogWarning("[PlayerAppearance] Vanilla custom TEST58: unsupported replacement UV layout; keeping its original texture.");
            }
            Suspend();
            return;
        }

        // Don't overwrite another mod's per-renderer albedo property block.
        if (workingBlock == null) workingBlock = new MaterialPropertyBlock();
        renderer.GetPropertyBlock(workingBlock);
        Texture current = workingBlock.GetTexture(MainTex);
        if (current != null && (boundRenderer != renderer || current != displayed))
        {
            // Another owner controls the texture now.
            if (!reportedOverride)
            {
                reportedOverride = true;
                PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] Imported cloth TEST55 archive " + archive +
                    ": another renderer property block controls the albedo.");
            }
            Suspend();
            return;
        }

        // Always try direct GPU shading for Modded custom before processing
        // any complete recolored texture. Use the existing bounded CPU cache
        // only if the renderer is incompatible or direct shading is unavailable.
        if(!stockArt && FullFrameUV(renderer))
        {
            if(gpu.TryApply(renderer,material,source,albedo,archive,record,frame,settings,metal,skin,strength,portrait,centerFrontIdle))
            {
                // Relinquish only our CPU override after GPU binding succeeds.
                // Cancel old fallback jobs instead of unnecessarily uploading
                // a completed bake that this GPU frame no longer needs.
                SuspendCpu();
                while(frames.Count>0)RemoveEntry(frames[frames.Count-1],false);
                return;
            }
        }
        gpu.Suspend();

        // Leave an existing CPU fallback override intact if GPU binding is
        // still unsupported. Reuse its cache, without detach/rebind every tick.
        FinishBake();
        TrimCache();
        Entry entry=FindEntry(source,record,frame);
        if(entry!=null)Touch(entry);
        bool deferred=!stockArt&&IsLarge(source)&&(long)source.width*source.height<=MaxSinglePixels;
        ReportStats(source,record,frame,entry);
        if(entry==null&&deferred)
        {
            if(!TryBeginBake(source,record,frame,out entry))
            {
                Suspend();
                TrimCache();
                return;
            }
        }

        if (entry == null)
        {
            entry = new Entry(this,source,record,frame);
            frames.Add(entry);
            try
            {
                if(stockArt)
                {
                    Color32[] native;int w,h,r,f;
                    if(!projected.TryBuildStockFrame(archive,record,frame,recordHint,settings,metal,skin,strength,
                        portrait,out native,out w,out h,out r,out f))
                        throw new InvalidOperationException("No original frame for vanilla custom appearance.");
                    entry.Dyed=new Texture2D(w,h,TextureFormat.RGBA32,false,false);
                    entry.Dyed.name="Co-op vanilla custom "+archive+" "+r+"-"+f;
                    entry.Dyed.filterMode=DaggerfallWorkshop.DaggerfallUnity.Instance.MaterialReader.MainFilterMode;
                    entry.Dyed.wrapMode=TextureWrapMode.Clamp;
                    entry.Dyed.SetPixels32(native);
                    entry.Dyed.Apply(false,true);
                    RegisterTexture(entry,(long)w*h,false);
                    if(!reportedSuccess)
                    {
                        reportedSuccess=true;
                        PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] Vanilla custom TEST58 archive "+archive+
                            " imported "+record+"-"+frame+" stock "+r+"-"+f+" "+w+"x"+h+".");
                    }
                }
                else
                {
                    long n = (long)source.width * source.height;
                    if (n <= 0 || n > MaxSinglePixels)
                        throw new InvalidOperationException("Replacement frame exceeds the compatibility cache size limit.");
                    Color32[] pixels = PlayerSpriteDye.ReadPixels(source);
                    if (pixels == null || pixels.LongLength != n)
                        throw new InvalidOperationException("Could not read the replacement frame.");
                    bool extra = metal!=0 || skin.HasValue || portrait!=null;
                    Color32[] original = extra ? (Color32[])pixels.Clone() : null;
                    int green, teal;
                    PlayerSpriteImportedMasks.PreparedFrame prepared=null;
                    try{prepared=projected.PrepareFrameForTexture(archive,record,frame,source.width,source.height,centerFrontIdle);}
                    catch(Exception ex){if(!loggedProjection)Debug.LogWarning("[PlayerAppearance] TEST66 stock preparation: "+ex.Message);}
                    int count=PlayerSpriteDye.RecolorImportedCloth(pixels, source.width, source.height, settings, out green, out teal,
                        archive,centerFrontIdle,prepared);
                    if (extra)
                    {
                        try
                        {
                            var r=PlayerSpriteImportedMasks.CompositePrepared(original,pixels,source.width,source.height,archive,record,frame,
                                metal,skin,strength,portrait,centerFrontIdle,prepared);
                            count+=r.Count;
                            LogProjection(r,source,record,frame,centerFrontIdle,portrait);
                        }
                        catch (Exception ex)
                        {
                            // Do not lose the established cloth path if a new
                            // projection cannot read/validate the stock frame.
                            Array.Copy(original,pixels,original.Length);
                            count=PlayerSpriteDye.RecolorImportedCloth(pixels,source.width,source.height,settings,out green,out teal,archive,centerFrontIdle,prepared);
                            if (!loggedProjection)
                            {
                                loggedProjection=true;
                                Debug.LogWarning("[PlayerAppearance] Imported masks TEST63 skipped: "+ex.Message);
                            }
                        }
                    }
                    if (count > 0)
                    {
                        bool mips = source.mipmapCount > 1;
                        entry.Dyed = new Texture2D(source.width, source.height, TextureFormat.RGBA32, mips, false);
                        entry.Dyed.name = source.name + " (Co-op imported appearance test)";
                        entry.Dyed.filterMode = source.filterMode;
                        entry.Dyed.wrapMode = source.wrapMode;
                        entry.Dyed.anisoLevel = source.anisoLevel;
                        entry.Dyed.mipMapBias = source.mipMapBias;
                        entry.Dyed.SetPixels32(pixels);
                        entry.Dyed.Apply(mips, true);
                        RegisterTexture(entry,n,mips);
                        if (!reportedSuccess)
                        {
                            reportedSuccess = true;
                            PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] Imported appearance TEST56 archive " + archive +
                                ", " + source.width + "x" + source.height + ", frame " + source.name +
                                ": Color 1 pixels " + green + ", Color 2 pixels " + teal + ".");
                        }
                    }
                    else if (!reportedEmpty)
                    {
                        reportedEmpty = true;
                        PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] Imported appearance TEST56 archive " + archive +
                            ", " + source.width + "x" + source.height + ": no matching enabled appearance pixels in " + source.name + ".");
                    }
                }
            }
            catch (Exception ex)
            {
                RemoveEntry(entry,false);
                frames.Add(entry);
                if (!reportedFailure)
                {
                    reportedFailure = true;
                    Debug.LogWarning("[PlayerAppearance] Imported appearance TEST56 failed for archive " + archive + ": " + ex.Message);
                }
            }
        }

        // Clear our previous-frame override if the newly displayed frame has
        // no result. Otherwise keep the original shader and only swap albedo.
        if (entry.Dyed == null)
            Suspend();
        else if (boundRenderer != renderer || displayed != entry.Dyed || current != entry.Dyed)
        {
            if (boundRenderer == null || current == null)
            {
                if (originalBlock == null) originalBlock = new MaterialPropertyBlock();
                renderer.GetPropertyBlock(originalBlock);
            }
            boundRenderer = renderer;
            boundMaterial = material;
            displayed = entry.Dyed;
            renderer.GetPropertyBlock(workingBlock);
            workingBlock.SetTexture(MainTex, displayed);
            if(stockArt)
            {
                // Modded emission must not glow over the original frame.
                // This per-renderer override is restored on mode change.
                if(material.HasProperty(EmissionMap))workingBlock.SetTexture(EmissionMap,Texture2D.blackTexture);
                if(material.HasProperty(EmissionColor))workingBlock.SetColor(EmissionColor,Color.black);
            }
            renderer.SetPropertyBlock(workingBlock);
        }

        // The current entry is most recent; it is retained while displayed.
        // Destroy only textures created by this helper.
        TrimCache();
        if(deferred&&!entry.Pending)WarmMovement(albedo,record);
    }

    // Background job does not touch materials, textures, GameObjects, player
    // preferences or ARENA2 readers. Source readback and upload stay on Unity's
    // main thread. A job owns its pixel data and immutable appearance snapshot.
    sealed class BakeData
    {
        internal Color32[] Pixels;
        internal int Count,Green,Teal;
        internal bool Extra;
        internal PlayerSpriteImportedMasks.Result Projection;
        internal string ProjectionError;
        internal double CpuMs;
    }

    sealed class BakeJob
    {
        internal readonly Entry Entry;
        internal readonly int Width,Height,Archive,Record,Frame;
        internal readonly ulong Visual;
        internal readonly uint Metal;
        internal readonly Color32? Skin;
        internal readonly float Strength;
        internal readonly PlayerSpriteFace.Portrait Portrait;
        internal readonly bool VE;
        internal readonly PlayerSpriteImportedMasks.PreparedFrame Prepared;
        internal volatile bool Cancelled,ReadbackFailed;
        internal string ReadbackError;
        internal double SyncReadMs;
        internal volatile Task<BakeData> Work;
        int released;

        internal BakeJob(Entry e,int w,int h,int archive,ulong visual,uint metal,
            Color32? skin,float strength,PlayerSpriteFace.Portrait portrait,bool ve,
            PlayerSpriteImportedMasks.PreparedFrame prepared)
        {
            Entry=e;Width=w;Height=h;Archive=archive;Record=e.Record;Frame=e.Frame;
            Visual=visual;Metal=metal;Skin=skin;Strength=strength;Portrait=portrait;VE=ve;Prepared=prepared;
        }

        internal void ReleaseSlot()
        {
            if(Interlocked.Exchange(ref released,1)==0)Interlocked.Decrement(ref activeBakes);
        }

        internal void Launch(Color32[] pixels,bool asynchronousReadback)
        {
            if(Cancelled){ReleaseSlot();return;}
            if(pixels==null||pixels.LongLength!=(long)Width*Height)
            {
                ReadbackError="wrong pixel count";
                ReadbackFailed=true;ReleaseSlot();return;
            }
            try
            {
                Work=Task.Run(()=>
                {
                    try
                    {
                        if(Cancelled)return null;
                        var watch=System.Diagnostics.Stopwatch.StartNew();
                        // Direct Texture2D readback normally uses its native
                        // row order. Verify against the known DREAM silhouette
                        // and fix only an unmistakably inverted buffer.
                        if(asynchronousReadback)VerifyReadbackOrientation(pixels,Width,Height,Prepared);
                        var b=new BakeData();
                        b.Extra=Metal!=0||Skin.HasValue||Portrait!=null;
                        Color32[] original=b.Extra?(Color32[])pixels.Clone():null;
                        b.Count=PlayerSpriteDye.RecolorImportedCloth(pixels,Width,Height,Visual,out b.Green,out b.Teal,Archive,VE,Prepared);
                        if(b.Extra)
                        {
                            try
                            {
                                b.Projection=PlayerSpriteImportedMasks.CompositePrepared(original,pixels,Width,Height,
                                    Archive,Record,Frame,Metal,Skin,Strength,Portrait,VE,Prepared);
                                b.Count+=b.Projection.Count;
                            }
                            catch(Exception ex)
                            {
                                Array.Copy(original,pixels,original.Length);
                                b.Count=PlayerSpriteDye.RecolorImportedCloth(pixels,Width,Height,Visual,out b.Green,out b.Teal,Archive,VE,Prepared);
                                b.ProjectionError=ex.Message;
                            }
                        }
                        b.Pixels=b.Count>0?pixels:null;
                        b.CpuMs=watch.Elapsed.TotalMilliseconds;
                        return Cancelled?null:b;
                    }
                    finally{ReleaseSlot();}
                });
            }
            catch(Exception ex)
            {
                ReadbackError=ex.Message;ReadbackFailed=true;ReleaseSlot();
            }
        }
    }

    // Sample alpha every few texels, not an expensive second full-image
    // pass. Only correct a clear vertical inversion on a matching stock pose.
    internal static void VerifyReadbackOrientation(Color32[] pixels,int w,int h,
        PlayerSpriteImportedMasks.PreparedFrame prepared)
    {
        if(prepared==null||prepared.Pixels==null)return;
        int normal=0,flipped=0,unionNormal=0,unionFlip=0;
        int sw=prepared.Width,sh=prepared.Height;
        int step=Math.Max(1,Math.Min(w,h)/96);
        for(int y=0;y<h;y+=step)
        for(int x=0;x<w;x+=step)
        {
            int sj=Math.Min(sh-1,(int)(((y+.5f)*sh)/h))*sw+Math.Min(sw-1,(int)(((x+.5f)*sw)/w));
            bool b=prepared.Pixels[sj].a>=128;
            bool a=pixels[y*w+x].a>=128,c=pixels[(h-1-y)*w+x].a>=128;
            if(a||b)unionNormal++;if(a&&b)normal++;
            if(c||b)unionFlip++;if(c&&b)flipped++;
        }
        if(unionNormal==0||unionFlip==0)return;
        float n=(float)normal/unionNormal,f=(float)flipped/unionFlip;
        if(f>=.78f&&f>n+.18f)
        {
            for(int y=0;y<h/2;y++)for(int x=0;x<w;x++)
            {
                int a=y*w+x,b=(h-1-y)*w+x;
                Color32 c=pixels[a];pixels[a]=pixels[b];pixels[b]=c;
            }
        }
    }

    static bool TryTakeBakeSlot()
    {
        while(true)
        {
            int n=Volatile.Read(ref activeBakes);
            if(n>=MaxConcurrentBakes)return false;
            if(Interlocked.CompareExchange(ref activeBakes,n+1,n)==n)return true;
        }
    }

    static bool IsLarge(Texture2D t)
    {return t!=null&&(long)t.width*t.height>=AsyncThresholdPixels;}

    Entry FindEntry(Texture2D source,int record,int frame)
    {
        foreach(var e in frames)
            if(e.Source==source&&e.Record==record&&e.Frame==frame)return e;
        return null;
    }

    void Touch(Entry e)
    {
        frames.Remove(e);frames.Add(e);
        if(e.GlobalNode!=null)
        {
            GlobalFrames.Remove(e.GlobalNode);
            GlobalFrames.AddLast(e.GlobalNode);
        }
    }

    // The global gate avoids a stampede when several remote players appear.
    // On unsupported GPUs we still cache and offload the CPU work; only the
    // initial source readback has to be synchronous.
    bool TryBeginBake(Texture2D source,int record,int frame,out Entry entry)
    {
        entry=null;
        if(pendingJob!=null||!IsLarge(source)||
            (long)source.width*source.height>MaxSinglePixels||!TryTakeBakeSlot())return false;
        BakeJob job=null;
        try
        {
            entry=new Entry(this,source,record,frame);
            entry.Pending=true;
            frames.Add(entry);
            PlayerSpriteImportedMasks.PreparedFrame prepared=null;
            try{prepared=projected.PrepareFrameForTexture(archive,record,frame,source.width,source.height,centerFace);}
            catch(Exception ex){if(!reportedFailure){reportedFailure=true;Debug.LogWarning("[PlayerAppearance] TEST64 stock preparation: "+ex.Message);}}
            job=new BakeJob(entry,source.width,source.height,archive,visual,metalVisual,skinTone,skinStrength,face,centerFace,prepared);
            pendingJob=job;
            if(!source.isReadable&&!forceSyncReadback&&SystemInfo.supportsAsyncGPUReadback&&
                SystemInfo.IsFormatSupported(source.graphicsFormat,UnityEngine.Experimental.Rendering.FormatUsage.ReadPixels))
            {
                // Request the source texture directly; no synchronous
                // Graphics.Blit/ReadPixels stall and no temporary RT lifetime.
                AsyncGPUReadback.Request(source,0,TextureFormat.RGBA32,request=>
                {
                    if(job.Cancelled){job.ReleaseSlot();return;}
                    if(request.hasError)
                    {
                        job.ReadbackError="GPU readback unavailable for this texture";
                        job.ReadbackFailed=true;job.ReleaseSlot();return;
                    }
                    try
                    {
                        var data=request.GetData<Color32>();
                        var pixels=new Color32[data.Length];data.CopyTo(pixels);
                        job.Launch(pixels,true);
                    }
                    catch(Exception ex){job.ReadbackError=ex.Message;job.ReadbackFailed=true;job.ReleaseSlot();}
                });
            }
            else
            {
                var watch=System.Diagnostics.Stopwatch.StartNew();
                Color32[] pixels;
                UnityEngine.Profiling.Profiler.BeginSample("CoopSprite.SourceRead");
                try{pixels=PlayerSpriteDye.ReadPixels(source);}
                finally{UnityEngine.Profiling.Profiler.EndSample();}
                job.SyncReadMs=watch.Elapsed.TotalMilliseconds;
                job.Launch(pixels,false);
            }
            return true;
        }
        catch(Exception ex)
        {
            if(job!=null){job.Cancelled=true;job.ReleaseSlot();}
            else Interlocked.Decrement(ref activeBakes);
            if(entry!=null)frames.Remove(entry);
            entry=null;pendingJob=null;forceSyncReadback=true;
            if(!reportedFailure){reportedFailure=true;Debug.LogWarning("[PlayerAppearance] TEST64 deferred bake: "+ex.Message);}
            return false;
        }
    }

    // At most one expensive texture upload per rendered frame across all
    // remote actors. An unfinished frame displays its correct original pose
    // rather than blocking the game or showing the preceding animation pose.
    void FinishBake()
    {
        BakeJob job=pendingJob;
        if(job==null)return;
        Entry e=job.Entry;
        if(job.ReadbackFailed)
        {
            pendingJob=null;frames.Remove(e);
            if(!forceSyncReadback)
            {
                forceSyncReadback=true;
                PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST64 asynchronous readback fallback: "+job.ReadbackError);
            }
            else
            {
                e.Pending=false;frames.Add(e); // negative cache, avoid repeated failing readbacks
                Debug.LogWarning("[PlayerAppearance] TEST64 source read failed: "+job.ReadbackError);
            }
            return;
        }
        if(job.Work==null||!job.Work.IsCompleted||lastUploadFrame==Time.frameCount)return;
        pendingJob=null;e.Pending=false;
        if(job.Cancelled)return;
        try
        {
            BakeData b=job.Work.GetAwaiter().GetResult();
            if(b==null)return;
            bakedFrames++;lastCpuMs=b.CpuMs;lastSyncReadMs=job.SyncReadMs;
            if(b.Extra&&b.ProjectionError==null)LogProjection(b.Projection,e.Source,e.Record,e.Frame,centerFace,face);
            else if(b.ProjectionError!=null&&!reportedFailure)
            {
                reportedFailure=true;Debug.LogWarning("[PlayerAppearance] TEST64 deferred projection: "+b.ProjectionError);
            }
            if(b.Pixels!=null&&b.Count>0&&e.Source!=null)
            {
                lastUploadFrame=Time.frameCount;
                var watch=System.Diagnostics.Stopwatch.StartNew();
                bool mips=e.Source.mipmapCount>1;
                e.Dyed=new Texture2D(job.Width,job.Height,TextureFormat.RGBA32,mips,false);
                e.Dyed.name=e.Source.name+" (Co-op cached appearance)";
                e.Dyed.filterMode=e.Source.filterMode;
                e.Dyed.wrapMode=e.Source.wrapMode;
                e.Dyed.anisoLevel=e.Source.anisoLevel;
                e.Dyed.mipMapBias=e.Source.mipMapBias;
                UnityEngine.Profiling.Profiler.BeginSample("CoopSprite.Upload");
                try{e.Dyed.SetPixels32(b.Pixels);e.Dyed.Apply(mips,true);}
                finally{UnityEngine.Profiling.Profiler.EndSample();}
                RegisterTexture(e,(long)job.Width*job.Height,mips);
                lastUploadMs=watch.Elapsed.TotalMilliseconds;
                if(!reportedSuccess)
                {
                    reportedSuccess=true;PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST64 cached "+archive+" "+job.Width+"x"+job.Height+
                        " CPU "+lastCpuMs.ToString("F1")+"ms (worker), upload "+lastUploadMs.ToString("F1")+"ms.");
                }
            }
        }
        catch(Exception ex)
        {
            RemoveEntry(e,false);
            e.Pending=false;frames.Add(e); // negative cache
            if(!reportedFailure)
            {
                reportedFailure=true;
                Debug.LogWarning("[PlayerAppearance] TEST64 deferred output failed: "+ex.Message);
            }
        }
    }

    void RegisterTexture(Entry e,long pixels,bool mips)
    {
        // RGBA32, with approximate full mip-chain cost. Texture.Apply made
        // these copies non-readable, so no persistent CPU copy is retained.
        e.Bytes=pixels*4L;
        if(mips)e.Bytes+=(e.Bytes+2)/3;
        cachedBytes+=e.Bytes;globalCachedBytes+=e.Bytes;
        e.GlobalNode=GlobalFrames.AddLast(e);
    }

    void RemoveEntry(Entry e,bool eviction)
    {
        if(e==null)return;
        if(pendingJob!=null&&pendingJob.Entry==e){pendingJob.Cancelled=true;pendingJob=null;}
        frames.Remove(e);
        if(e.GlobalNode!=null){GlobalFrames.Remove(e.GlobalNode);e.GlobalNode=null;}
        cachedBytes-=e.Bytes;globalCachedBytes-=e.Bytes;
        e.Bytes=0;
        if(e.Dyed!=null)UnityEngine.Object.Destroy(e.Dyed);
        e.Dyed=null;
        if(eviction)evictedFrames++;
    }

    void TrimCache()
    {
        while(frames.Count>MaxFrames||cachedBytes>MaxActorBytes)
        {
            Entry victim=null;
            foreach(Entry e in frames)
                if(!e.Pending&&(e.Dyed==null||e.Dyed!=displayed)){victim=e;break;}
            if(victim==null)break;
            RemoveEntry(victim,true);
        }
        while(globalCachedBytes>MaxGlobalBytes)
        {
            Entry victim=null;
            var node=GlobalFrames.First;
            while(node!=null)
            {
                Entry e=node.Value;
                if(!e.Pending&&e.Dyed!=e.Owner.displayed){victim=e;break;}
                node=node.Next;
            }
            if(victim==null)break; // never destroy a currently visible texture
            victim.Owner.RemoveEntry(victim,true);
        }
    }

    // Prefetch only the same animation record and normal idle/walk poses.
    // Never synchronously preprocess every attack frame or every player.
    bool WarmRecord(Texture2D[][] albedo,int record)
    {
        if(albedo==null||record<0||record>=albedo.Length||albedo[record]==null)return false;
        for(int f=0;f<albedo[record].Length;f++)
        {
            Texture2D source=albedo[record][f];
            if(!IsLarge(source)||FindEntry(source,record,f)!=null)continue;
            int rr,ff;
            if(!ResolveFrame(albedo,source,record,out rr,out ff)||rr!=record||ff!=f)continue;
            Entry e;
            if(TryBeginBake(source,record,f,out e))return true;
        }
        return false;
    }

    void WarmMovement(Texture2D[][] albedo,int record)
    {
        // Keep one worker slot free for another player's actually visible
        // frame. Prefetch is optional, never ahead of displayed work.
        if(stockArtMode||pendingJob!=null||record<0||Volatile.Read(ref activeBakes)!=0||
            cachedBytes>MaxActorBytes*3/4||globalCachedBytes>MaxGlobalBytes*3/4)return;
        if(WarmRecord(albedo,record))return;
        if(record>=5&&record<15||record>=20)return;
        int direction=record%5;
        if(WarmRecord(albedo,direction)||WarmRecord(albedo,15+direction))return;
        // Nearby native angles first (the remaining 3 angles are mirrored).
        for(int delta=1;delta<5;delta++)
        {
            int left=direction-delta,right=direction+delta;
            if(left>=0&&(WarmRecord(albedo,left)||WarmRecord(albedo,15+left)))return;
            if(right<5&&(WarmRecord(albedo,right)||WarmRecord(albedo,15+right)))return;
        }
    }

    void LogProjection(PlayerSpriteImportedMasks.Result r,Texture2D source,int record,int frame,
        bool ve,PlayerSpriteFace.Portrait portrait)
    {
        if(loggedProjection&&!(r.Metal>0&&!loggedMetal)&&!(r.Skin>0&&!loggedSkin)&&
            !(r.Face>0&&!loggedFace)&&!(portrait!=null&&record==15&&!loggedFrontIdle)&&
            !(portrait!=null&&record==16&&!loggedAngle))return;
        loggedProjection=true;loggedMetal|=r.Metal>0;loggedSkin|=r.Skin>0;loggedFace|=r.Face>0;
        loggedFrontIdle|=record==15;loggedAngle|=record==16;
        PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] Imported masks TEST64 "+archive+" "+record+"-"+frame+
            " "+source.width+"x"+source.height+" scale="+r.Scale.ToString("F2")+
            " silhouette="+r.Overlap.ToString("F2")+" metal="+r.Metal+" skin="+r.Skin+"/"+r.SkinCandidates+
            " face="+r.Face+" cleared="+r.Cleared+" magePale="+r.MagePaleAdded+" shift="+r.Shift+","+r.ShiftY+
            " VE="+ve+" faceMode="+r.FaceMode+" zoom="+r.FaceZoom.ToString("F2")+" ("+r.Reason+").");
        if(ve&&portrait!=null&&(record==15||record==16))
            PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST64 VE aperture "+archive+" "+record+"-"+frame+
                ": visible="+r.FaceVisible+"/"+r.FaceCandidates+" "+r.FaceMode+" "+(r.FaceMask??"no painted mask"));
    }

    [System.Diagnostics.Conditional("UNITY_EDITOR"), System.Diagnostics.Conditional("DEVELOPMENT_BUILD")]
    void ReportStats(Texture2D source,int record,int frame,Entry e)
    {
        if(!IsLarge(source))return;
        if(lastRequested!=source||lastRequestedRecord!=record||lastRequestedFrame!=frame)
        {
            if(e!=null&&!e.Pending)cacheHits++;else cacheMisses++;
            lastRequested=source;lastRequestedRecord=record;lastRequestedFrame=frame;
        }
        float now=Time.realtimeSinceStartup;
        if(now<nextStats)return;
        nextStats=now+10f;
        PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST64 cache archive "+archive+": hits "+cacheHits+" misses "+cacheMisses+
            " baked "+bakedFrames+" evicted "+evictedFrames+" actor "+(cachedBytes/(1024f*1024f)).ToString("F1")+
            "MiB global "+(globalCachedBytes/(1024f*1024f)).ToString("F1")+"MiB; worker "+lastCpuMs.ToString("F1")+
            "ms sync read "+lastSyncReadMs.ToString("F1")+"ms upload "+lastUploadMs.ToString("F1")+"ms");
    }

    bool FullFrameUV(Renderer renderer)
    {
        MeshFilter mf=renderer.GetComponent<MeshFilter>();
        Mesh mesh=mf!=null?mf.sharedMesh:null;
        if(mesh==null||!mesh.isReadable)return false;
        uvCheck.Clear();mesh.GetUVs(0,uvCheck);
        if(uvCheck.Count!=4)return false;
        float minX=1f,minY=1f,maxX=0f,maxY=0f;
        foreach(Vector2 uv in uvCheck)
        {
            if(uv.x<-.001f||uv.x>1.001f||uv.y<-.001f||uv.y>1.001f)return false;
            minX=Mathf.Min(minX,uv.x);minY=Mathf.Min(minY,uv.y);
            maxX=Mathf.Max(maxX,uv.x);maxY=Mathf.Max(maxY,uv.y);
        }
        return minX<.001f&&minY<.001f&&maxX>.999f&&maxY>.999f;
    }

    // Exact displayed texture identity (never the animator's already
    // advanced counter). Prefer the live orientation record; if the same
    // texture object ambiguously represents multiple poses, cloth can still
    // work but projected masks must abstain.
    internal static bool ResolveFrame(Texture2D[][] frames, Texture2D source, int hint, out int record, out int frame)
    {
        record=frame=-1;
        if (frames==null) return false;
        int found=0;
        if (hint>=0 && hint<frames.Length && frames[hint]!=null)
        {
            for(int f=0;f<frames[hint].Length;f++) if(frames[hint][f]==source)
            { found++; record=hint; frame=f; }
            if(found>0)
            {
                if(found>1)record=frame=-1;
                return true;
            }
        }
        for(int r=0;r<frames.Length;r++)
        {
            if(frames[r]==null)continue;
            for(int f=0;f<frames[r].Length;f++) if(frames[r][f]==source)
            { found++; record=r; frame=f; }
        }
        if(found>1)record=frame=-1;
        return found>0;
    }

    // When the sprite is hidden, relinquish the property block but keep
    // the bounded frame cache ready for when it becomes visible again.
    internal void Suspend()
    {
        gpu.Suspend();
        SuspendCpu();
    }

    void SuspendCpu()
    {
        if (boundRenderer != null && displayed != null)
        {
            if (workingBlock == null) workingBlock = new MaterialPropertyBlock();
            boundRenderer.GetPropertyBlock(workingBlock);
            if (workingBlock.GetTexture(MainTex) == displayed)
                boundRenderer.SetPropertyBlock(originalBlock == null || originalBlock.isEmpty ? null : originalBlock);
        }
        boundRenderer = null;
        boundMaterial = null;
        displayed = null;
    }

    // Explicit visibility/culling suspension (not the temporary original
    // pose shown while a job is pending). Do not bake more invisible frames.
    internal void Pause()
    {
        Suspend();
        if(pendingJob!=null)RemoveEntry(pendingJob.Entry,false);
    }

    internal void Reset(){Reset(false);}

    void Reset(bool preserveGpu)
    {
        if(preserveGpu)SuspendCpu();else Suspend();
        if(pendingJob!=null){pendingJob.Cancelled=true;pendingJob=null;}
        while(frames.Count>0)RemoveEntry(frames[frames.Count-1],false);
        cachedBytes=0;
        cacheHits=cacheMisses=bakedFrames=evictedFrames=0;
        lastRequested=null;lastRequestedRecord=lastRequestedFrame=-1;
        nextStats=Time.realtimeSinceStartup+5f;
        archive = -1;
        visual = 0;
        metalVisual=0; skinTone=null; skinStrength=0f; face=null; centerFace=false;
        stockArtMode=false;reportedStockUV=false;
        loggedMetal=loggedSkin=loggedFace=loggedProjection=loggedFrontIdle=loggedAngle=false;
        reportedSuccess = reportedEmpty = reportedFailure = reportedUnlisted = reportedOverride = false;
    }
}
