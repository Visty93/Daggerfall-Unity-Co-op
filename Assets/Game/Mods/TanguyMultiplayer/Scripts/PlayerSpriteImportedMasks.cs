using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using DaggerfallWorkshop;
using DaggerfallConnect;
using DaggerfallConnect.Arena2;
using DaggerfallConnect.Utility;

// Experimental runtime projection of OUR original-source masks. Never reads
// third-party files or distributes replacement artwork. The caller supplies
// a copied, already-loaded replacement texture and its actual frame identity.
internal sealed class PlayerSpriteImportedMasks
{
    TextureFile file;
    int fileArchive = -1;
    readonly Dictionary<int,TextureFile> files = new Dictionary<int,TextureFile>();

    internal struct Result
    {
        internal int Metal, Skin, SkinCandidates, Face, Shift, ShiftY, Cleared, FaceCandidates, FaceVisible,MagePaleAdded;
        internal float Scale, Overlap, FaceZoom;
        internal string FaceMode, FaceMask;
        internal string Reason;
        internal int Count { get { return Metal + Skin + Face; } }
    }

    bool LoadArchive(int archive)
    {
        if (fileArchive == archive && file != null) return true;
        file = null;
        fileArchive = -1;
        if (!PlayerSpriteDye.IsSupportedArchive(archive) || DaggerfallUnity.Instance == null)
            return false;
        TextureFile source;
        if(files.TryGetValue(archive,out source))
        {
            file=source; fileArchive=archive; return true;
        }
        source = new TextureFile();
        if (!source.Load(Path.Combine(DaggerfallUnity.Instance.Arena2Path,
            TextureFile.IndexToFileName(archive)), FileUsage.UseMemory, true)) return false;
        // The menu cycles across eight families. Avoid rereading every
        // source file on every slider event. Only original archives are cached.
        if(files.Count>=16)files.Clear();
        files[archive]=source;
        file = source;
        fileArchive = archive;
        return true;
    }

    // Viewer-selected Vanilla custom: use actual original ARENA2 pixels
    // and the established stock composite, NOT projected replacement masks.
    // Extra replacement-only records fall back to a real, facing-matched
    // idle/walk record instead of showing the incompatible replacement art.
    internal bool TryBuildStockFrame(int archive,int record,int frame,int recordHint,
        ulong visual,uint metal,Color32? skin,float strength,PlayerSpriteFace.Portrait portrait,
        out Color32[] pixels,out int width,out int height,out int resolvedRecord,out int resolvedFrame)
    {
        pixels=null;width=height=0;resolvedRecord=resolvedFrame=-1;
        if(!LoadArchive(archive))return false;
        int wanted=record>=0?record:recordHint;
        int direction=wanted>=0?wanted%5:0;
        if(wanted<0||wanted>=file.RecordCount||file.GetFrameCount(wanted)<=0)
        {
            wanted=15+direction;
            if(wanted>=file.RecordCount||file.GetFrameCount(wanted)<=0)wanted=direction;
        }
        if(wanted<0||wanted>=file.RecordCount)return false;
        int n=file.GetFrameCount(wanted);
        if(n<=0)return false;
        int pose=record==wanted && frame>=0 ? frame%n : 0;
        DFSize size;
        Color32[] native=file.GetColor32(wanted,pose,0,0,out size);
        if(native==null||size==null||size.Width<=0||size.Height<=0||
            native.Length!=(long)size.Width*size.Height)return false;
        if(PlayerVisualOptions.HasAnyDye(visual)||metal!=0||skin.HasValue||portrait!=null)
        {
            var mask=PlayerSpriteDye.CreateNativeFrameMask(null,native,size.Width,size.Height,
                archive,wanted,pose,0);
            if(mask!=null && PlayerSpriteDye.CompositePixels(mask,visual,portrait,skin,metal,strength))
                native=mask.Output;
        }
        // Fill transparent RGB only after customization, as in the stock
        // packed appearance path. Alpha remains the original ARENA2 alpha.
        for(int i=0;i<native.Length;i++)if(native[i].a==0)native[i]=new Color32(0,0,0,0);
        DaggerfallWorkshop.Utility.ImageProcessing.DilateColors(ref native,size);
        pixels=native;width=size.Width;height=size.Height;resolvedRecord=wanted;resolvedFrame=pose;
        return true;
    }

    static float Luma(Color32 p) { return .299f*p.r + .587f*p.g + .114f*p.b; }
    static int Chroma(Color32 p)
    {
        return Math.Max(p.r, Math.Max(p.g,p.b)) - Math.Min(p.r, Math.Min(p.g,p.b));
    }

    static bool NearRgb(Color32 p,Color32 original)
    {
        return Math.Abs(p.r-original.r)<=10 && Math.Abs(p.g-original.g)<=10 && Math.Abs(p.b-original.b)<=10;
    }

    // Geometry is primary; reject obviously different materials rather than
    // trying to grow masks using a broad color threshold.
    static bool SkinCompatible(Color32 p, Color32 original)
    {
        if (p.a < 128) return false;
        if (NearRgb(p,original)) return true;
        if (p.g > p.r + 12 || p.b > p.r + 15 || p.b > p.g + 17) return false;
        // Very dark or pale highlights are still skin in many stock poses.
        // On a replacement, do not dye newly bright neutral steel at a
        // strongly colored skin boundary.
        if (Chroma(p) < 13 && Luma(p) > 160 && Chroma(original) > 28 && Luma(original) < 125)
            return false;
        return true;
    }

    static bool MetalCompatible(Color32 p, Color32 original)
    {
        if (p.a < 128) return false;
        if (NearRgb(p,original)) return true;
        if (Chroma(p) > Math.Max(38, Chroma(original) + 22)) return false;
        if (p.r > p.g + 18 && p.g > p.b + 12 &&
            !(original.r > original.g + 12 && original.g > original.b + 8)) return false;
        return true;
    }

    static bool FaceCompatible(Color32 p, Color32 original)
    {
        if (!SkinCompatible(p,original)) return false;
        if (NearRgb(p,original)) return true;
        if (Luma(p) > 115 && Chroma(p) < 22) return false;
        return true;
    }

    static float WarmWeight(Color32 p)
    {
        if (p.a < 128 || p.r < p.g + 5 || p.g < p.b + 2 || p.r < p.b + 12)
            return 0f;
        return Mathf.Clamp01((p.r-p.b)/25f) * Mathf.Clamp01(Luma(p)/38f);
    }

