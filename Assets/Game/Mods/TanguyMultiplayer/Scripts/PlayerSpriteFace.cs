using System;
using System.IO;
using UnityEngine;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Utility;
using DaggerfallWorkshop.Utility.AssetInjection;
using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.Entity;
using DaggerfallWorkshop.Game.Utility.ModSupport;

// A portrait is sampled only into pre-reviewed face apertures. Never uses a
// separate world object, changes the sprite mesh, or changes the real player.
internal static class PlayerSpriteFace
{
    internal sealed class Portrait
    {
        internal readonly Color32[] Pixels;
        internal readonly int Width, Height;
        readonly float leftEye,rightEye,eyeY,chinY;
        readonly bool humanBridge;
        // Only calibrated humanoid stock portraits use compact proportions.
        // Leave manually calibrated red-eyed/Argonian faces and the
        // silhouette-only replacement-texture fallback on their old mapping.
        readonly int compactMode;
        internal readonly int HalfIndex;
        internal readonly PlayerSpriteHalfFace.PortraitSpec HalfSpec;
        internal bool UsesExpandedAperture { get { return compactMode!=0; } }
        internal Portrait(Color32[] pixels,int width,int height,float left,float right,float eye,float chin,bool human=false,int compact=0,int stockIndex=-1)
        {
            Pixels=pixels; Width=width; Height=height;
            leftEye=left; rightEye=right; eyeY=eye; chinY=chin; humanBridge=human; compactMode=compact;
            HalfSpec=PlayerSpriteHalfFace.GetPortrait(stockIndex,pixels,width,height);
            HalfIndex=HalfSpec!=null ? stockIndex : -1;
        }
        internal Color32 Sample(Pixel pixel,out float visibility)
        {
            // U=0/1 corresponds to the left/right eye centers.
            // V=0/1 corresponds to the eye line/chin, not the entire head.
            float u=pixel.U, v=pixel.V;
            visibility=pixel.Opacity;
            float bridgeOffset=(humanBridge || pixel.ForceBridge) ? pixel.Bridge : 0f;
            // Do not stretch independently to fit the width and height of a
            // narrow slit. Female portraits have wider source eye spacing.
            if(compactMode!=0 && pixel.FullHelmet)
            {
                // In the stock helmet opening the lower rows were originally
                // clipped by ChinY and compact-mode fade. Preserve that space
                // for the mouth and chin without exposing new armor pixels.
                u=pixel.HelmetU;
                v=pixel.HelmetV;
                float ratio=(rightEye-leftEye)/(chinY-eyeY)*pixel.HelmetAspect;
                float weight=Mathf.Clamp01((v-.30f)/.45f);
                float horizontal=Mathf.Lerp(1f,Mathf.Clamp(1f/Mathf.Max(.01f,ratio),.82f,1.25f),weight);
                u=.5f+(u-.5f)*horizontal;
                if(compactMode==2)
                {
                    // Female portraits have a shorter eye-to-chin ratio than
                    // male portraits. Keep the newly exposed mouth, but stop
                    // forcing the full male-length aperture onto the face.
                    // A small vertical center shift avoids reintroducing the
                    // old high mouth; horizontal sampling stays conservative.
                    float femaleScale=Mathf.Clamp(ratio/.96f,1.05f,1.32f);
                    v=(v-.045f)*femaleScale;
                    u=.5f+(u-.5f)*.90f;
                }
                if(v>1.10f) return new Color32(0,0,0,0);
                visibility*=Mathf.Clamp01((1.12f-v)/.14f);
                bridgeOffset*=.55f;
            }
            else if(!pixel.LegacyValid)
                return new Color32(0,0,0,0);
            else if(compactMode!=0 && pixel.View!=2)
            {
                bool female=compactMode==2;
                float ratio=(rightEye-leftEye)/(chinY-eyeY)*pixel.Aspect;
                float vScale, lowerWeight, minRatio, maxRatio;
                if(female)
                {
                    vScale=1.10f+Mathf.Clamp((ratio-1f)*.20f,0f,.18f);
                    lowerWeight=.60f+.40f*Mathf.Clamp01(v/.40f);
                    minRatio=.82f;
                    maxRatio=pixel.View==0 ? 1.07f : 1.18f;
                }
                else
                {
                    // Bearded male faces were generally the better results.
                    // Avoid shrinking already compact beards.
                    vScale=1f+Mathf.Clamp((ratio-1.10f)*.18f,0f,.12f);
                    lowerWeight=.25f+.75f*Mathf.Clamp01(v/.40f);
                    minRatio=.70f;
                    maxRatio=1.27f;
                }
                float sourceScale=vScale/Mathf.Max(.01f,ratio);
                float horizontal=Mathf.Lerp(1f,Mathf.Max(sourceScale*minRatio,
                    Mathf.Min(1f,sourceScale*maxRatio)),lowerWeight);
                // Keep the eye line and manual jaw shifts. Otherwise guide
                // the lower cheek toward the actual exposed lower aperture.
                u=.5f+(u-.5f-Mathf.Clamp01(v)*pixel.JawCorrection)*horizontal;
                v*=vScale;
                if(v>1.10f) return new Color32(0,0,0,0);
                // Fade the last chin pixels into the original skin/shadow.
                visibility*=Mathf.Clamp01((1.08f-v)/.22f);
                if(pixel.Hood)
                    visibility*=Mathf.Clamp01((v+.48f)/.25f);
                bridgeOffset*=.55f;
            }
            int x=Mathf.FloorToInt(leftEye+u*(rightEye-leftEye));
            int topY=Mathf.FloorToInt(eyeY+v*(chinY-eyeY)+bridgeOffset);
            if(x<0 || x>=Width || topY<0 || topY>=Height)
                return new Color32(0,0,0,0);
            return Pixels[(Height-1-topY)*Width+x];
        }
    }