    // VE's recentered idle faces can differ along both axes. Match the
    // local warm opening rather than the whole sprite (which contains a
    // staff or sword). A neutral bright helm penalizes a wrong placement.
    static void FindFaceShift(FaceBuffer original,int w,int h,int sw,int sh,
        PlayerSpriteFaceMasks.Frame aperture,float xRadius,float yRadius,out int dx,out int dy)
    {
        float sx=(float)w/sw,sy=(float)h/sh;
        int rx=Mathf.Min(14,Mathf.Max(1,Mathf.RoundToInt(xRadius*sx)));
        int ry=Mathf.Min(9,Mathf.Max(1,Mathf.RoundToInt(yRadius*sy)));
        int x0=Mathf.Max(0,Mathf.FloorToInt(aperture.X*sx)-rx);
        int x1=Mathf.Min(w,Mathf.CeilToInt((aperture.X+aperture.W)*sx)+rx);
        int y0=Mathf.Max(0,Mathf.FloorToInt(aperture.Y*sy)-ry);
        int y1=Mathf.Min(h,Mathf.CeilToInt((aperture.Y+aperture.H)*sy)+ry);
        dx=dy=0;
        float bestScore=float.NegativeInfinity,baseScore=0f;
        for(int yy=-ry;yy<=ry;yy++)for(int xx=-rx;xx<=rx;xx++)
        {
            float score=0f;
            for(int y=y0;y<y1;y++)for(int x=x0;x<x1;x++)
            {
                int px=Mathf.FloorToInt((x+.5f-xx)*sw/w)-aperture.X;
                int py=Mathf.FloorToInt((y+.5f-yy)*sh/h)-aperture.Y;
                if(!aperture.Has(px,py))continue;
                Color32 c=original[(h-1-y)*w+x];
                score+=WarmWeight(c);
                if(c.a<128 || (Chroma(c)<25 && Luma(c)>125))score-=.30f;
            }
            if(xx==0&&yy==0)baseScore=score;
            float adjusted=score-.15f*(Mathf.Abs(xx)+Mathf.Abs(yy));
            if(adjusted>bestScore || (adjusted==bestScore &&
                Mathf.Abs(xx)+Mathf.Abs(yy)<Mathf.Abs(dx)+Mathf.Abs(dy)))
            {dx=xx;dy=yy;bestScore=adjusted;}
        }
        if(bestScore<3f || bestScore<=baseScore+1f)dx=dy=0;
    }

    // Fill only a small interior gap (an eye line or mouth shadow) bounded by
    // the existing face opening. Never bridge the exterior hood/helmet edge.
    static bool ApertureInterior(PlayerSpriteFaceMasks.Frame f,int x,int y)
    {
        return f.Has(x,y) || (f.Has(x-1,y)&&f.Has(x+1,y)) ||
            (f.Has(x,y-1)&&f.Has(x,y+1));
    }

    static bool NearAperture(PlayerSpriteFaceMasks.Frame f,int x,int y,int horizontal=1)
    {
        for(int oy=-1;oy<=1;oy++)for(int ox=-horizontal;ox<=horizontal;ox++)
            if(f.Has(x+ox,y+oy))return true;
        return false;
    }

    static bool DarkOpening(Color32 p)
    {
        return p.a>=128 && Luma(p)<78f && Chroma(p)<35 &&
            p.g<=p.r+12 && p.b<=p.r+15;
    }

    static bool WarmOpening(Color32 p)
    {
        return WarmWeight(p)>.16f && Luma(p)<190f;
    }

    // The projected opening is the region to REPLACE, not a second face
    // pasted over the old one. Fill internal eye-line holes and allow a
    // one-source-pixel margin only when a connected, warm exposed face is
    // actually present there. Uncovered old facial features are shadowed,
    // never left peeking through a transparent portrait sample.
    // VE's 483/16-0 face is visibly wider and repositioned compared with the
    // stock seven-pixel sliver. Use the already-loaded local replacement's
    // warm face component inside a narrowly bounded head search. This is
    // restricted to a single idle pose, no VE source or texture data shipped.
    // If the opening is ambiguous or has no reliable warm feature, leave it
    // to the conservative projected stock fallback.
    static bool TryReplaceVeThiefFace(FaceBuffer original, FaceBuffer output,
        int w,int h,int sw,int sh,PlayerSpriteFaceMasks.Frame f,
        PlayerSpriteFace.Portrait portrait,ref Result result)
    {
        float sx=(float)w/sw,sy=(float)h/sh;
        int x0=Mathf.Max(0,Mathf.FloorToInt((f.X-5)*sx));
        int x1=Mathf.Min(w,Mathf.CeilToInt((f.X+f.W+5)*sx));
        int y0=Mathf.Max(0,Mathf.FloorToInt((f.Y-4)*sy));
        // Exclude the stock neckline, staff, etc. Search the hood only.
        int y1=Mathf.Min(h,Mathf.CeilToInt((f.Y+f.H-2)*sy));
        int rw=x1-x0,rh=y1-y0;
        if(rw<3||rh<4)return false;
        int n=rw*rh;
        var warm=new bool[n];
        var seen=new bool[n];
        var colors=new Color32[n];
        for(int y=0;y<rh;y++)for(int x=0;x<rw;x++)
        {
            int k=y*rw+x;
            var c=colors[k]=original[(h-1-y-y0)*w+x+x0];
            warm[k]=WarmOpening(c)&&PlayerSpriteDye.ImportedClothCode(c)==0;
        }
        // Connect warm features across a single verified dark pixel, so a
        // shadowed eye/mouth cannot split the face into two separate cheeks.
        List<int> best=null;
        float bestScore=float.NegativeInfinity;
        var queue=new Queue<int>();
        for(int first=0;first<n;first++)
        {
            if(!warm[first]||seen[first])continue;
            var component=new List<int>();
            queue.Enqueue(first);seen[first]=true;
            int minX=rw,maxX=-1,minY=rh,maxY=-1;
            float meanX=0f,meanY=0f;
            while(queue.Count>0)
            {
                int k=queue.Dequeue(),x=k%rw,y=k/rw;
                component.Add(k);meanX+=x+.5f;meanY+=y+.5f;
                minX=Mathf.Min(minX,x);maxX=Mathf.Max(maxX,x);
                minY=Mathf.Min(minY,y);maxY=Mathf.Max(maxY,y);
                for(int oy=-2;oy<=2;oy++)for(int ox=-2;ox<=2;ox++)
                {
                    if(ox==0&&oy==0)continue;
                    int nx=x+ox,ny=y+oy;
                    if(nx<0||nx>=rw||ny<0||ny>=rh)continue;
                    int j=ny*rw+nx;
                    if(!warm[j]||seen[j])continue;
                    if(Mathf.Abs(ox)>1||Mathf.Abs(oy)>1)
                    {
                        int mx=x+Math.Sign(ox),my=y+Math.Sign(oy);
                        Color32 middle=colors[my*rw+mx];
                        if(!DarkOpening(middle)||PlayerSpriteDye.ImportedClothCode(middle)!=0)continue;
                    }
                    seen[j]=true;queue.Enqueue(j);
                }
            }
            int cw=maxX-minX+1,ch=maxY-minY+1;
            if(component.Count<Mathf.Max(7,Mathf.RoundToInt(5*sx*sy))||
                cw<Mathf.Max(3,Mathf.RoundToInt(2.5f*sx))||
                ch<Mathf.Max(4,Mathf.RoundToInt(3f*sy))||
                cw>Mathf.CeilToInt(11.5f*sx)||ch>Mathf.CeilToInt(13f*sy)||
                minX==0||maxX==rw-1||minY==0||maxY==rh-1)
                continue;
            // Do not select a narrow strap or a large fabric-colored area.
            if(cw<ch*.35f||cw>ch*1.65f||component.Count<cw*ch*.24f)continue;
            float cx=(meanX/component.Count+x0)/sx;
            float cy=(meanY/component.Count+y0)/sy;
            float distance=Mathf.Abs(cx-(f.X+f.W*.58f))+Mathf.Abs(cy-(f.Y+f.H*.43f));
            float score=component.Count/(sx*sy)-distance*.65f;
            if(score>bestScore){bestScore=score;best=component;}
        }
        if(best==null)
        {
            result.FaceMode="VE Thief actual opening not detected";
            return false;
        }
        int[] left=new int[rh],right=new int[rh];
        for(int y=0;y<rh;y++){left[y]=rw;right[y]=-1;}
        int top=rh,bottom=-1;
        foreach(int k in best)
        {
            int x=k%rw,y=k/rw;
            left[y]=Mathf.Min(left[y],x);right[y]=Mathf.Max(right[y],x);
            top=Mathf.Min(top,y);bottom=Mathf.Max(bottom,y);
        }
        // Fill only the bounded horizontal interior of the detected face.
        // Dark gaps can be bridged on a skipped row, but never expand into
        // bright hood fabric, transparent pixels or the lower neckline.
        for(int y=top+1;y<bottom;y++)
        {
            if(right[y]>=0)continue;
            int before=y-1,after=y+1;
            while(before>=top&&right[before]<0&&y-before<=2)before--;
            while(after<=bottom&&right[after]<0&&after-y<=2)after++;
            if(before<top||after>bottom||right[before]<0||right[after]<0||
                y-before>2||after-y>2)continue;
            left[y]=Mathf.Max(left[before],left[after]);
            right[y]=Mathf.Min(right[before],right[after]);
            if(right[y]<left[y])right[y]=-1;
        }
        var allowed=new bool[n];
        int candidateCount=0,rowsFound=0;
        float centerX=0f,light=0f;
        for(int y=top;y<=bottom;y++)
        {
            if(right[y]<0)continue;
            centerX+=(left[y]+right[y]+1)*.5f;rowsFound++;
            for(int x=left[y];x<=right[y];x++)
            {
                int k=y*rw+x;Color32 c=colors[k];
                if(c.a<128||PlayerSpriteDye.ImportedClothCode(c)!=0)continue;
                if(!warm[k]&&!DarkOpening(c)&&!(Chroma(c)<=40&&Luma(c)<170))continue;
                allowed[k]=true;candidateCount++;light+=Luma(c);
            }
        }
        if(rowsFound==0||candidateCount<7)return false;
        centerX/=rowsFound;
        float centerY=(top+bottom+1)*.5f;
        float zoom=Mathf.Clamp((bottom-top+1)/sy/portrait.HalfSpec.HalfHeight,.72f,1.42f);
        var samples=new Color32[n];int visible=0;
        for(int y=top;y<=bottom;y++)for(int x=0;x<rw;x++)
        {
            int k=y*rw+x;if(!allowed[k])continue;
            Color32 p=f.HalfGeometry.SampleCenteredImported(portrait,
                (x+.5f-centerX)/sx,(y+.5f-centerY)/sy,result.Scale,zoom);
            samples[k]=p;if(p.a>=128)visible++;
        }
        result.FaceCandidates=candidateCount;result.FaceVisible=visible;
        if(visible<Math.Max(5,candidateCount/2))
        {
            result.FaceMode="VE Thief opening detected but portrait coverage insufficient";
            return false;
        }
        float shade=Mathf.Lerp(.72f,.88f,Mathf.InverseLerp(14,100,light/candidateCount));
        var painted=new bool[n];
        for(int y=top;y<=bottom;y++)for(int x=0;x<rw;x++)
        {
            int k=y*rw+x;
            if(!allowed[k])continue;
            int i=(h-1-y-y0)*w+x+x0;
            Color32 c=colors[k],p=samples[k];
            if(p.a>=128)
            {
                output[i]=new Color32((byte)Mathf.Clamp(Mathf.RoundToInt(p.r*shade),0,255),
                    (byte)Mathf.Clamp(Mathf.RoundToInt(p.g*shade),0,255),
                    (byte)Mathf.Clamp(Mathf.RoundToInt(p.b*shade),0,255),c.a);
                result.Face++;painted[k]=true;
            }
            else if(warm[k])
            {
                byte v=(byte)Mathf.Clamp(Mathf.RoundToInt(Luma(c)*.24f),5,25);
                output[i]=new Color32(v,(byte)Mathf.RoundToInt(v*.88f),(byte)Mathf.RoundToInt(v*.79f),c.a);
                result.Face++;result.Cleared++;painted[k]=true;
            }
        }
        result.FaceZoom=zoom;
        result.FaceMode="VE Thief actual face opening";
        result.FaceMask=DescribeFaceMask(painted,rw,rh,x0,y0);
        return true;
    }

    // A one-time diagnostic for the target pose. Coordinates only, no pixels
    // or mod artwork exported. y is measured down from the texture top.
    static string DescribeFaceMask(bool[] pixels,int w,int h,int x0,int y0)
    {
        if(pixels==null)return "none";
        var s=new System.Text.StringBuilder();
        s.Append("origin=").Append(x0).Append(",").Append(y0).Append(" rows=");
        for(int y=0;y<h;y++)
        {
            if(y>0)s.Append("/");
            for(int x=0;x<w;x++)s.Append(pixels[y*w+x]?'#':'.');
        }
        return s.ToString();
    }

    // Keep confirmed male and beast portraits on their existing paths.
    // These are face-fit changes across the six humanoid female races,
    // not per-face tweaks, and only the two reported 45-degree openings.
    internal static bool DreamFemaleAngle(int archive,int record,PlayerSpriteFace.Portrait portrait)
    {
        if(portrait==null||portrait.HalfIndex<80||portrait.HalfIndex>=140)return false;
        return (archive==483&&(record==11||record==16))||(archive==485&&record==16);
    }
    // Vanilla uses each portrait's own half-size crop, including smaller
    // humanoid crops and the naturally wider beast crops. DREAM can retain
    // their full detail, but a fit-to-opening must not normalize every
    // shorter humanoid crop up to the largest one.
    internal static float DreamPortraitRelativeScale(PlayerSpriteFace.Portrait portrait)
    {
        if(portrait==null||portrait.HalfSpec==null||portrait.HalfIndex<0||portrait.HalfIndex>=160||
            portrait.HalfIndex%80>=60)return 1f;
        float nominal=portrait.HalfIndex<80?11f:10f;
        return Mathf.Clamp(portrait.HalfSpec.HalfHeight/nominal,.8f,1f);
    }

    internal static bool DreamMaleHoodFix(int archive,int record,PlayerSpriteFace.Portrait portrait)
    {
        return portrait!=null&&portrait.HalfIndex>=0&&portrait.HalfIndex<80&&
            ((record==16&&(archive==476||archive==484||archive==490))||
             (record==15&&(archive==476||archive==484)));
    }

    // TEST70: female Sorcerer/Rogue frontal helmets are slightly too far
    // right in DREAM. Use a short horizontal sample shift in the existing
    // verified native aperture rather than changing the whole opening.
    internal static bool DreamFemaleFrontHelm(int archive,int record,int frame,PlayerSpriteFace.Portrait portrait)
    {
        return record==15&&frame==0&&(archive==477||archive==479)&&
            portrait!=null&&portrait.HalfIndex>=80&&portrait.HalfIndex<160;
    }

    // Match the intact GPU portrait texture bounds exactly on the CPU
    // path; do not sample neck/hair outside the authored portrait crop.
    static Color32 SampleDreamThief(PlayerSpriteFace.Portrait portrait,float fromX,float fromY,float scale,float zoom)
    {
        var spec=portrait.HalfSpec;
        float hx=spec.HalfWidth*.5f+fromX/zoom,hy=spec.HalfHeight*.5f+fromY/zoom;
        if(hx<0||hy<0||hx>=spec.HalfWidth||hy>=spec.HalfHeight)return default(Color32);
        return spec.SampleRescaled(portrait.Pixels,hx,hy,false,scale*zoom);
    }