    internal sealed class PreviousPixel
    {
        internal readonly Pixel Value;
        internal PreviousPixel(Pixel value) { Value=value; }
    }

    internal struct Pixel
    {
        internal int Index;
        internal float U,V,Shade,Opacity,Bridge,Aspect,JawCorrection;
        internal int View;
        internal bool Hood;
        internal bool ForceBridge;
        internal bool LegacyValid,FullHelmet;
        internal float HelmetU,HelmetV,HelmetAspect;
        internal PreviousPixel Previous;
        internal bool PreviousOnly;
        internal PlayerSpriteHalfFace.Geometry HalfGeometry;
        internal int HalfX,HalfY;
        internal bool HasLegacy;
        internal float HalfShade;
        internal Pixel(int index,float u,float v,float shade,float opacity=1f,float bridge=0f,bool forceBridge=false,float aspect=1f,float jawCorrection=0f,int view=2,bool hood=false)
        { Index=index; U=u; V=v; Shade=shade; Opacity=opacity; Bridge=bridge; ForceBridge=forceBridge; Aspect=aspect; JawCorrection=jawCorrection; View=view; Hood=hood; Previous=null; PreviousOnly=false; HalfGeometry=null; HalfX=HalfY=0; HasLegacy=false; HalfShade=0f; LegacyValid=true; FullHelmet=false; HelmetU=HelmetV=HelmetAspect=0f; }
    }

    internal static bool IsHood(int archive)
    {
        return archive==475 || archive==476 || archive==483 || archive==484 ||
            archive==485 || archive==486 || archive==489 || archive==490;
    }

    // Only the already-synchronized portrait identity is used. Treat the
    // remote filename as a filename, never a path.
    internal static bool SafeArchive(string archive)
    {
        if (string.IsNullOrEmpty(archive) || archive.Length>64) return false;
        foreach (char c in archive)
            if (!((c>='a'&&c<='z')||(c>='A'&&c<='Z')||(c>='0'&&c<='9')||c=='_'||c=='-'||c=='.'))
                return false;
        if (archive.Contains("..") || archive.StartsWith(".")) return false;
        return archive.EndsWith(".CIF",StringComparison.OrdinalIgnoreCase) ||
            archive.EndsWith(".RCI",StringComparison.OrdinalIgnoreCase);
    }

    internal static bool LocalIdentity(out string archive,out int index)
    {
        archive=null; index=0;
        PlayerEntity entity=GameManager.HasInstance ? GameManager.Instance.PlayerEntity : null;
        if (entity==null || entity.BirthRaceTemplate==null) return false;
        archive=entity.Gender==Genders.Male ? entity.BirthRaceTemplate.PaperDollHeadsMale :
            entity.BirthRaceTemplate.PaperDollHeadsFemale;
        index=Mathf.Clamp(entity.FaceIndex,0,9);
        return SafeArchive(archive);
    }

    internal static Portrait Load(string archive,int index)
    {
        if (!SafeArchive(archive) || index<0 || index>9 || DaggerfallUnity.Instance==null ||
            !DaggerfallUnity.Instance.IsReady) return null;
        try
        {
            // Match normal portrait replacement order. Loose imports are our
            // private textures; bundle assets are owned by the mod manager.
            if (DaggerfallUnity.Settings.AssetInjection)
            {
                string name=TextureReplacement.GetNameCifRci(archive,index,0);
                Texture2D replacement;
                if (TextureReplacement.TryImportTextureFromLooseFiles(
                    Path.Combine(TextureReplacement.CifRciPath,name),false,false,false,out replacement))
                {
                    try { return FromTexture(replacement); }
                    finally { if (replacement!=null) UnityEngine.Object.Destroy(replacement); }
                }
                if (ModManager.Instance && ModManager.Instance.TryGetAsset(name,null,out replacement))
                    return FromTexture(replacement);
            }
            // Read the original CIF bitmap directly. No temporary Unity
            // portrait texture or permanent copy of game assets.
            ImageData image=ImageReader.GetImageData(archive,index,0,true,false);
            if (image.dfBitmap==null || image.width<4 || image.height<4 ||
                (long)image.width*image.height>1024*1024) return null;
            Color32[] pixels=image.dfBitmap.GetColor32(0);
            Portrait calibrated=StockPortrait(archive,index,pixels,image.width,image.height,
                image.offset==null ? 0 : image.offset.X,image.offset==null ? 0 : image.offset.Y);
            return calibrated ?? MakePortrait(pixels,image.width,image.height);
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[PlayerAppearance] Face portrait unavailable: "+ex.Message);
            return null;
        }
    }

    // The projected replacement experiment deliberately uses the same
    // fingerprinted original portrait crop as the reviewed stock placement,
    // even if the viewer also has a portrait replacer installed.
    internal static Portrait LoadStock(string archive,int index)
    {
        if(!SafeArchive(archive)||index<0||index>9||DaggerfallUnity.Instance==null||
            !DaggerfallUnity.Instance.IsReady)return null;
        try
        {
            ImageData image=ImageReader.GetImageData(archive,index,0,true,false);
            if(image.dfBitmap==null||image.width<4||image.height<4||
                (long)image.width*image.height>1024*1024)return null;
            return StockPortrait(archive,index,image.dfBitmap.GetColor32(0),image.width,image.height,
                image.offset==null?0:image.offset.X,image.offset==null?0:image.offset.Y);
        }
        catch(Exception ex)
        {
            Debug.LogWarning("[PlayerAppearance] Imported stock portrait unavailable: "+ex.Message);
            return null;
        }
    }

    static Portrait FromTexture(Texture2D texture)
    {
        if (texture==null || texture.width<4 || texture.height<4 ||
            (long)texture.width*texture.height>4L*1024*1024) return null;
        return MakePortrait(PlayerSpriteDye.ReadPixels(texture),texture.width,texture.height);
    }