    static void ReplaceFace(FaceBuffer original, FaceBuffer output,Color32[] stock,
        int w,int h,int sw,int sh,int archive,int record,PlayerSpriteFaceMasks.Frame f,
        PlayerSpriteFace.Portrait portrait,bool ve,Color32? skin,ref Result result,bool directDream=false,int frame=0)
    {
        bool veThief=ve&&archive==483&&(record==11||record==16);
        if(veThief&&TryReplaceVeThiefFace(original,output,w,h,sw,sh,f,portrait,ref result))
            return;
        string thiefFallback=veThief?result.FaceMode:null;
        float sx=(float)w/sw,sy=(float)h/sh;
        int dx=0,dy=0;
        bool veFront=ve&&record==15;
        bool dreamAngle=!ve&&record%5==1;
        int portraitRace=(portrait.HalfIndex%80)/10;
        bool hood=PlayerSpriteFace.IsHood(archive);
        bool thiefPartial=archive==483&&record==16;
        bool thiefIdle=archive==483&&(record==11||record==16);
        // TEST69: the opening belongs to the sprite, not the portrait race.
        // Generalize all prior physical fit/occlusion repairs on known 8x
        // DREAM frames across the matching gender. Keep the older fallback
        // behavior for unrelated replacement dimensions exactly as it was.
        bool exactDream=!ve&&(directDream||(w==sw*8&&h==sh*8));
        bool malePortrait=portrait.HalfIndex>=0&&portrait.HalfIndex<80;
        bool femalePortrait=portrait.HalfIndex>=80&&portrait.HalfIndex<160;
        bool nordMale=portrait.HalfIndex>=20&&portrait.HalfIndex<30;
        bool dreamMale=exactDream?malePortrait:nordMale;
        bool dreamHoodAngle=dreamAngle&&hood&&(archive%2==0)&&malePortrait&&(portraitRace!=7||(exactDream&&(archive==476||archive==484||archive==490)));
        bool raiseFront=!ve&&record==15&&(archive==484||archive==488)&&malePortrait&&(portraitRace!=7||exactDream);
        bool dreamMaleRepair=!ve&&(exactDream||nordMale)&&DreamMaleHoodFix(archive,record,portrait);
        bool dreamFemaleArcher=exactDream&&femalePortrait&&archive==481&&record==15;
        bool dreamFemaleFrontHelmet=exactDream&&DreamFemaleFrontHelm(archive,record,frame,portrait);
        bool dreamFemaleWarrior=exactDream&&femalePortrait&&archive==487&&record==15;
        bool dreamFemaleThief=exactDream&&archive==483&&DreamFemaleAngle(archive,record,portrait);
        bool dreamFemaleMage=exactDream&&archive==485&&DreamFemaleAngle(archive,record,portrait);
        bool dreamFrontThief=exactDream&&malePortrait&&archive==484&&record==15;
        float hoodLift=0f;
        if(!ve&&dreamMale&&record==16)
        {
            if(archive==476||archive==484||archive==490)hoodLift=.95f;
            else if(archive==486&&nordMale)hoodLift=.30f;
        }
        // DREAM's male Warrior frontal face looked offset behind the
        // replacement visor. Fit to the locally detected opening rather
        // than the stock quarter-angled portrait-specific offset.
        bool dreamMaleWarrior=!ve&&dreamMale&&archive==488&&record==15;
        // VE hoodie leftovers were old facial shadows under a new portrait.
        // On matching male idle hood poses, suppress only uncovered dark
        // pixels within the already verified opening, not its fabric rim.
        bool veMaleHoodIdle=ve&&malePortrait&&hood&&(record==15||record==16);
        bool removeColorHalo=!ve&&skin.HasValue&&portraitRace!=7&&portraitRace!=3&&
            (skin.Value.g>skin.Value.r+10||skin.Value.b>skin.Value.r+12);
        if(veFront)FindFaceShift(original,w,h,sw,sh,f,3f,2f,out dx,out dy);
        else if(dreamMaleWarrior)FindFaceShift(original,w,h,sw,sh,f,2f,exactDream?3f:1.5f,out dx,out dy);
        else if(dreamFemaleArcher||dreamFemaleWarrior||dreamFrontThief)FindFaceShift(original,w,h,sw,sh,f,2f,2f,out dx,out dy);
        else if(dreamAngle)FindFaceShift(original,w,h,sw,sh,f,1.5f,1f,out dx,out dy);
        result.Shift=dx;result.ShiftY=dy;
        int horizontal=veFront?2:1;
        int x0=Mathf.Max(0,Mathf.FloorToInt((f.X-horizontal)*sx)+dx);
        int x1=Mathf.Min(w,Mathf.CeilToInt((f.X+f.W+horizontal)*sx)+dx);
        int y0=Mathf.Max(0,Mathf.FloorToInt((f.Y-1)*sy)+dy);
        int y1=Mathf.Min(h,Mathf.CeilToInt((f.Y+f.H+1)*sy)+dy);
        int rw=x1-x0,rh=y1-y0;
        if(rw<=0||rh<=0)return;
        var eligible=new bool[rw*rh];var extend=new bool[rw*rh];
        var seeds=new Queue<int>();
        for(int y=0;y<rh;y++)for(int x=0;x<rw;x++)
        {
            int px=Mathf.FloorToInt((x+x0+.5f-dx)*sw/w)-f.X;
            int py=Mathf.FloorToInt((y+y0+.5f-dy)*sh/h)-f.Y;
            bool near=NearAperture(f,px,py,horizontal);
            // The very warm forehead of the three low male hood poses
            // can lie two native rows above the old aperture. Accept only
            // a source-verified warm continuation, never an arbitrary
            // matching-color piece of hood. Mage needs only sample lift.
            bool upperContinuation=hoodLift>.5f&&!near&&NearAperture(f,px,py+1,0);
            if(!near&&!upperContinuation)continue;
            int i=(h-1-y-y0)*w+x+x0, k=y*rw+x;
            Color32 c=original[i];
            if(c.a<128)continue;
            bool inside=ApertureInterior(f,px,py);
            Color32 baseline=stock[(sh-1-Mathf.Clamp(f.Y+py,0,sh-1))*sw+Mathf.Clamp(f.X+px,0,sw-1)];
            if(upperContinuation)
            {
                if(WarmOpening(c)&&WarmOpening(baseline)&&PlayerSpriteDye.ImportedClothCode(c)==0)
                {eligible[k]=true;seeds.Enqueue(k);}
                continue;
            }
            if(inside&&(FaceCompatible(c,baseline)||DarkOpening(c)||WarmOpening(c)))
            {eligible[k]=true;seeds.Enqueue(k);}
            else if(WarmOpening(c)||
                (thiefPartial&&DarkOpening(c)&&DarkOpening(baseline)))extend[k]=true;
        }
        // Connected expansion cannot escape the aperture's one-pixel ring.
        // Require an actual warm neighbor, not merely a nearby dark hood.
        while(seeds.Count>0)
        {
            int k=seeds.Dequeue(),x=k%rw,y=k/rw;
            Color32 seedColor=original[(h-1-y-y0)*w+x+x0];
            if(!WarmOpening(seedColor)&&!(thiefPartial&&DarkOpening(seedColor)))continue;
            for(int oy=-1;oy<=1;oy++)for(int ox=-1;ox<=1;ox++)
            {
                int nx=x+ox,ny=y+oy;
                if(nx<0||nx>=rw||ny<0||ny>=rh)continue;
                int j=ny*rw+nx;
                if(!extend[j]||eligible[j])continue;
                eligible[j]=true;seeds.Enqueue(j);
            }
        }

        // Keep TEST57's successful DREAM front and VE angled mappings
        // exactly. Only the reported problem orientations change.
        float zoom=ve?1.06f:(dreamAngle?1.04f:1.16f);
        float centerX=0f,centerY=0f;
        if(veFront||dreamHoodAngle||thiefPartial||dreamMaleWarrior||dreamFemaleArcher||dreamFemaleWarrior||dreamFrontThief||dreamFemaleThief||dreamFemaleMage)
        {
            int minY=rh,maxY=-1,allMinX=rw,allMaxX=-1,rowsFound=0;
            float rowCenter=0f,warmX=0f,warmTotal=0f;
            for(int y=0;y<rh;y++)
            {
                int minX=rw,maxX=-1;
                for(int x=0;x<rw;x++)
                {
                    if(!eligible[y*rw+x])continue;
                    minX=Mathf.Min(minX,x);maxX=Mathf.Max(maxX,x);
                    float weight=WarmWeight(original[(h-1-y-y0)*w+x+x0]);
                    warmX+=(x+.5f)*weight;warmTotal+=weight;
                }
                if(maxX<0)continue;
                rowCenter+=(minX+maxX+1)*.5f;rowsFound++;
                allMinX=Mathf.Min(allMinX,minX);allMaxX=Mathf.Max(allMaxX,maxX);
                minY=Mathf.Min(minY,y);maxY=Mathf.Max(maxY,y);
            }
            if(rowsFound==0)return;
            centerX=rowCenter/rowsFound;
            // Blend the detected warm face center with the bounded opening,
            // so a bright cheek alone cannot pull the whole face sideways.
            if(warmTotal>=3f)
                centerX=Mathf.Lerp(centerX,warmX/warmTotal,.5f);
            centerY=(minY+maxY+1)*.5f;
            // Fit by height; the helmet/hood may hide the sides. Uniform
            // scaling preserves the portrait's eye/nose/chin proportions.
            if(veFront)
                zoom=Mathf.Clamp((maxY-minY+1)/sy/portrait.HalfSpec.HalfHeight,.95f,1.22f);
            else if(dreamFemaleThief)
            {
                // Fit the intact local portrait to the bounded opening, as
                // the live shader does. Avoid combining a pre-cut quarter
                // portrait, a tiny zoom and a large sideways translation.
                // The real hood aperture already hides the far side.
                float spanX=allMaxX-allMinX+1,spanY=maxY-minY+1;
                float byHeight=spanY/sy/portrait.HalfSpec.HalfHeight;
                float byWidth=spanX/sx/portrait.HalfSpec.HalfWidth;
                zoom=Mathf.Max(byHeight,Mathf.Min(byWidth,byHeight*1.22f))*.95f*DreamPortraitRelativeScale(portrait);
                centerX=(allMinX+allMaxX+1)*.5f+spanX*.12f;
                centerY-=spanY*.02f;
            }
            else if(dreamFemaleMage)
            {
                zoom=Mathf.Clamp((maxY-minY+1)/sy/portrait.HalfSpec.HalfHeight,.62f,1.10f)*.94f*DreamPortraitRelativeScale(portrait);
                centerX-=(allMaxX-allMinX+1)*.08f;
                centerY-=(maxY-minY+1)*.035f;
            }
            else if(dreamMaleWarrior||dreamFemaleArcher||dreamFemaleWarrior||dreamFrontThief)
                zoom=Mathf.Clamp((maxY-minY+1)/sy/portrait.HalfSpec.HalfHeight,.92f,1.10f)*DreamPortraitRelativeScale(portrait);
        }
        result.FaceZoom=zoom;
        result.FaceMode=dreamFemaleThief?"DREAM Thief full crop in quarter opening":dreamFemaleMage?"DREAM Mage visible opening":thiefPartial?(veThief?"VE Thief fallback: "+thiefFallback:"Thief partial opening"):veFront?"VE centered":
            dreamMaleWarrior?"DREAM male Warrior centered":hoodLift>0f?"DREAM male hood raised":
            dreamHoodAngle?"DREAM hood alignment":raiseFront?"DREAM raised":dreamAngle?"DREAM angled":"TEST57 placement";
        var sampled=new Color32[rw*rh];int visible=0,allowed=0;
        float faceLight=0f;
        for(int y=0;y<rh;y++)for(int x=0;x<rw;x++)
        {
            int k=y*rw+x;
            if(!eligible[k])continue;
            allowed++;
            faceLight+=Luma(original[(h-1-y-y0)*w+x+x0]);
            float px=(x+x0+.5f-dx)*sw/w-f.X,py=(y+y0+.5f-dy)*sh/h-f.Y;
            float fromX=(x+.5f-centerX)/sx,fromY=(y+.5f-centerY)/sy;
            Color32 p;
            if(dreamFemaleThief)
                p=SampleDreamThief(portrait,fromX,fromY,result.Scale,zoom);
            else if(dreamFemaleMage)
                p=f.HalfGeometry.SampleCenteredImported(portrait,fromX,fromY,result.Scale,zoom);
            else if(thiefPartial)
                // The stock 45 degree Thief has only seven visible original
                // face pixels. Show a cropped eye/cheek, not a squeezed full
                // face. True side (90 degree) remains hidden by the hood.
                p=f.HalfGeometry.SampleCenteredImported(portrait,fromX+.9f,fromY-.8f,result.Scale,zoom);
            else if(veFront)
                p=f.HalfGeometry.SampleCenteredImported(portrait,fromX,fromY,result.Scale,zoom);
            else if(dreamMaleWarrior)
                p=f.HalfGeometry.SampleCenteredImported(portrait,fromX,fromY+(exactDream?2.25f:1.25f),result.Scale,zoom);
            else if(dreamFemaleArcher)
                // Reduce the old left bias: move the portrait a little right
                // without moving the aperture or changing its scale.
                p=f.HalfGeometry.SampleCenteredImported(portrait,fromX-.10f,fromY,result.Scale,zoom);
            else if(dreamFemaleFrontHelmet)
                // Positive source X shifts the artwork left. Preserve the
                // original fit and crop offsets; no live stencil needed.
                p=f.HalfGeometry.SampleImported(portrait,px+.65f,py,result.Scale,zoom);
            else if(dreamFemaleWarrior||dreamFrontThief)
                p=f.HalfGeometry.SampleCenteredImported(portrait,fromX,fromY+(dreamFemaleWarrior ? .75f : .40f),result.Scale,zoom);
            else if(dreamHoodAngle)
                p=f.HalfGeometry.SampleHoodAngleImported(portrait,px,py,fromX,fromY,result.Scale,zoom,hoodLift);
            else
                p=f.HalfGeometry.SampleImported(portrait,px,py+(raiseFront ? .45f : 0f),result.Scale,zoom);
            if(p.a<128)continue;
            sampled[k]=p;visible++;
        }
        if(dreamFemaleThief&&visible<allowed/2)
        {
            // A rare very asymmetric local aperture can still miss the
            // portrait. Retry once without the lateral translation before
            // clearing anything. Keep the more visible result.
            float retryX=centerX;
            float minX=rw,maxX=-1;
            for(int y=0;y<rh;y++)for(int x=0;x<rw;x++)if(eligible[y*rw+x])
            {minX=Mathf.Min(minX,x);maxX=Mathf.Max(maxX,x);}
            if(maxX>=minX)retryX=(minX+maxX+1)*.5f;
            var retry=new Color32[rw*rh];int count=0;
            for(int y=0;y<rh;y++)for(int x=0;x<rw;x++)
            {
                int k=y*rw+x;
                if(!eligible[k])continue;
                Color32 p=SampleDreamThief(portrait,(x+.5f-retryX)/sx,
                    (y+.5f-centerY)/sy,result.Scale,zoom);
                if(p.a>=128){retry[k]=p;count++;}
            }
            if(count>visible){sampled=retry;visible=count;}
        }
        if(dreamMaleRepair)
        {
            // The horizontal dark stripe was an uncovered line of old face
            // pixels. Close only holes bounded by new portrait samples and
            // the validated native opening. Do not expand the hood outline.
            var fixedSamples=(Color32[])sampled.Clone();
            int limit=Mathf.Max(1,Mathf.CeilToInt(result.Scale));
            for(int y=0;y<rh;y++)for(int x=0;x<rw;x++)
            {
                int k=y*rw+x;
                if(!eligible[k]||sampled[k].a>=128)continue;
                int px=Mathf.FloorToInt((x+x0+.5f-dx)*sw/w)-f.X;
                int py=Mathf.FloorToInt((y+y0+.5f-dy)*sh/h)-f.Y;
                if(!ApertureInterior(f,px,py))continue;
                Color32 above=default(Color32),below=default(Color32),left=default(Color32),right=default(Color32);
                for(int d=1;d<=limit;d++)
                {
                    if(y>=d&&above.a<128)above=sampled[(y-d)*rw+x];
                    if(y+d<rh&&below.a<128)below=sampled[(y+d)*rw+x];
                    if(x>=d&&left.a<128)left=sampled[y*rw+x-d];
                    if(x+d<rw&&right.a<128)right=sampled[y*rw+x+d];
                }
                if(above.a>=128&&below.a>=128)
                    fixedSamples[k]=Color32.Lerp(above,below,.5f);
                else if(left.a>=128&&right.a>=128)
                    fixedSamples[k]=Color32.Lerp(left,right,.5f);
                else if(py<f.H*.45f&&below.a>=128&&above.a<128)
                    // A single missing upper forehead row, bounded by the
                    // exact stock face opening, not a hood-rim expansion.
                    fixedSamples[k]=below;
                if(fixedSamples[k].a>=128)visible++;
            }
            sampled=fixedSamples;
        }
        // An occluded/incompatible face should retain original art rather
        // than being blanked out by an almost-empty portrait.
        bool traceVeIdle=ve&&(record==15||record==16);
        if(traceVeIdle||dreamFemaleThief){result.FaceCandidates=allowed;result.FaceVisible=visible;}
        if(visible<Math.Max(4,allowed/(dreamFemaleThief?2:4)))return;
        var paintedMask=traceVeIdle?new bool[rw*rh]:null;
        // Use the aperture's overall lighting, not a per-pixel imprint of
        // the replacement's old eyebrows, eyes or dark horizontal stripe.
        float light=faceLight/Math.Max(1,allowed);
        float shade=thiefIdle?Mathf.Lerp(.72f,.88f,Mathf.InverseLerp(14,100,light)):
            hood?Mathf.Lerp(.48f,.66f,Mathf.InverseLerp(14,100,light)):
            Mathf.Lerp(.78f,1f,Mathf.InverseLerp(20,160,light));
        for(int y=0;y<rh;y++)for(int x=0;x<rw;x++)
        {
            int k=y*rw+x;
            if(!eligible[k])continue;
            int i=(h-1-y-y0)*w+x+x0;
            Color32 c=original[i],p=sampled[k];
            if(p.a>=128)
            {
                output[i]=new Color32((byte)Mathf.Clamp(Mathf.RoundToInt(p.r*shade),0,255),
                    (byte)Mathf.Clamp(Mathf.RoundToInt(p.g*shade),0,255),
                    (byte)Mathf.Clamp(Mathf.RoundToInt(p.b*shade),0,255),c.a);
                result.Face++;
                if(paintedMask!=null)paintedMask[k]=true;
            }
            else if(WarmOpening(c)||
                ((veMaleHoodIdle||dreamMaleRepair||dreamFemaleThief)&&DarkOpening(c)&&
                 (dreamMaleRepair||dreamFemaleThief||PlayerSpriteDye.ImportedClothCode(c)==0)&&
                 ApertureInterior(f,
                    Mathf.FloorToInt((x+x0+.5f-dx)*sw/w)-f.X,
                    Mathf.FloorToInt((y+y0+.5f-dy)*sh/h)-f.Y)))
            {
                // A warm fragment or dark old facial feature left outside the new portrait would read
                // as a second eye, nose or chin. Retain the original local
                // luminance variation in a subdued shadow of the opening.
                byte v=(byte)Mathf.Clamp(Mathf.RoundToInt(Luma(c)*.24f),5,hood?25:38);
                output[i]=new Color32(v,(byte)Mathf.RoundToInt(v*.88f),(byte)Mathf.RoundToInt(v*.79f),c.a);
                result.Face++;result.Cleared++;
                if(paintedMask!=null)paintedMask[k]=true;
            }
            else if(removeColorHalo)
            {
                // In the verified face opening only: a human portrait
                // surrounded by custom green/purple skin should not retain
                // isolated tinted shadow pixels. Leave neck/body unchanged.
                output[i]=original[i];
            }
        }
        if(paintedMask!=null)result.FaceMask=DescribeFaceMask(paintedMask,rw,rh,x0,y0);
    }