    // Geometry derived from the 160 original player portraits, not
    // stored pixel art. Columns: width, height, paperdoll X/Y offsets,
    // left/right eye centers, eye line, and chin in local top-left pixels.
    static readonly float[,] StockLandmarks=new float[,]
    {
        { 20, 27, -10, 17, 5.5000f, 12.5000f, 15.5000f, 26.5000f }, // FACE00I0.CIF 0
        { 30, 29, -16, 17, 11.5000f, 18.5000f, 15.5000f, 26.5000f }, // FACE00I0.CIF 1
        { 20, 29, -11, 18, 6.5000f, 13.5000f, 13.5000f, 25.5000f }, // FACE00I0.CIF 2
        { 29, 30, -15, 17, 10.5000f, 17.5000f, 15.5000f, 26.5000f }, // FACE00I0.CIF 3
        { 29, 29, -16, 17, 11.5000f, 18.5000f, 15.5000f, 26.5000f }, // FACE00I0.CIF 4
        { 25, 32, -13, 17, 8.5000f, 15.5000f, 15.5000f, 26.5000f }, // FACE00I0.CIF 5
        { 22, 29, -11, 17, 6.5000f, 13.5000f, 14.5000f, 26.5000f }, // FACE00I0.CIF 6
        { 23, 29, -11, 18, 6.5000f, 13.5000f, 14.5000f, 25.5000f }, // FACE00I0.CIF 7
        { 24, 33, -15, 17, 10.5000f, 17.5000f, 15.5000f, 26.5000f }, // FACE00I0.CIF 8
        { 29, 32, -14, 17, 9.5000f, 16.5000f, 14.5000f, 26.5000f }, // FACE00I0.CIF 9
        { 19, 26, -10, 19, 5.5000f, 12.5000f, 13.5000f, 24.5000f }, // FACE01I0.CIF 0
        { 20, 27, -11, 18, 6.5000f, 13.5000f, 13.5000f, 25.5000f }, // FACE01I0.CIF 1
        { 28, 30, -15, 17, 10.5000f, 17.5000f, 15.5000f, 26.5000f }, // FACE01I0.CIF 2
        { 29, 28, -14, 18, 9.5000f, 16.5000f, 13.5000f, 25.5000f }, // FACE01I0.CIF 3
        { 30, 29, -15, 16, 10.5000f, 17.5000f, 16.5000f, 27.5000f }, // FACE01I0.CIF 4
        { 31, 27, -16, 19, 11.5000f, 18.5000f, 13.5000f, 24.5000f }, // FACE01I0.CIF 5
        { 24, 27, -12, 19, 7.5000f, 14.5000f, 13.5000f, 24.5000f }, // FACE01I0.CIF 6
        { 33, 27, -18, 17, 13.5000f, 20.5000f, 15.5000f, 26.5000f }, // FACE01I0.CIF 7
        { 30, 27, -16, 20, 11.5000f, 18.5000f, 12.5000f, 23.5000f }, // FACE01I0.CIF 8
        { 31, 25, -16, 20, 11.5000f, 18.5000f, 12.5000f, 23.5000f }, // FACE01I0.CIF 9
        { 24, 28, -12, 18, 7.5000f, 14.5000f, 13.5000f, 25.5000f }, // FACE02I0.CIF 0
        { 31, 31, -17, 17, 12.5000f, 19.5000f, 15.5000f, 26.5000f }, // FACE02I0.CIF 1
        { 22, 25, -12, 22, 7.5000f, 14.5000f, 9.5000f, 21.5000f }, // FACE02I0.CIF 2
        { 25, 29, -12, 18, 7.5000f, 14.5000f, 14.5000f, 25.5000f }, // FACE02I0.CIF 3
        { 31, 39, -15, 17, 10.5000f, 17.5000f, 15.5000f, 26.5000f }, // FACE02I0.CIF 4
        { 27, 28, -13, 18, 8.5000f, 15.5000f, 14.5000f, 25.5000f }, // FACE02I0.CIF 5
        { 31, 27, -17, 19, 12.5000f, 19.5000f, 12.5000f, 24.5000f }, // FACE02I0.CIF 6
        { 29, 27, -15, 20, 10.5000f, 17.5000f, 12.5000f, 23.5000f }, // FACE02I0.CIF 7
        { 25, 35, -12, 19, 7.5000f, 14.5000f, 13.5000f, 24.5000f }, // FACE02I0.CIF 8
        { 31, 30, -17, 18, 12.5000f, 19.5000f, 14.5000f, 25.5000f }, // FACE02I0.CIF 9
        { 31, 27, -17, 19, 12.5000f, 19.5000f, 13.5000f, 24.5000f }, // FACE03I0.CIF 0
        { 25, 36, -14, 18, 8.5000f, 15.5000f, 15.5000f, 25.5000f }, // FACE03I0.CIF 1
        { 26, 28, -14, 19, 9.5000f, 15.5000f, 14.5000f, 24.5000f }, // FACE03I0.CIF 2
        { 27, 29, -15, 19, 10.5000f, 16.5000f, 13.5000f, 24.5000f }, // FACE03I0.CIF 3
        { 32, 32, -17, 16, 12.5000f, 18.5000f, 17.5000f, 27.5000f }, // FACE03I0.CIF 4
        { 29, 32, -17, 18, 11.5000f, 19.5000f, 14.5000f, 25.5000f }, // FACE03I0.CIF 5
        { 31, 31, -17, 17, 12.5000f, 18.5000f, 16.5000f, 26.5000f }, // FACE03I0.CIF 6
        { 26, 30, -14, 18, 9.5000f, 15.5000f, 15.5000f, 25.5000f }, // FACE03I0.CIF 7
        { 26, 31, -14, 17, 8.5000f, 16.5000f, 15.5000f, 26.5000f }, // FACE03I0.CIF 8
        { 28, 28, -16, 18, 10.5000f, 17.5000f, 14.5000f, 25.5000f }, // FACE03I0.CIF 9
        { 25, 31, -14, 19, 9.5000f, 16.5000f, 13.5000f, 24.5000f }, // FACE04I0.CIF 0
        { 28, 30, -16, 17, 11.5000f, 18.5000f, 15.5000f, 26.5000f }, // FACE04I0.CIF 1
        { 21, 30, -12, 18, 7.5000f, 14.5000f, 14.5000f, 25.5000f }, // FACE04I0.CIF 2
        { 25, 33, -13, 20, 8.5000f, 15.5000f, 12.5000f, 23.5000f }, // FACE04I0.CIF 3
        { 36, 30, -19, 17, 14.5000f, 21.5000f, 15.5000f, 26.5000f }, // FACE04I0.CIF 4
        { 27, 29, -15, 18, 10.5000f, 17.5000f, 14.5000f, 25.5000f }, // FACE04I0.CIF 5
        { 25, 35, -15, 20, 10.5000f, 17.5000f, 12.5000f, 23.5000f }, // FACE04I0.CIF 6
        { 24, 28, -13, 20, 8.5000f, 15.5000f, 12.5000f, 23.5000f }, // FACE04I0.CIF 7
        { 23, 30, -13, 18, 8.5000f, 15.5000f, 14.5000f, 25.5000f }, // FACE04I0.CIF 8
        { 30, 29, -16, 17, 11.5000f, 18.5000f, 15.5000f, 26.5000f }, // FACE04I0.CIF 9
        { 34, 30, -19, 17, 14.5000f, 21.5000f, 15.5000f, 26.5000f }, // FACE05I0.CIF 0
        { 30, 36, -17, 15, 12.5000f, 19.5000f, 17.5000f, 28.5000f }, // FACE05I0.CIF 1
        { 26, 30, -14, 18, 9.5000f, 16.5000f, 14.5000f, 25.5000f }, // FACE05I0.CIF 2
        { 34, 30, -19, 17, 14.5000f, 21.5000f, 15.5000f, 26.5000f }, // FACE05I0.CIF 3
        { 33, 37, -19, 17, 14.5000f, 21.5000f, 15.5000f, 26.5000f }, // FACE05I0.CIF 4
        { 25, 38, -14, 14, 9.5000f, 16.5000f, 18.5000f, 29.5000f }, // FACE05I0.CIF 5
        { 29, 29, -16, 17, 11.5000f, 18.5000f, 15.5000f, 26.5000f }, // FACE05I0.CIF 6
        { 25, 29, -14, 18, 9.5000f, 16.5000f, 14.5000f, 25.5000f }, // FACE05I0.CIF 7
        { 24, 37, -12, 19, 7.5000f, 14.5000f, 13.5000f, 24.5000f }, // FACE05I0.CIF 8
        { 26, 35, -15, 18, 10.5000f, 17.5000f, 14.5000f, 25.5000f }, // FACE05I0.CIF 9
        { 19, 27, -11, 19, 6.5000f, 13.5000f, 13.5000f, 24.5000f }, // FACE06I0.CIF 0
        { 25, 36, -13, 18, 8.5000f, 15.5000f, 14.5000f, 25.5000f }, // FACE06I0.CIF 1
        { 28, 28, -15, 19, 10.5000f, 17.5000f, 13.5000f, 24.5000f }, // FACE06I0.CIF 2
        { 19, 28, -11, 20, 6.5000f, 13.5000f, 12.5000f, 23.5000f }, // FACE06I0.CIF 3
        { 29, 29, -15, 18, 10.5000f, 17.5000f, 14.5000f, 25.5000f }, // FACE06I0.CIF 4
        { 25, 35, -15, 19, 10.5000f, 17.5000f, 14.5000f, 24.5000f }, // FACE06I0.CIF 5
        { 30, 29, -17, 18, 12.5000f, 19.5000f, 14.5000f, 25.5000f }, // FACE06I0.CIF 6
        { 21, 28, -12, 20, 7.5000f, 14.5000f, 12.5000f, 23.5000f }, // FACE06I0.CIF 7
        { 23, 37, -11, 19, 6.5000f, 13.5000f, 13.5000f, 24.5000f }, // FACE06I0.CIF 8
        { 23, 29, -13, 18, 8.5000f, 15.5000f, 14.5000f, 25.5000f }, // FACE06I0.CIF 9
        { 22, 21, -11, 24, 3.5000f, 17.5000f, 7.5000f, 19.5000f }, // FACE07I0.CIF 0
        { 36, 21, -19, 24, 12.5000f, 24.6667f, 7.5000f, 19.5000f }, // FACE07I0.CIF 1
        { 22, 25, -11, 23, 4.5000f, 16.6667f, 8.5000f, 20.5000f }, // FACE07I0.CIF 2
        { 23, 21, -11, 24, 3.5000f, 19.0000f, 7.5000f, 19.5000f }, // FACE07I0.CIF 3
        { 31, 25, -16, 20, 9.5000f, 21.6667f, 11.5000f, 23.5000f }, // FACE07I0.CIF 4
        { 22, 22, -11, 24, 4.3182f, 16.7000f, 6.5000f, 19.5000f }, // FACE07I0.CIF 5
        { 31, 25, -16, 20, 9.5000f, 21.6667f, 12.5000f, 23.5000f }, // FACE07I0.CIF 6
        { 22, 20, -11, 24, 4.5000f, 16.6667f, 8.5000f, 19.5000f }, // FACE07I0.CIF 7
        { 36, 28, -19, 18, 12.5000f, 24.6667f, 14.5000f, 25.5000f }, // FACE07I0.CIF 8
        { 22, 23, -11, 24, 4.5000f, 16.6667f, 8.5000f, 19.5000f }, // FACE07I0.CIF 9
        { 31, 26, -15, 20, 10.5000f, 19.5000f, 13.5000f, 23.5000f }, // FACE10I0.CIF 0
        { 30, 29, -15, 18, 10.5000f, 19.5000f, 15.5000f, 25.5000f }, // FACE10I0.CIF 1
        { 26, 35, -12, 18, 7.5000f, 16.5000f, 15.5000f, 25.5000f }, // FACE10I0.CIF 2
        { 29, 30, -13, 19, 8.5000f, 17.5000f, 14.5000f, 24.5000f }, // FACE10I0.CIF 3
        { 33, 36, -17, 18, 12.5000f, 21.5000f, 15.5000f, 25.5000f }, // FACE10I0.CIF 4
        { 29, 29, -16, 18, 11.5000f, 20.5000f, 15.5000f, 25.5000f }, // FACE10I0.CIF 5
        { 31, 29, -15, 17, 10.5000f, 19.5000f, 16.5000f, 26.5000f }, // FACE10I0.CIF 6
        { 35, 49, -16, 4, 11.5000f, 20.5000f, 29.5000f, 39.5000f }, // FACE10I0.CIF 7
        { 28, 29, -14, 19, 9.5000f, 18.5000f, 14.5000f, 24.5000f }, // FACE10I0.CIF 8
        { 27, 35, -13, 18, 8.5000f, 17.5000f, 15.5000f, 25.5000f }, // FACE10I0.CIF 9
        { 22, 36, -8, 16, 3.5000f, 12.5000f, 17.5000f, 27.5000f }, // FACE11I0.CIF 0
        { 27, 28, -13, 18, 8.5000f, 17.5000f, 15.5000f, 25.5000f }, // FACE11I0.CIF 1
        { 29, 26, -14, 19, 9.5000f, 18.5000f, 14.5000f, 24.5000f }, // FACE11I0.CIF 2
        { 30, 28, -14, 18, 9.5000f, 18.5000f, 15.5000f, 25.5000f }, // FACE11I0.CIF 3
        { 25, 36, -12, 20, 7.5000f, 16.5000f, 13.5000f, 23.5000f }, // FACE11I0.CIF 4
        { 34, 30, -17, 18, 12.5000f, 21.5000f, 15.5000f, 25.5000f }, // FACE11I0.CIF 5
        { 27, 25, -12, 19, 7.5000f, 16.5000f, 14.5000f, 24.5000f }, // FACE11I0.CIF 6
        { 32, 28, -15, 20, 10.5000f, 19.5000f, 13.5000f, 23.5000f }, // FACE11I0.CIF 7
        { 25, 34, -12, 20, 7.5000f, 16.5000f, 13.5000f, 23.5000f }, // FACE11I0.CIF 8
        { 27, 26, -13, 19, 8.5000f, 17.5000f, 14.5000f, 24.5000f }, // FACE11I0.CIF 9
        { 29, 35, -14, 17, 9.5000f, 18.5000f, 16.5000f, 26.5000f }, // FACE12I0.CIF 0
        { 29, 35, -14, 17, 9.5000f, 18.5000f, 16.5000f, 26.5000f }, // FACE12I0.CIF 1
        { 30, 41, -11, 18, 6.5000f, 15.5000f, 15.5000f, 25.5000f }, // FACE12I0.CIF 2
        { 25, 37, -12, 19, 7.5000f, 16.5000f, 14.5000f, 24.5000f }, // FACE12I0.CIF 3
        { 25, 32, -11, 20, 6.5000f, 15.5000f, 13.5000f, 23.5000f }, // FACE12I0.CIF 4
        { 28, 28, -13, 17, 8.5000f, 17.5000f, 16.5000f, 26.5000f }, // FACE12I0.CIF 5
        { 32, 30, -15, 18, 10.5000f, 19.5000f, 15.5000f, 25.5000f }, // FACE12I0.CIF 6
        { 29, 34, -13, 20, 8.5000f, 17.5000f, 13.5000f, 23.5000f }, // FACE12I0.CIF 7
        { 29, 31, -14, 20, 9.5000f, 18.5000f, 13.5000f, 23.5000f }, // FACE12I0.CIF 8
        { 26, 35, -13, 18, 8.5000f, 17.5000f, 15.5000f, 25.5000f }, // FACE12I0.CIF 9
        { 33, 37, -17, 19, 13.5000f, 22.2500f, 14.5000f, 24.5000f }, // FACE13I0.CIF 0
        { 27, 23, -13, 21, 9.5000f, 17.5000f, 12.5000f, 22.5000f }, // FACE13I0.CIF 1
        { 25, 31, -12, 20, 8.5000f, 16.5000f, 13.5000f, 23.5000f }, // FACE13I0.CIF 2
        { 30, 26, -14, 20, 10.5000f, 18.5000f, 13.5000f, 23.5000f }, // FACE13I0.CIF 3
        { 34, 29, -17, 19, 13.5000f, 21.5000f, 14.5000f, 24.5000f }, // FACE13I0.CIF 4
        { 30, 29, -15, 19, 11.5000f, 20.5000f, 14.5000f, 24.5000f }, // FACE13I0.CIF 5
        { 26, 27, -12, 20, 8.5000f, 16.5000f, 13.5000f, 23.5000f }, // FACE13I0.CIF 6
        { 30, 34, -15, 20, 11.5000f, 19.5000f, 13.5000f, 23.5000f }, // FACE13I0.CIF 7
        { 28, 36, -14, 19, 10.5000f, 18.5000f, 14.5000f, 24.5000f }, // FACE13I0.CIF 8
        { 25, 34, -12, 21, 7.5000f, 16.5000f, 12.5000f, 22.5000f }, // FACE13I0.CIF 9
        { 32, 37, -16, 18, 11.5000f, 20.5000f, 14.5000f, 25.5000f }, // FACE14I0.CIF 0
        { 33, 37, -17, 19, 12.5000f, 21.5000f, 13.5000f, 24.5000f }, // FACE14I0.CIF 1
        { 29, 36, -15, 19, 10.5000f, 19.5000f, 14.5000f, 24.5000f }, // FACE14I0.CIF 2
        { 26, 35, -12, 20, 7.5000f, 16.5000f, 12.5000f, 23.5000f }, // FACE14I0.CIF 3
        { 27, 35, -13, 18, 8.5000f, 17.5000f, 14.5000f, 25.5000f }, // FACE14I0.CIF 4
        { 31, 29, -16, 18, 11.5000f, 20.5000f, 14.5000f, 25.5000f }, // FACE14I0.CIF 5
        { 30, 37, -14, 17, 9.5000f, 18.5000f, 15.5000f, 26.5000f }, // FACE14I0.CIF 6
        { 25, 38, -12, 14, 7.5000f, 16.5000f, 18.5000f, 29.5000f }, // FACE14I0.CIF 7
        { 30, 34, -15, 19, 10.5000f, 19.5000f, 13.5000f, 24.5000f }, // FACE14I0.CIF 8
        { 26, 35, -13, 20, 8.5000f, 17.5000f, 12.5000f, 23.5000f }, // FACE14I0.CIF 9
        { 32, 34, -14, 16, 9.5000f, 18.5000f, 17.5000f, 27.5000f }, // FACE15I0.CIF 0
        { 33, 29, -16, 17, 11.5000f, 20.5000f, 16.5000f, 26.5000f }, // FACE15I0.CIF 1
        { 30, 30, -15, 19, 10.5000f, 19.5000f, 14.5000f, 24.5000f }, // FACE15I0.CIF 2
        { 26, 35, -12, 18, 7.5000f, 16.5000f, 15.5000f, 25.5000f }, // FACE15I0.CIF 3
        { 32, 31, -17, 17, 12.5000f, 21.5000f, 16.5000f, 26.5000f }, // FACE15I0.CIF 4
        { 29, 27, -14, 17, 9.5000f, 18.5000f, 16.5000f, 26.5000f }, // FACE15I0.CIF 5
        { 27, 32, -13, 18, 8.5000f, 17.5000f, 15.5000f, 25.5000f }, // FACE15I0.CIF 6
        { 30, 28, -15, 18, 10.5000f, 19.5000f, 15.5000f, 25.5000f }, // FACE15I0.CIF 7
        { 32, 30, -15, 19, 10.5000f, 19.5000f, 14.5000f, 24.5000f }, // FACE15I0.CIF 8
        { 25, 36, -11, 20, 6.5000f, 15.5000f, 13.5000f, 23.5000f }, // FACE15I0.CIF 9
        { 26, 35, -12, 21, 7.5000f, 16.5000f, 12.5000f, 22.5000f }, // FACE16I0.CIF 0
        { 34, 32, -17, 19, 12.5000f, 21.5000f, 14.5000f, 24.5000f }, // FACE16I0.CIF 1
        { 29, 31, -15, 20, 10.5000f, 19.5000f, 13.5000f, 23.5000f }, // FACE16I0.CIF 2
        { 29, 28, -12, 18, 7.5000f, 16.5000f, 15.5000f, 25.5000f }, // FACE16I0.CIF 3
        { 33, 29, -15, 21, 10.5000f, 19.5000f, 12.5000f, 22.5000f }, // FACE16I0.CIF 4
        { 24, 26, -12, 19, 7.5000f, 16.5000f, 14.5000f, 24.5000f }, // FACE16I0.CIF 5
        { 29, 30, -14, 20, 9.5000f, 18.5000f, 13.5000f, 23.5000f }, // FACE16I0.CIF 6
        { 25, 34, -12, 21, 7.5000f, 16.5000f, 12.5000f, 22.5000f }, // FACE16I0.CIF 7
        { 29, 34, -14, 19, 9.5000f, 18.5000f, 14.5000f, 24.5000f }, // FACE16I0.CIF 8
        { 30, 27, -13, 18, 8.5000f, 17.5000f, 15.5000f, 25.5000f }, // FACE16I0.CIF 9
        { 31, 22, -15, 21, 9.5000f, 21.6667f, 12.5000f, 21.5000f }, // FACE17I0.CIF 0
        { 37, 24, -19, 21, 13.5000f, 24.6667f, 12.5000f, 21.5000f }, // FACE17I0.CIF 1
        { 37, 28, -18, 20, 12.3182f, 24.7000f, 11.5000f, 22.5000f }, // FACE17I0.CIF 2
        { 31, 24, -15, 23, 9.2778f, 20.8750f, 9.5000f, 19.5000f }, // FACE17I0.CIF 3
        { 26, 29, -13, 18, 6.5000f, 19.5000f, 14.5000f, 24.5000f }, // FACE17I0.CIF 4
        { 37, 28, -18, 19, 12.7000f, 24.4000f, 13.5000f, 23.5000f }, // FACE17I0.CIF 5
        { 36, 29, -19, 16, 13.5000f, 25.6667f, 17.5000f, 26.5000f }, // FACE17I0.CIF 6
        { 31, 24, -15, 20, 9.7000f, 21.4000f, 12.5000f, 22.5000f }, // FACE17I0.CIF 7
        { 22, 20, -10, 25, 4.5000f, 16.6667f, 8.5000f, 17.5000f }, // FACE17I0.CIF 8
        { 37, 22, -18, 23, 13.2778f, 24.8750f, 9.5000f, 19.5000f }, // FACE17I0.CIF 9
    };

    static Portrait StockPortrait(string archive,int index,Color32[] pixels,int w,int h,int xo,int yo)
    {
        if(pixels==null || pixels.Length!=w*h || archive.Length!=12 ||
            !archive.StartsWith("FACE",StringComparison.OrdinalIgnoreCase) ||
            !archive.EndsWith("I0.CIF",StringComparison.OrdinalIgnoreCase))
            return null;
        int n;
        if(!int.TryParse(archive.Substring(4,2),out n) ||
            !((n>=0 && n<=7) || (n>=10 && n<=17))) return null;
        int row=(n>=10 ? n-2 : n)*10+index;
        if(xo>=128 && xo<=255) xo-=256;
        if(w!=(int)StockLandmarks[row,0] || h!=(int)StockLandmarks[row,1] ||
            xo!=(int)StockLandmarks[row,2] || yo!=(int)StockLandmarks[row,3]) return null;
        return new Portrait(pixels,w,h,StockLandmarks[row,4],StockLandmarks[row,5],
            StockLandmarks[row,6],StockLandmarks[row,7],n%10!=3 && n%10!=7,
            (n%10==3 || n%10==7) ? 0 : (n>=10 ? 2 : 1),row);
    }

    static Portrait MakePortrait(Color32[] pixels,int w,int h)
    {
        if(pixels==null || pixels.Length!=w*h) return null;
        int left=w,right=-1,bottom=h,top=-1;
        for(int y=0;y<h;y++)
        for(int x=0;x<w;x++)
        {
            if(pixels[y*w+x].a<128) continue;
            left=Math.Min(left,x); right=Math.Max(right,x);
            bottom=Math.Min(bottom,y); top=Math.Max(top,y);
        }
        int width=right-left+1,height=top-bottom+1;
        if(width<4 || height<4) return null;
        // A replaced portrait can have a different hairstyle or resolution.
        // Estimate its landmarks from its own silhouette, not the stock
        // image dimensions. Retain at most 64x64 pixels for such textures.
        int sw=Mathf.Min(w,64),sh=Mathf.Min(h,64);
        Color32[] sampled=new Color32[sw*sh];
        for(int y=0;y<sh;y++)
        for(int x=0;x<sw;x++)
        {
            int sx=Mathf.Min(w-1,Mathf.FloorToInt((x+.5f)*w/sw));
            int sy=Mathf.Min(h-1,Mathf.FloorToInt((y+.5f)*h/sh));
            sampled[y*sw+x]=pixels[sy*w+sx];
        }
        float xs=(float)sw/w,ys=(float)sh/h;
        float startY=h-1-top;
        return new Portrait(sampled,sw,sh,(left+width*.34f)*xs,
            (left+width*.66f)*xs,(startY+height*.45f)*ys,(startY+height*.91f)*ys);
    }