    static bool DreamSkinCompatible(Color32 p,Color32 stock,float overlap)
    {
        if(SkinCompatible(p,stock))return true;
        // DREAM smoothed some strongly lit skin into very pale highlights.
        // Admit those only INSIDE a validated stock skin mask, not a color
        // flood into adjacent unmasked cloth or armor.
        return overlap>=.80f && p.a>=128 && Luma(p)>135f &&
            p.g<=p.r+8 && p.b<=p.g+9 && p.b<=p.r+12;
    }

    static void CompositeDreamSkin(Color32[] pixels,List<PlayerSpriteSkin.Pixel> locations,
        Color32? tone,float strength)
    {
        if(!tone.HasValue)return;
        Color target=tone.Value,shadow=target*.23f;
        // Unlike the stock palette the replacement already has very smooth
        // broad highlights. Keep their brightness variation without washing
        // a green/purple/dark skin tone almost back to white.
        Color highlight=Color.Lerp(target,Color.white,.30f);
        foreach(var p in locations)
        {
            Color shade=p.Shade<.58f?Color.Lerp(shadow,target,p.Shade/.58f):
                Color.Lerp(target,highlight,(p.Shade-.58f)/.42f);
            Color32 old=pixels[p.Index];
            Color32 c=Color.Lerp(old,shade,Mathf.Clamp01(strength));
            c.a=old.a;pixels[p.Index]=c;
        }
    }