    internal static Pixel Project(int destination,int sx,int sy,int width,int height,
        int border,int archive,PlayerSpriteFaceMasks.Frame frame,Color32 source)
    {
        // The stock portrait follows the reviewed native-resolution placement.
        // Include legacy pixels only for replacement portraits, which use their
        // earlier compatibility mapping instead of the calibrated stock data.
        if(frame.HalfGeometry!=null)
        {
            int hx=sx-border-frame.X,hy=height-1-sy-border-frame.Y;
            Pixel legacy=frame.LegacyForHalf!=null ?
                Project(destination,sx,sy,width,height,border,archive,frame.LegacyForHalf,source) :
                new Pixel(-1,0,0,0);
            bool hasLegacy=legacy.Index>=0;
            if(!hasLegacy&&!frame.Has(hx,hy))return legacy;
            if(!hasLegacy)legacy=new Pixel(destination,0,0,0);
            legacy.HasLegacy=hasLegacy;
            legacy.HalfGeometry=frame.HalfGeometry;legacy.HalfX=hx;legacy.HalfY=hy;
            float luma=.299f*source.r+.587f*source.g+.114f*source.b;
            // TEST66: the female Thief quarter-view opening was almost
            // indistinguishable from the original black hood. Lift only this
            // fingerprinted aperture's portrait, not the hood or other poses.
            bool thiefQuarter=archive==483&&((frame.Width==47&&frame.Height==81&&frame.X==22&&frame.Y==5&&
                frame.Fingerprint==0xa48a83b1u)||(frame.Width==64&&frame.Height==109&&frame.X==35&&frame.Y==6&&
                frame.Fingerprint==0x03df6352u));
            legacy.HalfShade=thiefQuarter?Mathf.Lerp(.72f,.88f,Mathf.InverseLerp(14,100,luma)):
                IsHood(archive) ? Mathf.Lerp(.48f,.66f,Mathf.InverseLerp(14,100,luma)) :
                Mathf.Lerp(.78f,1f,Mathf.InverseLerp(20,160,luma));
            return legacy;
        }
        Pixel p=ProjectCore(destination,sx,sy,width,height,border,archive,frame,source);
        if(frame.Previous==null) return p;
        Pixel previous=ProjectCore(destination,sx,sy,width,height,border,archive,frame.Previous,source);
        if(p.Index<0)
        {
            previous.PreviousOnly=true;
            return previous;
        }
        p.Previous=new PreviousPixel(previous);
        return p;
    }

    static Pixel ProjectCore(int destination,int sx,int sy,int width,int height,
        int border,int archive,PlayerSpriteFaceMasks.Frame frame,Color32 source)
    {
        int x=sx-border-frame.X;
        int y=height-1-sy-border-frame.Y;
        if(!frame.Has(x,y)) return new Pixel(-1,0,0,0);
        float tx=x+.5f,ty=y+.5f;
        // Only use lower rows already in a fingerprinted face aperture.
        // Narrow profile/occluded openings keep their previous projection.
        int lastRow=frame.H-1;
        while(lastRow>=0 && frame.Rows[lastRow]==0) lastRow--;
        bool fullHelmet=!IsHood(archive) && frame.View!=2 &&
            frame.ChinY-frame.EyeY>=3.8f && lastRow+.5f-frame.ChinY>=.8f;
        float helmetEnd=fullHelmet ? Mathf.Max(frame.ChinY,
            Mathf.Min(frame.ChinY+2.6f,lastRow+.25f)) : frame.ChinY;
        bool legacyValid=ty<=frame.ChinY+.6f;
        if(!legacyValid && (!fullHelmet || ty>helmetEnd+.6f))
            return new Pixel(-1,0,0,0);
        float v=(ty-frame.EyeY)/(frame.ChinY-frame.EyeY);
        tx-=Mathf.Clamp01(v)*frame.JawShift;
        float u=(tx-frame.LeftEye)/(frame.RightEye-frame.LeftEye);
        float bridge=0f;
        bool forceBridge=frame.BridgeShift>0f;
        if(!IsHood(archive) && frame.View!=2)
        {
            float strength=forceBridge ? frame.BridgeShift : 1.8f;
            bridge=Mathf.Clamp01(1f-Mathf.Abs(v)*4f)*
                Mathf.Clamp01(1f-Mathf.Abs(u-.5f)*2f)*strength;
        }
        // Avoid projecting portrait jewellery/hair onto the deep shadow
        // just beneath the top edge of the 475 hood.
        float opacity=frame.HoodFade ? Mathf.Clamp01((v+.35f)/.20f) : 1f;
        // Keep the original shadow, but do not crush the portrait's own
        // eyes and beard into the old human face luminance pattern.
        float luma=(.299f*source.r+.587f*source.g+.114f*source.b);
        float shade=IsHood(archive) ? Mathf.Lerp(.48f,.66f,Mathf.InverseLerp(14,100,luma)) :
            Mathf.Lerp(.78f,1f,Mathf.InverseLerp(20,160,luma));
        float eyeSpan=frame.RightEye-frame.LeftEye;
        float aspect=(frame.ChinY-frame.EyeY)/eyeSpan;
        Pixel p=new Pixel(destination,u,v,shade,opacity,bridge,forceBridge,
            aspect,frame.CompactJawCorrection/eyeSpan,frame.View,IsHood(archive));
        p.LegacyValid=legacyValid;
        if(fullHelmet)
        {
            float hv=(ty-frame.EyeY)/(helmetEnd-frame.EyeY);
            int first=frame.W,last=-1;
            for(int xx=0;xx<frame.W;xx++)
                if(frame.Has(xx,y)) { first=Mathf.Min(first,xx); last=Mathf.Max(last,xx); }
            float mid=(first+last+1)*.5f;
            float weight=Mathf.Clamp01((hv-.30f)/.45f);
            // Keep the eye alignment; follow the exposed lower opening for
            // the mouth instead of assuming a vertical center line.
            float hu=.5f+(x+.5f-(frame.LeftEye+frame.RightEye)*.5f
                -(1f-weight)*Mathf.Clamp01(hv)*frame.JawShift
                -weight*(mid-(frame.LeftEye+frame.RightEye)*.5f))/eyeSpan;
            p.FullHelmet=true;
            p.HelmetU=hu; p.HelmetV=hv;
            p.HelmetAspect=(helmetEnd-frame.EyeY)/eyeSpan;
        }
        return p;
    }