    // Unity/ARENA2 I/O is performed on the main thread. The worker only
    // receives this small original-frame pixel buffer and immutable metadata.
    internal sealed class PreparedFrame
    {
        internal readonly Color32[] Pixels;
        internal readonly int Width,Height;
        internal readonly string Reason;
        internal readonly int EffectiveRecord;
        internal PreparedFrame(Color32[] pixels,int w,int h,string reason,int effectiveRecord=-1)
        { Pixels=pixels;Width=w;Height=h;Reason=reason;EffectiveRecord=effectiveRecord; }
    }

    internal PreparedFrame PrepareFrame(int archive,int record,int frame)
    {
        if(record<0||frame<0)return new PreparedFrame(null,0,0,"missing frame identity");
        if(!LoadArchive(archive)||record>=file.RecordCount||frame>=file.GetFrameCount(record))
            return new PreparedFrame(null,0,0,"no matching ARENA2 frame");
        DFSize size;
        Color32[] stock=file.GetColor32(record,frame,0,0,out size);
        if(stock==null||size==null||size.Width<=0||size.Height<=0||
            stock.Length!=size.Width*size.Height)
            return new PreparedFrame(null,0,0,"invalid ARENA2 frame");
        return new PreparedFrame(stock,size.Width,size.Height,null,record);
    }

    // DFU's female Thief idle 45-degree record is 11, but DREAM uses the
    // separate stock record 16 artwork for that slot (observed 376x648 =
    // 47x81 * 8). Only route the geometry on an exact known scale; the
    // displayed sprite, UVs and record selection are never changed.
    internal static int ProjectionRecord(int archive,int record,int frame,int width,int height,bool ve)
    {
        if(archive==483&&record==11&&frame==0)
        {
            float scale=ve?1.5f:8f;
            if(Mathf.Abs(width-47*scale)<=.51f&&Mathf.Abs(height-81*scale)<=.51f)
                return 16;
        }
        return record;
    }
    internal PreparedFrame PrepareFrameForTexture(int archive,int record,int frame,int width,int height,bool ve)
    {return PrepareFrame(archive,ProjectionRecord(archive,record,frame,width,height,ve),frame);}
    internal static bool FitsStock(PreparedFrame f,int w,int h)
    {
        return f!=null&&f.Pixels!=null&&FitsStock(f.Width,f.Height,w,h);
    }
    internal static bool FitsStock(int sw,int sh,int w,int h)
    {
        if(sw<=0||sh<=0||w<=0||h<=0)return false;
        float x=(float)w/sw,y=(float)h/sh,scale=(x+y)*.5f;
        return scale>=.85f&&scale<=12f&&
            Mathf.Abs(x-y)<=Mathf.Max(.065f*scale,1.5f/Mathf.Min(sw,sh));
    }

    // 'original' is the unchanged imported albedo; 'output' already has
    // optional cloth dyes. Apply the other channels independently afterwards.
    internal Result Composite(Color32[] original, Color32[] output, int width, int height,
        int archive, int record, int frame, uint metal, Color32? skin, float skinStrength,
        PlayerSpriteFace.Portrait portrait, bool centerFrontIdle)
    {
        if(metal==0&&!skin.HasValue&&portrait==null)return new Result{Reason="not requested"};
        return CompositePrepared(original,output,width,height,archive,record,frame,metal,skin,skinStrength,
            portrait,centerFrontIdle,PrepareFrameForTexture(archive,record,frame,width,height,centerFrontIdle));
    }

    // Bounded bottom-up buffer for face placement. A local head patch
    // can use the existing placement routines without a full-frame copy.
    internal sealed class FaceBuffer
    {
        internal readonly Color32[] Pixels;
        internal readonly int FullWidth,FullHeight,X,Y,W,H;
        internal FaceBuffer(Color32[] pixels,int width,int height)
            :this(pixels,width,height,0,0,width,height){}
        internal FaceBuffer(Color32[] pixels,int width,int height,int x,int y,int w,int h)
        { Pixels=pixels;FullWidth=width;FullHeight=height;X=x;Y=y;W=w;H=h; }
        int Local(int i)
        {
            if(W==FullWidth&&H==FullHeight)return i;
            int x=i%FullWidth-X,y=i/FullWidth-Y;
            return x>=0&&y>=0&&x<W&&y<H?y*W+x:-1;
        }
        internal Color32 this[int i]
        {
            get { int j=Local(i);return j>=0?Pixels[j]:default(Color32); }
            set { int j=Local(i);if(j>=0)Pixels[j]=value; }
        }
    }

    internal sealed class ShaderFrame
    {
        internal FaceBuffer Head;
        internal PreparedFrame Stock;
        internal PlayerSpriteFaceMasks.Frame Aperture;
        internal Result Projection;
        internal int Archive,Record,Frame,Width,Height;
        internal bool VE,DreamExact;
    }

    internal static FaceBuffer PrepareShaderFace(ShaderFrame data,PlayerSpriteFace.Portrait portrait,
        bool greenHalo,out Result result)
    {
        result=data.Projection;
        if(data.Head==null||data.Aperture==null||portrait==null||portrait.HalfSpec==null)return null;
        var h=data.Head;
        // Transparent means let the shader apply cloth/skin/metal. Existing
        // face replacement writes original nonzero alpha for both painted
        // pixels and halo restoration, so even a black face is unambiguous.
        var overlay=new FaceBuffer(new Color32[h.W*h.H],h.FullWidth,h.FullHeight,h.X,h.Y,h.W,h.H);
        ReplaceFace(h,overlay,data.Stock.Pixels,data.Width,data.Height,data.Stock.Width,data.Stock.Height,
            data.Archive,data.Record,data.Aperture,portrait,data.VE,greenHalo?(Color32?)new Color32(0,255,0,255):null,ref result,data.DreamExact,data.Frame);
        int left=h.W,right=-1,bottom=h.H,top=-1;
        for(int y=0;y<h.H;y++)for(int x=0;x<h.W;x++)
            if(overlay.Pixels[y*h.W+x].a>0)
            {left=Mathf.Min(left,x);right=Mathf.Max(right,x);bottom=Mathf.Min(bottom,y);top=Mathf.Max(top,y);}
        if(right<left||top<bottom)return null;
        int patchW=right-left+1,patchH=top-bottom+1;
        var patch=new Color32[patchW*patchH];
        for(int y=0;y<patchH;y++)Array.Copy(overlay.Pixels,(y+bottom)*h.W+left,patch,y*patchW,patchW);
        return new FaceBuffer(patch,h.FullWidth,h.FullHeight,h.X+left,h.Y+bottom,patchW,patchH);
    }