    internal static void Composite(Color32[] pixels,Pixel[] locations,Portrait portrait)
    {
        if(portrait==null || locations==null) return;
        for(int k=0;k<locations.Length;k++)
        {
            Pixel p=locations[k];
            if(p.HalfGeometry!=null && portrait.HalfSpec!=null)
            {
                if(p.Index<0)continue;
                Color32 faceHalf=p.HalfGeometry.Sample(portrait,p.HalfX,p.HalfY);
                if(faceHalf.a<128)continue;
                Color32 baseline=pixels[p.Index];
                // Preserve the quarter-view hood shadow, but reveal the
                // newly fitted native female Mage/Battlemage portrait.
                float halfShade=p.HalfShade;
                if(p.HalfGeometry.NativeFemaleHoodQuarter(portrait.HalfIndex))halfShade+=.14f;
                pixels[p.Index]=new Color32(
                    (byte)Mathf.Clamp(Mathf.RoundToInt(faceHalf.r*halfShade),0,255),
                    (byte)Mathf.Clamp(Mathf.RoundToInt(faceHalf.g*halfShade),0,255),
                    (byte)Mathf.Clamp(Mathf.RoundToInt(faceHalf.b*halfShade),0,255),baseline.a);
                continue;
            }
            if(p.HalfGeometry!=null&&!p.HasLegacy)continue;
            if(portrait.UsesExpandedAperture)
            {
                if(p.PreviousOnly) continue;
            }
            else if(p.Previous!=null) p=p.Previous.Value;
            if(p.Index<0) continue;
            float opacity;
            Color32 face=portrait.Sample(p,out opacity);
            if(face.a<128) continue;
            Color32 old=pixels[p.Index];
            // Retain original shadows and preserve the original alpha exactly.
            // Original steel, fabric, beard outside opening, weapons and effects
            // are never touched; only the baked facial pixels are replaced.
            float amount=opacity*(face.a/255f);
            pixels[p.Index]=new Color32(
                (byte)Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(old.r,face.r*p.Shade,amount)),0,255),
                (byte)Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(old.g,face.g*p.Shade,amount)),0,255),
                (byte)Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(old.b,face.b*p.Shade,amount)),0,255),
                old.a);
        }
    }
}