    // TEST66 immediate shader face overlay. Build ONLY a small head proxy
    // from the user's local ARENA2 artwork (never from a DREAM/VE texture).
    // The existing placement functions run on this bounded reference grid;
    // the fragment shader still rejects incompatible live replacement pixels.
    // 3x provides enough samples to retain the original portrait pixels on
    // high-res sprites, without allocating a full-size synthesized frame.
    internal static FaceBuffer PrepareDirectFace(PreparedFrame stock,int archive,int record,int frame,
        PlayerSpriteFace.Portrait portrait,bool ve,bool dreamExact,out Result result)
    {
        result=new Result{Reason="no compatible face"};
        if(stock==null||stock.Pixels==null||portrait==null||portrait.HalfSpec==null)return null;
        var f=PlayerSpriteFaceMasks.Get(archive,record,frame);
        int sw=stock.Width,sh=stock.Height;
        if(f==null||f.HalfGeometry==null||!f.Matches(stock.Pixels,sw,sh,0))return null;
        int scale=ve?2:3,w=sw*scale,h=sh*scale;
        int x0=Mathf.Max(0,(f.X-8)*scale),x1=Mathf.Min(w,(f.X+f.W+8)*scale);
        int top=Mathf.Max(0,(f.Y-7)*scale),bottom=Mathf.Min(h,(f.Y+f.H+7)*scale);
        int y0=h-bottom,cw=x1-x0,ch=bottom-top;
        if(cw<=0||ch<=0)return null;
        var pixels=new Color32[cw*ch];
        for(int y=0;y<ch;y++)for(int x=0;x<cw;x++)
            pixels[y*cw+x]=stock.Pixels[((y0+y)/scale)*sw+(x0+x)/scale];
        var data=new ShaderFrame{Stock=stock,Archive=archive,Record=record,Frame=frame,
            Width=w,Height=h,VE=ve,DreamExact=dreamExact,Aperture=f,Head=new FaceBuffer(pixels,w,h,x0,y0,cw,ch),
            Projection=new Result{Scale=scale,Overlap=1f,Reason="direct native head reference"}};
        return PrepareShaderFace(data,portrait,false,out result);
    }

    // Pure CPU projection: no Unity objects, asset loading, material,
    // rendering or player settings are accessed from the background worker.
    internal static Result CompositePrepared(Color32[] original, Color32[] output, int width, int height,
        int archive, int record, int frame, uint metal, Color32? skin, float skinStrength,
        PlayerSpriteFace.Portrait portrait, bool centerFrontIdle,PreparedFrame prepared)
    {
        var result=new Result{Reason="not requested"};
        if(metal==0&&!skin.HasValue&&portrait==null)return result;
        if(original==null||output==null||original.Length!=output.Length||
            width<=0||height<=0||(long)width*height!=original.LongLength||record<0||frame<0)
        {result.Reason="missing frame identity";return result;}
        if(prepared==null||prepared.Pixels==null)
        {result.Reason=prepared!=null?prepared.Reason:"no prepared ARENA2 frame";return result;}
        if(prepared.EffectiveRecord>=0)record=prepared.EffectiveRecord;
        Color32[] stock=prepared.Pixels;
        int sw=prepared.Width,sh=prepared.Height;
        float sxScale=(float)width/sw, syScale=(float)height/sh;
        result.Scale = (sxScale+syScale)*.5f;
        if (result.Scale < .85f || result.Scale > 12f ||
            Mathf.Abs(sxScale-syScale) > Mathf.Max(.065f*result.Scale, 1.5f/Mathf.Min(sw,sh)))
        { result.Reason = "different frame proportions"; return result; }

        // Verify that the normalized opaque silhouette resembles the original
        // pose. Reject an entirely redrawn/padded/rearranged frame, but allow
        // small alpha changes due to antialiasing and retouching.
        // Reuse the exact same pixel-centered source samples for silhouette
        // validation and recoloring. Avoid millions of repeated divisions.
        var mapX=new int[width];var mapY=new int[height];
        for(int x=0;x<width;x++)mapX[x]=Mathf.Min(sw-1,Mathf.FloorToInt((x+.5f)*sw/width));
        for(int y=0;y<height;y++)mapY[y]=Mathf.Min(sh-1,Mathf.FloorToInt((y+.5f)*sh/height));
        int intersection=0, union=0;
        for (int ty=0;ty<height;ty++)
        {
            int sy=mapY[ty];
            for (int x=0;x<width;x++)
            {
                int sx=mapX[x];
                bool a=original[(height-1-ty)*width+x].a>=128;
                bool b=stock[(sh-1-sy)*sw+sx].a>=128;
                if (a||b) union++;
                if (a&&b) intersection++;
            }
        }
        result.Overlap = union>0 ? (float)intersection/union : 0f;
        if (result.Overlap < .70f)
        { result.Reason = "different silhouette"; return result; }

        // Validate the original local art, never a modified texture's RGB
        // against a stock fingerprint.
        var mm = metal!=0 ? PlayerSpriteMetalMasks.Get(archive,record,frame) : null;
        if (mm!=null && !mm.Matches(stock,sw,sh,0)) mm=null;
        var sm = skin.HasValue ? PlayerSpriteSkinMasks.Get(archive,record,frame) : null;
        if (sm!=null && !sm.Matches(stock,sw,sh,0)) sm=null;
        var fm = portrait!=null && portrait.HalfSpec!=null &&
            (record<10 || (archive==483&&record==11&&frame==0) || (record>=15 && record<25)) ?
            PlayerSpriteFaceMasks.Get(archive,record,frame) : null;
        if (fm!=null && (fm.HalfGeometry==null || !fm.Matches(stock,sw,sh,0))) fm=null;

        var metals = new List<PlayerSpriteMetal.Pixel>();
        var skins = new List<PlayerSpriteSkin.Pixel>();
        if (mm!=null || sm!=null)
        {
            for (int ty=0;ty<height;ty++)
            {
                int sy=mapY[ty];
                for (int x=0;x<width;x++)
                {
                    int sx=mapX[x];
                    int i=(height-1-ty)*width+x;
                    Color32 c=original[i], b=stock[(sh-1-sy)*sw+sx];
                    if (mm!=null && mm.Has(sx,sy) && MetalCompatible(c,b))
                        metals.Add(new PlayerSpriteMetal.Pixel(i,Mathf.Clamp01((Luma(c)-24f)/225f)));
                    if (sm!=null && sm.Has(sx,sy) && c.a>=128)
                    {
                        result.SkinCandidates++;
                        // DREAM female Mage's bright chest/shoulder highlights
                        // were still showing original pale skin. Inside the
                        // existing fingerprinted skin mask only, permit the
                        // slightly cool neutral highlight tones on these two
                        // idle poses. Do not extend into hood/staff/fabric.
                        bool magePale=!centerFrontIdle&&archive==485&&(record==15||record==16)&&
                            sy>=34&&sy<=53&&result.Overlap>=.80f&&Luma(c)>=128f&&
                            Chroma(c)<=50&&c.r+18>=c.g&&c.g+20>=c.b;
                        bool ordinary=centerFrontIdle?SkinCompatible(c,b):DreamSkinCompatible(c,b,result.Overlap);
                        if(magePale&&!ordinary)result.MagePaleAdded++;
                        if(ordinary||magePale)
                            skins.Add(new PlayerSpriteSkin.Pixel(i,Mathf.Clamp01((Luma(c)-17f)/220f)));
                    }
                }
            }
        }
        if (metals.Count>0) PlayerSpriteMetal.Composite(output,metals.ToArray(),metal);
        if (skins.Count>0)
        {
            if(centerFrontIdle)PlayerSpriteSkin.Composite(output,skins.ToArray(),skin,skinStrength);
            else CompositeDreamSkin(output,skins,skin,skinStrength);
        }
        result.Metal=metals.Count; result.Skin=skins.Count;

        if(fm!=null)
            ReplaceFace(new FaceBuffer(original,width,height),new FaceBuffer(output,width,height),stock,width,height,sw,sh,archive,record,fm,portrait,centerFrontIdle,skin,ref result,false,frame);
        result.Reason = result.Count>0 ? "projected" : "no eligible mask pixels";
        return result;
    }
}
