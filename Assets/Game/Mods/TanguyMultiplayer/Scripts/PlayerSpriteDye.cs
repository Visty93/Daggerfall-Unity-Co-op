using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using DaggerfallWorkshop;
using DaggerfallConnect;
using DaggerfallConnect.Arena2;
using DaggerfallConnect.Utility;

// Cosmetic palette masks for the sixteen original human mobile archives.
// The two ramps are derived from the supplied original sprite frames, not
// hue buckets: no other RGB values (skin, leather, steel, etc.) are eligible.
// Masks are built for the actual atlas/frame, and reused when its dyes change.
public static class PlayerSpriteDye
{
    static readonly int[] Green = {
        0x263328, 0x223322, 0x1e371e, 0x2d4025, 0x2e4425, 0x334b23,
        0x355722, 0x416225, 0x4c6c2a, 0x547630, 0x5c7f36, 0x65893c,
        0x6d9242, 0x82a24d, 0x9fb765, 0xb9cd7f, 0xd8e3a2
    };
    static readonly int[] Teal = {
        0x2f3b3c, 0x2f3f3f, 0x2d4848, 0x285353, 0x275b5b, 0x2e6767,
        0x367070, 0x3e7c7c, 0x468787, 0x4d8e8e, 0x579a9a, 0x6daaaa,
        0x86bbbb, 0x9ecaca, 0xb6dae3, 0x93b9f4, 0xb0cdff
    };
    // Only the teal shades actually found in each archive (475 through 490).
    static readonly int[] TealMasks = {
        0x1ffff, 0x1ffff, 0x0fff, 0xffff, 0xffff, 0xffff, 0x1ffff, 0xffff,
        0xbfff, 0x9fff, 0x1ffff, 0x1ffff, 0xffff, 0x1ffff, 0x1ffff, 0xffff
    };
    static readonly Dictionary<int, byte> Palette = BuildPalette();
    static Dictionary<int, byte> BuildPalette()
    {
        var result = new Dictionary<int, byte>();
        for (int i = 0; i < Green.Length; i++) result.Add(Green[i], (byte)(i + 1));
        for (int i = 0; i < Teal.Length; i++) result.Add(Teal[i], (byte)(i + 32));
        return result;
    }

    public static bool IsSupportedArchive(int archive) { return archive >= 475 && archive <= 490; }
    public static int ArchiveFor(MobileEnemy enemy, int gender) { return gender == 0 ? enemy.MaleTexture : enemy.FemaleTexture; }

    static int Key(Color32 c) { return (c.r << 16) | (c.g << 8) | c.b; }
    static byte MaskCode(Color32 c, int archive)
    {
        byte code;
        if (!Palette.TryGetValue(Key(c), out code)) return 0;
        if (code >= 32 && (TealMasks[archive - 475] & (1 << (code - 32))) == 0) return 0;
        return code;
    }
    internal static byte StockClothCode(Color32 c,int archive)
    {return IsSupportedArchive(archive)&&c.a>=128?MaskCode(c,archive):(byte)0;}
    internal static bool SupportsDreamBlue(int archive)
    {return archive==475||archive==476||archive==485||archive==486;}
    // Additional blue shades ONLY in original Color2 fabric geometry.
    internal static byte DreamBlueCode(Color32 c,byte stockCode,bool paleHood=false)
    {
        if(stockCode<32||c.a<128)return 0;
        float light=.299f*c.r+.587f*c.g+.114f*c.b;
        bool blue=c.b>=c.g+4&&c.b>=c.r+9&&c.g>=c.r+1;
        // Front-facing DREAM caster hoods have strongly lit, very pale
        // blue-gray texels in the same Color2 fabric. Never infer them off
        // the native Color2 region, or from neutral/warm staff highlights.
        int chroma=Math.Max(c.r,Math.Max(c.g,c.b))-Math.Min(c.r,Math.Min(c.g,c.b));
        bool pale=paleHood&&light>125&&chroma<=75&&c.b>=c.r+3&&c.g>=c.r-7&&c.b>=c.g-6;
        if(!blue&&!pale)return 0;
        return (byte)(32+Mathf.Clamp(Mathf.RoundToInt((light-26f)/177f*16f),0,16));
    }
    static int Group(byte code) { return code >= 32 ? 1 : 0; }

    public sealed class Mask
    {
        internal readonly Texture2D Source;
        internal readonly Color32[] Original;
        internal readonly Color32[] Output;
        internal readonly int[] Indices;
        internal readonly byte[] Codes;
        internal readonly PlayerSpriteFace.Pixel[] FacePixels;
        internal readonly PlayerSpriteSkin.Pixel[] SkinPixels;
        internal readonly PlayerSpriteMetal.Pixel[] MetalPixels;
        internal Mask(Texture2D source, Color32[] original, int[] indices, byte[] codes, PlayerSpriteFace.Pixel[] facePixels,PlayerSpriteSkin.Pixel[] skinPixels,PlayerSpriteMetal.Pixel[] metalPixels)
        {
            Source = source; Original = original; Output = new Color32[original.Length];
            Indices = indices; Codes = codes; FacePixels = facePixels; SkinPixels=skinPixels; MetalPixels=metalPixels;
        }

        public bool HasPixels { get { return Indices.Length != 0 || FacePixels.Length != 0 || SkinPixels.Length != 0 || MetalPixels.Length != 0; } }
        public bool HasGroup(int group)
        {
            for (int i = 0; i < Codes.Length; i++) if (Group(Codes[i]) == group) return true;
            return false;
        }
    }

    // Read the original texture only. DFU normally makes material atlases
    // non-readable, so use a temporary sRGB render target in that case.
    internal static Color32[] ReadPixels(Texture2D source)
    {
        if (source.isReadable) return source.GetPixels32();
        RenderTexture rt = RenderTexture.GetTemporary(source.width, source.height, 0,
            RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
        RenderTexture previous = RenderTexture.active;
        bool srgb = GL.sRGBWrite;
        Texture2D copy = null;
        try
        {
            GL.sRGBWrite = QualitySettings.activeColorSpace == ColorSpace.Linear;
            Graphics.Blit(source, rt);
            RenderTexture.active = rt;
            copy = new Texture2D(source.width, source.height, TextureFormat.RGBA32, false, false);
            copy.ReadPixels(new Rect(0, 0, source.width, source.height), 0, 0, false);
            copy.Apply(false, false);
            return copy.GetPixels32();
        }
        finally
        {
            GL.sRGBWrite = srgb;
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(rt);
            if (copy != null) UnityEngine.Object.Destroy(copy);
        }
    }

    // A standalone preview is an uncompressed original frame. The in-game
    // atlas is different: Unity can resize, interpolate and quantize pixels
    // while packing it, even when it still looks like the same original art.
    // Therefore do NOT classify the atlas by RGB. Project masks from the
    // original ARENA2 frames through the exact UV rectangles used by DFU.
    public static Mask CreateMask(Texture2D source, int archive, int record = -1)
    {
        return CreateNativeFrameMask(source, archive, record, 0, 0);
    }

    // Same exact native mask path as the standalone appearance preview, but
    // all animation frames are supported and a transparent border is allowed.
    internal static Mask CreateNativeFrameMask(Texture2D source, int archive, int record, int frame, int border)
    {
        if (!ValidSource(source, archive)) return null;
        Color32[] pixels = ReadPixels(source);
        return CreateNativeFrameMask(source, pixels, source.width, source.height, archive, record, frame, border);
    }

    // CPU-only native frame masks: no temporary Unity textures are needed
    // while building the normal-sized packed atlas.
    internal static Mask CreateNativeFrameMask(Texture2D source, Color32[] pixels, int width, int height,
        int archive, int record, int frame, int border)
    {
        if (!IsSupportedArchive(archive) || width <= 0 || height <= 0 ||
            (long)width * height > 4L * 1024 * 1024 ||
            pixels == null || pixels.Length != width * height) return null;
        byte[] codes = BuildFrameCodes(pixels, width, height, archive,record,frame,border);
        var facePixels = new List<PlayerSpriteFace.Pixel>();
        var face = PlayerSpriteFaceMasks.Get(archive,record,frame);
        if (face != null && face.Matches(pixels,width,height,border))
        {
            for (int sy=0;sy<height;sy++)
            for (int sx=0;sx<width;sx++)
            {
                int i=sy*width+sx;
                var p=PlayerSpriteFace.Project(i,sx,sy,width,height,border,archive,face,pixels[i]);
                if (p.Index>=0) facePixels.Add(p);
            }
        }
        var skinPixels=new List<PlayerSpriteSkin.Pixel>();
        var skin=PlayerSpriteSkinMasks.Get(archive,record,frame);
        if(skin!=null && skin.Matches(pixels,width,height,border))
        {
            for(int sy=0;sy<height;sy++)
            for(int sx=0;sx<width;sx++)
            {
                int i=sy*width+sx;
                var p=PlayerSpriteSkin.Project(i,sx,sy,width,height,border,skin,pixels[i]);
                if(p.Index>=0)skinPixels.Add(p);
            }
        }
        var metalPixels=new List<PlayerSpriteMetal.Pixel>();
        var metal=PlayerSpriteMetalMasks.Get(archive,record,frame);
        if(metal!=null && metal.Matches(pixels,width,height,border))
        {
            for(int sy=0;sy<height;sy++)
            for(int sx=0;sx<width;sx++)
            {
                int i=sy*width+sx;
                if(codes[i]!=0)continue;
                var p=PlayerSpriteMetal.Project(i,sx,sy,width,height,border,metal,pixels[i]);
                if(p.Index>=0)metalPixels.Add(p);
            }
        }
        return FinishMask(source, pixels, codes, width, height, archive, false, facePixels,skinPixels,metalPixels);
    }

    static bool ValidSource(Texture2D source, int archive)
    {
        return source != null && IsSupportedArchive(archive) && source.width > 0 &&
            source.height > 0 && (long)source.width * source.height <= 4L * 1024 * 1024;
    }

    // DFU DaggerfallMobileUnit.AssignMeshAndMaterial packs the original frames
    // with an internal four-pixel border. MaterialReader/TextureReader then
    // trim precisely four atlas pixels from each returned packed rectangle.
    // Recover the full packed cell, including that border, and map pixel
    // centers into the actual source frame. Works even if PackTextures scaled
    // the cell to fit a 1024 atlas. Original alpha/pixels remain the baseline.
    const int MobileAtlasBorder = 4;
    public static Mask CreateAtlasMask(Texture2D source, int archive, Rect[] rects, RecordIndex[] indices)
    {
        if (!ValidSource(source, archive) || rects == null || indices == null ||
            rects.Length == 0 || indices.Length == 0) return null;

        var textureFile = new TextureFile();
        if (!textureFile.Load(Path.Combine(DaggerfallUnity.Instance.Arena2Path,
            TextureFile.IndexToFileName(archive)), FileUsage.UseMemory, true))
            return null;
        if (indices.Length != textureFile.RecordCount) return null;

        int w = source.width, h = source.height;
        Color32[] atlas = ReadPixels(source);
        if (atlas == null || atlas.Length != w * h) return null;
        byte[] atlasCodes = new byte[atlas.Length];
        var facePixels = new List<PlayerSpriteFace.Pixel>();
        var skinPixels = new List<PlayerSpriteSkin.Pixel>();
        var metalPixels=new List<PlayerSpriteMetal.Pixel>();
        int mappedFrames = 0, skippedFrames = 0;
        for (int record = 0; record < indices.Length; record++)
        {
            RecordIndex entry = indices[record];
            if (entry.frameCount != textureFile.GetFrameCount(record) ||
                entry.startIndex < 0 || entry.startIndex + entry.frameCount > rects.Length)
                return null;
            for (int frame = 0; frame < entry.frameCount; frame++)
            {
                DFSize size;
                Color32[] original = textureFile.GetColor32(record, frame, 0, MobileAtlasBorder, out size);
                if (size == null || original == null || original.Length != size.Width * size.Height ||
                    size.Width != entry.width + 2 * MobileAtlasBorder ||
                    size.Height != entry.height + 2 * MobileAtlasBorder)
                {
                    skippedFrames++;
                    continue;
                }
                byte[] frameCodes = BuildFrameCodes(original,size.Width,size.Height,archive,record,frame,MobileAtlasBorder);
                var face=PlayerSpriteFaceMasks.Get(archive,record,frame);
                if (face!=null && !face.Matches(original,size.Width,size.Height,MobileAtlasBorder))
                    face=null; // game art differs from the reviewed mask
                var skin=PlayerSpriteSkinMasks.Get(archive,record,frame);
                if(skin!=null && !skin.Matches(original,size.Width,size.Height,MobileAtlasBorder))skin=null;
                var metal=PlayerSpriteMetalMasks.Get(archive,record,frame);
                if(metal!=null&&!metal.Matches(original,size.Width,size.Height,MobileAtlasBorder))metal=null;
                if (ProjectFrame(rects[entry.startIndex + frame], w, h, atlas, atlasCodes,
                    original, frameCodes,size.Width,size.Height,archive,face,facePixels,skin,skinPixels,metal,metalPixels))
                    mappedFrames++;
                else
                    skippedFrames++;
            }
        }
        // Never fall back to matching already-packed colors. That produced
        // the scattered green/teal patches in Test 3. Reject an incompatible
        // atlas instead of guessing where its clothing belongs.
        if (mappedFrames == 0 || skippedFrames > Mathf.Max(2, mappedFrames / 10))
        {
            Debug.LogWarning("[PlayerAppearance] Dye atlas layout mismatch, archive " + archive +
                ": mapped " + mappedFrames + ", skipped " + skippedFrames + " frames.");
            return null;
        }
        if (skippedFrames != 0)
            Debug.LogWarning("[PlayerAppearance] Dye atlas " + archive + " left " + skippedFrames +
                " incompatible frame(s) unchanged.");
        return FinishMask(source, atlas, atlasCodes, w, h, archive, true, facePixels,skinPixels,metalPixels);
    }

    static bool ProjectFrame(Rect rect,int atlasWidth,int atlasHeight,Color32[] atlas,byte[] atlasCodes,
        Color32[] original,byte[] frameCodes,int frameWidth,int frameHeight,
        int archive,PlayerSpriteFaceMasks.Frame face,List<PlayerSpriteFace.Pixel> facePixels,PlayerSpriteSkinMasks.Frame skin,List<PlayerSpriteSkin.Pixel> skinPixels,PlayerSpriteMetalMasks.Frame metal,List<PlayerSpriteMetal.Pixel> metalPixels)
    {
        int x0 = Mathf.RoundToInt(rect.xMin * atlasWidth) - MobileAtlasBorder;
        int x1 = Mathf.RoundToInt(rect.xMax * atlasWidth) + MobileAtlasBorder;
        int y0 = Mathf.RoundToInt(rect.yMin * atlasHeight) - MobileAtlasBorder;
        int y1 = Mathf.RoundToInt(rect.yMax * atlasHeight) + MobileAtlasBorder;
        int pw = x1 - x0, ph = y1 - y0;
        if (pw <= 0 || ph <= 0 || x0 < 0 || y0 < 0 || x1 > atlasWidth || y1 > atlasHeight)
            return false;

        // Verify the source silhouette against the packed atlas before
        // applying a mask. Allow antialiasing and resizing at the edges.
        int overlap = 0, union = 0;
        for (int y = 0; y < ph; y++)
        {
            int sy = ((2*y + 1) * frameHeight) / (2*ph);
            for (int x = 0; x < pw; x++)
            {
                int sx = ((2*x + 1) * frameWidth) / (2*pw);
                int dst = (y0 + y) * atlasWidth + x0 + x;
                int src = sy * frameWidth + sx;
                bool a = original[src].a >= 128, b = atlas[dst].a >= 128;
                if (a || b) union++;
                if (a && b) overlap++;
            }
        }
        if (union != 0 && overlap < union * .70f) return false;

        for (int y = 0; y < ph; y++)
        {
            int sy = ((2*y + 1) * frameHeight) / (2*ph);
            for (int x = 0; x < pw; x++)
            {
                int sx = ((2*x + 1) * frameWidth) / (2*pw);
                int dst = (y0 + y) * atlasWidth + x0 + x;
                int src = sy * frameWidth + sx;
                // The exact RGB may no longer exist in the atlas. The
                // original frame's palette code supplies both area and shade.
                if (atlas[dst].a >= 128 && frameCodes[src] != 0)
                    atlasCodes[dst] = frameCodes[src];
                if (face!=null && atlas[dst].a>=128)
                {
                    var p=PlayerSpriteFace.Project(dst,sx,sy,frameWidth,frameHeight,MobileAtlasBorder,archive,face,original[src]);
                    if (p.Index>=0) facePixels.Add(p);
                }
                if(skin!=null && atlas[dst].a>=128)
                {
                    var p=PlayerSpriteSkin.Project(dst,sx,sy,frameWidth,frameHeight,MobileAtlasBorder,skin,original[src]);
                    if(p.Index>=0)skinPixels.Add(p);
                }
                if(metal!=null && atlas[dst].a>=128 && frameCodes[src]==0)
                {
                    var p=PlayerSpriteMetal.Project(dst,sx,sy,frameWidth,frameHeight,MobileAtlasBorder,metal,original[src]);
                    if(p.Index>=0)metalPixels.Add(p);
                }
            }
        }
        return true;
    }

    // Exact palette codes on original unscaled source pixels.
    static byte[] BuildFrameCodes(Color32[] pixels,int w,int h,int archive,int record,int frame,int border)
    {
        byte[] codes = new byte[pixels.Length];
        for (int i = 0; i < codes.Length; i++)
            if (pixels[i].a >= 128) codes[i] = MaskCode(pixels[i], archive);

        bool[] visited = new bool[codes.Length];
        var component = new List<int>();
        for (int start = 0; start < codes.Length; start++)
        {
            if (codes[start] == 0 || visited[start]) continue;
            component.Clear();
            component.Add(start); visited[start] = true;
            for (int k = 0; k < component.Count; k++)
            {
                int i = component[k], x = i % w, y = i / w;
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    if ((dx == 0 && dy == 0) || x + dx < 0 || x + dx >= w || y + dy < 0 || y + dy >= h) continue;
                    int j = i + dx + dy * w;
                    if (codes[j] == 0 || visited[j]) continue;
                    visited[j] = true;
                    component.Add(j);
                }
            }
            if (component.Count < 4)
                for (int j = 0; j < component.Count; j++) codes[component[j]] = 0;
        }

        RefineClothEdges(pixels,codes,w,h);
        PlayerSpriteClothCorrections.Apply(pixels,codes,w,h,border,archive,record,frame);
        PlayerSpriteClothHoodCorrections.Apply(pixels,codes,w,h,border,archive,record,frame);
        return codes;
    }

    // Exact secondary muted swatches in the original palette, usable only
    // next to an already classified matching fabric area. The existing
    // conservative core remains unchanged.
    static readonly Dictionary<int,byte> EdgePalette=new Dictionary<int,byte>
    {
        {0x282f28,2},{0x273c27,4},{0x2b3827,1},{0x344d2d,6},
        {0x3d5935,8},{0x446343,9},{0x4d6e4e,10},{0x527456,10},
        {0x5d825e,12},{0x6b906d,13},{0x7b9c76,14},{0x94b08d,15},
        {0xafc8a8,16},{0xcaddc4,17},
        {0x2c3031,32},{0x2d3030,32},{0x323737,32},{0x344557,34},
        {0x323e49,33},{0x334d66,35},{0x2d527a,36},{0x7ba4e6,43}
    };
    static void RefineClothEdges(Color32[] pixels,byte[] codes,int w,int h)
    {
        var candidates=new byte[codes.Length];
        for(int i=0;i<pixels.Length;i++)
        {
            if(pixels[i].a<128)continue;
            byte code;
            if(Palette.TryGetValue(Key(pixels[i]),out code)||EdgePalette.TryGetValue(Key(pixels[i]),out code))
                candidates[i]=code;
        }
        var previous=new byte[codes.Length];
        for(int pass=0;pass<3;pass++)
        {
            Array.Copy(codes,previous,codes.Length);
            for(int i=0;i<codes.Length;i++)
            {
                byte c=candidates[i];
                if(c==0||previous[i]!=0)continue;
                int x=i%w,y=i/w;
                Color32 source=pixels[i];
                int key=Key(source);
                int reach=(source.r+source.g+source.b>210 &&
                    (Palette.ContainsKey(key)||key==0x7ba4e6)) ? 2 : 1;
                bool nearby=false;
                for(int dy=-reach;dy<=reach&&!nearby;dy++)
                for(int dx=-reach;dx<=reach;dx++)
                {
                    int xx=x+dx,yy=y+dy;
                    if(xx<0||xx>=w||yy<0||yy>=h)continue;
                    byte n=previous[yy*w+xx];
                    if(n!=0&&Group(n)==Group(c)){nearby=true;break;}
                }
                if(nearby)codes[i]=c;
            }
        }
    }

    // Collect sparse pixel positions. In a packed atlas the edge's exact RGB
    // may also have been quantized; extend a mask by one transparent pixel
    // next to a selected opaque pixel, without changing its alpha.
    static Mask FinishMask(Texture2D source, Color32[] pixels, byte[] codes, int w, int h, int archive, bool packed, List<PlayerSpriteFace.Pixel> facePixels,List<PlayerSpriteSkin.Pixel> skinPixels,List<PlayerSpriteMetal.Pixel> metalPixels)
    {
        var positions = new List<int>();
        var values = new List<byte>();
        for (int i = 0; i < codes.Length; i++)
        {
            byte code = codes[i];
            if (code == 0 && pixels[i].a == 0)
            {
                byte edge = packed ? (byte)0 : MaskCode(pixels[i], archive);
                int x = i % w, y = i / w;
                byte neighbor = 0;
                if (x > 0 && codes[i-1] != 0) neighbor = codes[i-1];
                else if (x + 1 < w && codes[i+1] != 0) neighbor = codes[i+1];
                else if (y > 0 && codes[i-w] != 0) neighbor = codes[i-w];
                else if (y + 1 < h && codes[i+w] != 0) neighbor = codes[i+w];
                if (packed) code = neighbor;
                else if (edge != 0 && neighbor != 0 && Group(edge) == Group(neighbor))
                    code = edge;
            }
            if (code != 0) { positions.Add(i); values.Add(code); }
        }
        return new Mask(source, pixels, positions.ToArray(), values.ToArray(), facePixels.ToArray(),skinPixels.ToArray(),metalPixels.ToArray());
    }

    static Color Shade(Color target, float t)
    {
        // Black has dark highlights, white has genuine shadows. Interpolate
        // through a target midtone instead of multiplying the original RGB.
        Color dark = Color.Lerp(new Color(.016f, .016f, .016f), target, .20f);
        Color mid = Color.Lerp(new Color(.055f, .055f, .055f), target, .92f);
        Color light = Color.Lerp(target, Color.white, .23f);
        return t < .58f ? Color.Lerp(dark, mid, t / .58f) :
            Color.Lerp(mid, light, (t - .58f) / .42f);
    }

    // TEST53: imported frames have their own native texture grid, not the
    // stock ARENA2 atlas. Approximate the original two cloth ramps on that
    // grid. No stock coordinates, face/skin/metal masks or third-party assets.
    // The exact stock path above is deliberately unchanged.
    internal static byte ImportedClothCode(Color32 c)
    {
        if (c.a < 128) return 0;
        byte exact;
        if (Palette.TryGetValue(Key(c), out exact))
            return exact;
        // Reject neutral/skin/leather pixels before the palette distance test.
        bool green = c.g >= c.r + 5 && c.g >= c.b + 5;
        bool teal = c.g >= c.r + 4 && c.b >= c.r + 4;
        if (!green && !teal) return 0;

        int best = 36 * 36 + 1;
        byte code = 0;
        for (int group = 0; group < 2; group++)
        {
            if (group == 0 ? !green : !teal) continue;
            int[] ramp = group == 0 ? Green : Teal;
            for (int j = 0; j < ramp.Length; j++)
            {
                int rgb = ramp[j];
                int dr = c.r - ((rgb >> 16) & 255);
                int dg = c.g - ((rgb >> 8) & 255);
                int db = c.b - (rgb & 255);
                int distance = dr * dr + dg * dg + db * db;
                if (distance < best)
                {
                    best = distance;
                    code = (byte)(j + (group == 0 ? 1 : 32));
                }
            }
        }
        return code;
    }

    // CPU-only, resolution independent. Preserve source alpha and interpolate
    // from the actual replacement RGB (not a quantized vanilla swatch).
    internal static int RecolorImportedCloth(Color32[] pixels, int width, int height, ulong visual, out int greenCount, out int tealCount,
        int archive=-1,bool ve=false,PlayerSpriteImportedMasks.PreparedFrame stock=null)
    {
        greenCount = tealCount = 0;
        if (pixels == null || width <= 0 || height <= 0 || (long)width * height != pixels.LongLength ||
            !PlayerVisualOptions.HasAnyDye(visual)) return 0;
        bool[] enabled = { PlayerVisualOptions.VisualDyeEnabled(visual, 0), PlayerVisualOptions.VisualDyeEnabled(visual, 1) };
        float[] strengths = { PlayerVisualOptions.VisualDyeStrength(visual, 0), PlayerVisualOptions.VisualDyeStrength(visual, 1) };
        var shades = new Color[64];
        for (int group = 0; group < 2; group++)
        {
            if (!enabled[group]) continue;
            Color target = PlayerVisualOptions.VisualDyeColor(visual, group);
            int length = group == 0 ? Green.Length : Teal.Length;
            int offset = group == 0 ? 1 : 32;
            for (int j = 0; j < length; j++)
                shades[offset + j] = Shade(target, j / (float)(length - 1));
        }

        // Many replacement pixels share RGB values (including compressed
        // textures); avoid repeating the distance calculation for each pixel.
        var cache = new Dictionary<int, byte>();
        var codes = new byte[pixels.Length];
        bool blueGeometry=!ve&&SupportsDreamBlue(archive)&&enabled[1]&&PlayerSpriteImportedMasks.FitsStock(stock,width,height);
        for (int i = 0; i < pixels.Length; i++)
        {
            Color32 original = pixels[i];
            if (original.a < 128) continue;
            int key = Key(original);
            byte code;
            if (!cache.TryGetValue(key, out code))
            {
                code = ImportedClothCode(original);
                if (cache.Count < 65536) cache.Add(key, code);
            }
            if(blueGeometry)
            {
                int sx=(int)(((i%width)+.5f)*stock.Width/width);
                int sy=(int)(((i/width)+.5f)*stock.Height/height);
                var b=stock.Pixels[sy*stock.Width+sx];
                byte blue=DreamBlueCode(original,StockClothCode(b,archive),
                    stock.EffectiveRecord==15&&(archive==476||archive==485||archive==486));
                if(blue!=0)code=blue;
            }
            if (code != 0 && enabled[Group(code)]) codes[i] = code;
        }
        // Reject isolated palette hits rather than scattering color on armor,
        // belts or weapons. No stock coordinates are involved.
        for (int i = 0; i < codes.Length; i++)
        {
            byte code = codes[i];
            if (code == 0) continue;
            int group = Group(code), x = i % width, y = i / width;
            int neighbors = 0;
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if ((dx == 0 && dy == 0) || x + dx < 0 || x + dx >= width ||
                    y + dy < 0 || y + dy >= height) continue;
                byte neighbor = codes[(y + dy) * width + x + dx];
                if (neighbor != 0 && Group(neighbor) == group) neighbors++;
            }
            if (neighbors < 2) continue;
            Color32 original = pixels[i];
            Color32 result = Color.Lerp(original, shades[code], strengths[group]);
            result.a = original.a;
            pixels[i] = result;
            if (group == 0) greenCount++;
            else tealCount++;
        }
        return greenCount + tealCount;
    }

    public static Texture2D Apply(Mask mask, Texture2D destination, ulong visual)
    {
        return Apply(mask,destination,visual,null);
    }

    internal static Texture2D Apply(Mask mask, Texture2D destination, ulong visual, PlayerSpriteFace.Portrait portrait,Color32? skinTone = null,uint metalVisual=0u,float skinStrength=1f)
    {
        if (mask == null || mask.Source == null ||
            !CompositePixels(mask, visual, portrait, skinTone, metalVisual, skinStrength)) return null;
        var source = mask.Source;
        bool mips = source.mipmapCount > 1;
        if (destination == null)
        {
            destination = new Texture2D(source.width, source.height, TextureFormat.RGBA32, mips, false);
            destination.name = source.name + " (Co-op sprite appearance)";
            destination.filterMode = source.filterMode;
            destination.wrapMode = source.wrapMode;
            destination.anisoLevel = source.anisoLevel;
            destination.mipMapBias = source.mipMapBias;
        }
        destination.SetPixels32(mask.Output);
        destination.Apply(mips, false);
        return destination;
    }

    // Identical color math for standalone previews and pre-packed frames.
    // Output is reset on every call, so slider changes never compound.
    internal static bool CompositePixels(Mask mask, ulong visual, PlayerSpriteFace.Portrait portrait,
        Color32? skinTone, uint metalVisual, float skinStrength)
    {
        if (mask == null || !mask.HasPixels || (!PlayerVisualOptions.HasAnyDye(visual) &&
            (portrait==null || mask.FacePixels.Length==0) &&
            (!skinTone.HasValue || mask.SkinPixels.Length==0) &&
            (PlayerVisualOptions.ValidateMetalVisual(metalVisual)==0 || mask.MetalPixels.Length==0))) return false;
        Array.Copy(mask.Original, mask.Output, mask.Original.Length);
        // Precompute 34 shade replacements; preserve original alpha separately.
        var replacements = new Color32[64];
        var enabled = new bool[2];
        for (int group = 0; group < 2; group++)
        {
            enabled[group] = PlayerVisualOptions.VisualDyeEnabled(visual, group);
            if (!enabled[group]) continue;
            Color target = PlayerVisualOptions.VisualDyeColor(visual, group);
            int[] ramp = group == 0 ? Green : Teal;
            int offset = group == 0 ? 1 : 32;
            float strength = PlayerVisualOptions.VisualDyeStrength(visual, group);
            for (int j = 0; j < ramp.Length; j++)
            {
                int rgb = ramp[j];
                Color original = new Color32((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, 255);
                replacements[offset + j] = Color.Lerp(original, Shade(target, j / (float)(ramp.Length - 1)), strength);
            }
        }
        for (int k = 0; k < mask.Indices.Length; k++)
        {
            int i = mask.Indices[k];
            byte code = mask.Codes[k];
            if (!enabled[Group(code)]) continue;
            Color32 c = replacements[code];
            c.a = mask.Original[i].a;
            mask.Output[i] = c;
        }
        // Apply after clothing colors on the original native texel grid.
        PlayerSpriteMetal.Composite(mask.Output,mask.MetalPixels,metalVisual);
        PlayerSpriteSkin.Composite(mask.Output,mask.SkinPixels,skinTone,skinStrength);
        PlayerSpriteFace.Composite(mask.Output,mask.FacePixels,portrait);
        return true;
    }
}


// Fixed source-pixel corrections to the two isolated hood flecks and the
// female Mage's baked white front highlight. Each pixel verifies original
// unpadded frame dimensions, alpha, and RGB before being assigned a fabric
// shade. No original non-hood, staff or weapon artwork is replaced.
internal static class PlayerSpriteClothCorrections
{
    sealed class FramePatch
    {
        internal readonly int Width,Height;
        internal readonly byte[] Pixels;
        internal FramePatch(int w,int h,string encoded)
        {Width=w;Height=h;Pixels=Convert.FromBase64String(encoded);}
    }
    internal static void Apply(Color32[] source,byte[] codes,int width,int height,int border,
        int archive,int record,int frame)
    {
        if(record<0||frame<0||frame>9)return;
        FramePatch patch;
        if(!Patches.TryGetValue(archive*1000+record*10+frame,out patch))return;
        if(width!=patch.Width+2*border||height!=patch.Height+2*border)return;
        for(int i=0;i<patch.Pixels.Length;i+=6)
        {
            int x=patch.Pixels[i]+border;
            int y=height-1-border-patch.Pixels[i+1];
            int pos=y*width+x;
            Color32 c=source[pos];
            if(codes[pos]==0&&c.a>=128&&c.r==patch.Pixels[i+3]&&c.g==patch.Pixels[i+4]&&c.b==patch.Pixels[i+5])
                codes[pos]=patch.Pixels[i+2];
        }
    }
    static readonly Dictionary<int,FramePatch> Patches=new Dictionary<int,FramePatch>
    {
        { 475110, new FramePatch(76,136,"SC0MrX9O") }, // 475 11-0
        { 475150, new FramePatch(53,110,"GQYMrX9O") }, // 475 15-0
        { 485000, new FramePatch(60,130,"HhQqhISEHBUrk5OTHRUu/v/HHhUu/v/HHxUu3NzcGxYwxcXFHBYu/v/HHRYu/v/HHhYu/v/HHxYu/v/HGhcu3NzcGxcu/v/HHBcu/v/HHRcu/v/HHhcu/v/HHxcu/v/HGRgu3NzcGhgu/v/HGxgu/v/HHBgu/v/HHRgu/v/HHhgu/v/HHxgu/v/HIBgu3NzcGBku3NzcGRku/v/HGhku/v/HGxku/v/HHBku/v/HHRku/v/HHhku/v/HHxku3NzcFxosrq6uGBou/v/HGRou/v/HGhou/v/HGxou/v/HHBou/v/HHRou/v/HHhou3NzcFxsu/v/HGBsu/v/HGRsu/v/HGhsu/v/HGxsu/v/HHBsu3NzcHRsqhISEFhwrk5OTFxwu/v/HGBwu/v/HGRwu/v/HGhwu/v/HGxwu/v/HHBwsrq6uFh0u3NzcFx0u3NzcGB0u/v/HGR0u/v/HGh0u/v/HGx0u3NzcFh4uttrjFx4u3NzcGB4u/v/HGR4u/v/HGh4u/v/HGx4wxcXFFh8uttrjFx8u/v/HGB8u/v/HGR8u/v/HGh8u3NzcGx8nbm5uFiAuttrjFyAu/v/HGCAu/v/HGSAu3NzcGiAu3NzcFiEu3NzcFyEu/v/HGCEu/v/HGSEu3NzcFSIqhISEFiIu/v/HFyIu/v/HGCIu3NzcGSIu3NzcFSMu3NzcFiMu/v/HFyMu/v/HGCMu3NzcFCQu3NzcFSQu/v/HFiQu/v/HFyQu3NzcEyUod3d3FCUu/v/HFSUu3NzcEyYu3Nzc") }, // 485 0-0
        { 485001, new FramePatch(60,130,"HREu3NzcGxIqhISEHBIu3NzcHRIu/v/HGhMrk5OTGxMu/v/HHBMu/v/HHRMu/v/HGhQu/v/HGxQu/v/HHBQu/v/HHRQu/v/HGRUu3NzcGhUu/v/HGxUu/v/HHBUu3NzcGRYu3NzcGhYu/v/HGxYu3NzcGBcu3NzcGRcu/v/HGhcu3NzcGBgu3NzcGRgu3NzcGBku3NzcGRksoqKiFxou3NzcGBou3NzcFxsu3NzcGBsu3NzcFhwuttrjFxwu3NzcGBwtubm5Fh0u3NzcFx0u3NzcGB0qhISEFR4uttrjFh4u3NzcFx4u3NzcFR8u3NzcFh8u3NzcFx8uttrjFCAu3NzcFSAu3NzcFiAu3NzcFyAnbm5uFCEu3NzcFSEu3NzcFiEtubm5EiInbm5uEyIu3NzcFCIu3NzcFSIu3NzcEyMu3NzcFCMu3NzcFSMgLzs8EyQu3NzcHyQnbm5uESYnbm5u") }, // 485 0-1
        { 485002, new FramePatch(60,130,"HBUu3NzcHxUqhISEGxYu3NzcHBYu/v/HGhcu3NzcGxcu/v/HHBcu3NzcGRgu3NzcGhgu/v/HGxgu/v/HHBgu3NzcGRku/v/HGhktubm5GBou3NzcGRou3NzcGBstubm5FxwwxcXFFx0soqKiFh4wxcXFFx4nbm5uFh8u/v/HFSAsrq6uFiAu3NzcFSEu3NzcFiEwxcXFFCIsrq6uFSIu/v/HFiIrk5OTFCMu/v/HFSMu/v/HEyQwxcXFFCQu/v/HFSQtubm5EyUu/v/HEiYu3Nzc") }, // 485 0-2
        { 485003, new FramePatch(60,130,"HREu3NzcHhEtubm5GxIqhISEHBIu/v/HHRIu/v/HGhMsoqKiGxMu/v/HHBMu/v/HHRMu/v/HGRQrk5OTGhQu/v/HGxQu/v/HHBQu/v/HHRQu/v/HGRUu/v/HGhUu/v/HGxUu/v/HHBUu3NzcGBYu3NzcGRYu/v/HGhYu/v/HGxYu3NzcFxcqhISEGBcu/v/HGRcu/v/HGhcwxcXFFxguttrjGBgu3NzcGRgu3NzcFxku3NzcGBku/v/HGRkrk5OTFxou3NzcGBou3NzcFxsu/v/HFhwwxcXFFxwu3NzcFh0u3NzcFR4u3Nzc") }, // 485 0-3
        { 485050, new FramePatch(135,136,"QRosoqKiQRsu3NzcQiMod3d3RiQnbm5uRSkqhISE") }, // 485 5-0
        { 485051, new FramePatch(135,136,"RCsu3NzcRSsu/v/H") }, // 485 5-1
        { 485053, new FramePatch(135,136,"QhssoqKiRyInbm5u") }, // 485 5-3
        { 485054, new FramePatch(135,136,"SCsnbm5u") }, // 485 5-4
        { 485055, new FramePatch(135,136,"PxoqhISEPhsu3NzcPR0u3NzcPB4u3NzcPiEod3d3PyInbm5uQCkqhISEQSksrq6uQiku3NzcPyou/v/HQCou/v/HQSou/v/HQiou/v/HQyou/v/H") }, // 485 5-5
        { 485150, new FramePatch(48,125,"GBAspaWuGRAu/v/HGhAu/v/HGxAu3NzcFxEu3NzcGBEu/v/HGREu/v/HGhEu/v/HGxEu/v/HHBEu3NzcFhIu/v/HFxIu/v/HGBIu/v/HGRIu/v/HGhIu/v/HGxIu/v/HHBIu/v/HHRIuttrjFBMqhISEFRMu/v/HFhMu/v/HFxMu/v/HGBMu/v/HGRMu/v/HGhMu/v/HGxMu/v/HHBMu/v/HHRMu3NzcHhMtnsrKFBQu3NzcFRQu/v/HFhQu/v/HFxQu/v/HGBQu/v/HGRQu/v/HGhQu/v/HGxQu/v/HHBQu/v/HHRQu3NzcHxQlLmdnExUu3NzcFBUu3NzcFRUu3NzcFhUu/v/HFxUu/v/HGBUu/v/HGRUu/v/HGhUu/v/HGxUu/v/HHBUu3NzcExYu3NzcFBYu3NzcFRYu3NzcFhYu/v/HFxYu/v/HGBYu/v/HGRYu/v/HGhYu/v/HGxYsoqKiFBcu3NzcFRcu3NzcFhcu/v/HFxcu/v/HGBcu/v/HGRcu/v/HGhcrk5OTFRgu/v/HFhgu/v/HFxgu/v/HGBgu/v/HGRgu3NzcFBku3NzcFRku/v/HFhku/v/HFxku/v/HGBku/v/HGRksoqKiFBou/v/HFRou/v/HFhou/v/HFxou/v/HGBou/v/HExsu3NzcFBsu/v/HFRsu/v/HFhsu/v/HFxsu3NzcGBsu3NzcEhwu3NzcExwu/v/HFBwu/v/HFRwu/v/HFhwu3NzcFxwu3NzcGBwrk5OTEh0u3NzcEx0u/v/HFB0u/v/HFR0u3NzcFh0u3NzcFx0u3NzcER4u3NzcEh4u3NzcEx4u3NzcFB4u3NzcFR4u3NzcFh4u3NzcFx4spaWuER8u3NzcEh8u3NzcEx8u3NzcFB8u3NzcFR8u3NzcFh8u3NzcECAsrq6uESAu3NzcEiAu3NzcEyAu3NzcFCAu3NzcFSAu3NzcESEu3NzcEiEu3NzcEyEu3NzcFCEu3NzcEiIu3NzcEyIu3NzcDyMqhISE") }, // 485 15-0
        { 485200, new FramePatch(135,144,"NSQu3NzcNiQu/v/HNyQu/v/HOCQu/v/HOSQtubm5NCUu/v/HNSUu/v/HNiUu/v/HNyUu/v/HOCUu/v/HOSUu/v/HOiUu/v/HOyUrk5OTMyYu3NzcNCYu/v/HNSYu/v/HNiYu/v/HNyYu/v/HOCYu/v/HOSYu/v/HOiYu/v/HOyYu/v/HPCYu3NzcMycu/v/HNCcu/v/HNScu/v/HNicu/v/HNycu/v/HOCcu/v/HOScu/v/HOicu/v/HOycu/v/HPCcu/v/HPScu/v/HPicu/v/HPycnbm5uMigu3NzcMygu3NzcNCgu3NzcNSgu3NzcNigu/v/HNygu/v/HOCgu/v/HOSgu/v/HOigu/v/HOygu/v/HPCgu/v/HPSgu/v/HPigu3NzcMSkqhISEMiku3NzcNiku3NzcNyku3NzcOCku/v/HOSku/v/HOiku/v/HOyku/v/HPCku/v/HPSku/v/HNyou3NzcOCou3NzcOSou3NzcOiou3NzcOyou3NzcPCou3NzcPSosoqKi") }, // 485 20-0
        { 485201, new FramePatch(135,144,"PCMsoqKiPSMu/v/HPiMu/v/HPyMu3NzcOyQu3NzcPCQu/v/HPSQu/v/HPiQu/v/HPyQu/v/HQCQu3NzcOiUu3NzcOyUu/v/HPCUu/v/HPSUu3NzcPiUu3NzcPyUu3NzcQCUu3NzcQSUu3NzcOSYu3NzcOiYu3NzcOyYu3NzcPCYu3NzcPSYu3NzcPiYu3NzcPyYu3NzcQCYu3NzcQSYu3NzcQiYu3NzcOycu3NzcPCcu3NzcPScu3NzcPicu3NzcPycu3NzcQCcu3NzcQScu3NzcQicu3NzcQycu3NzcPSgu3NzcPigu3NzcPygu3NzcQigu3NzcRCghLz8/Pyku3NzcQCku3NzcQCou3NzcQSoqhISE") }, // 485 20-1
        { 485203, new FramePatch(135,144,"RCQu3NzcRSQu3NzcRiQu3NzcQiUu3NzcQyUu3NzcRCUu3NzcRSUu3NzcQCYsoqKiQSYu3NzcQiYu3NzcQyYu3NzcRyku3Nzc") }, // 485 20-3
        { 485204, new FramePatch(135,144,"QyQqhISERCQu3NzcRSQu3NzcRiQu3NzcQiUu3NzcQyUu3NzcRCUu3NzcRSUu3NzcQCYsoqKiQSYu3NzcQiYu3NzcQyYu3NzcRyku3Nzc") }, // 485 20-4
        { 489001, new FramePatch(50,113,"EwcphISE") }, // 489 0-1
        { 489032, new FramePatch(50,111,"GQ4qhISE") }, // 489 3-2
        { 489065, new FramePatch(97,114,"NBQohISE") }, // 489 6-5
        { 489083, new FramePatch(76,110,"PQwphISE") }, // 489 8-3
        { 489150, new FramePatch(48,110,"FAYphISE") }, // 489 15-0
        { 489190, new FramePatch(47,110,"EAkphISE") }, // 489 19-0
    };
}


// Reviewed stock-frame corrections: a tiny dark Green palette island can
// occur on the Teal hood, far from the real Color 1 cloth. Assign only
// these visually verified hood-shadow pixels to the dark Color 2 ramp.
// Exact old code, source RGB and dimensions prevent applying to other artwork.
internal static class PlayerSpriteClothHoodCorrections
{
    sealed class FramePatch
    {
        internal readonly int Width,Height;
        internal readonly byte[] Pixels;
        internal FramePatch(int w,int h,string encoded)
        { Width=w;Height=h;Pixels=Convert.FromBase64String(encoded); }
    }
    internal static void Apply(Color32[] source,byte[] codes,int width,int height,int border,
        int archive,int record,int frame)
    {
        if(record<0||frame<0||frame>9)return;
        FramePatch patch;
        if(!Patches.TryGetValue(archive*1000+record*10+frame,out patch))return;
        if(width!=patch.Width+2*border||height!=patch.Height+2*border)return;
        for(int i=0;i<patch.Pixels.Length;i+=7)
        {
            int x=patch.Pixels[i]+border;
            int y=height-1-border-patch.Pixels[i+1];
            int pos=y*width+x;
            Color32 c=source[pos];
            if(codes[pos]==patch.Pixels[i+2]&&c.a>=128&&
                c.r==patch.Pixels[i+4]&&c.g==patch.Pixels[i+5]&&c.b==patch.Pixels[i+6])
                codes[pos]=patch.Pixels[i+3];
        }
    }
    static readonly Dictionary<int,FramePatch> Patches=new Dictionary<int,FramePatch>
    {
        { 476040, new FramePatch(62,124,"Gh0BICYzKBsdASAmMyglHQIgIjMiJh0BICYzKA==") },
        { 476041, new FramePatch(62,124,"GBwBICYzKBkcAiAiMyI=") },
        { 476042, new FramePatch(62,124,"Ix0BICYzKBgdAiAiMyIhHgIgIjMi") },
        { 485031, new FramePatch(51,123,"GR0BICYzKBsdASAmMyg=") },
        { 485032, new FramePatch(51,123,"FSEBICYzKBIjAiAiMyI=") },
        { 485033, new FramePatch(51,123,"GR0BICYzKBsdASAmMygcHQIgIjMiIBwBICYzKCEdAiAiMyIiHgEgJjMoFh8BICYzKCQfASAmMyg=") },
        { 485040, new FramePatch(56,123,"Ix4BICYzKBkeASAmMygbHwEgJjMoHiEBICYzKB8hASAmMyg=") },
        { 485041, new FramePatch(56,123,"IRsBICYzKB8dASAmMygcHgEgJjMoHR4BICYzKCcfASAmMygTHwEgJjMo") },
        { 485042, new FramePatch(56,123,"FR8BICYzKCQgASAmMyg=") },
        { 485043, new FramePatch(56,123,"IRsBICYzKBweASAmMygdHgEgJjMoJx8BICYzKBMfASAmMyg=") },
        { 485090, new FramePatch(134,129,"SiABICYzKEEiAiAiMyJMIQEgJjMoTSEBICYzKE4hASAmMyhMIgEgJjMoRyABICYzKEYhAiAiMyJFIgIgIjMiUSMCICIzIk8jAiAiMyJDIwIgIjMiPyUBICYzKEElAiAiMyJQJQIgIjMi") },
        { 485091, new FramePatch(134,129,"SiABICYzKEsgAiAiMyI/IwIgIjMiRCMBICYzKA==") },
        { 485092, new FramePatch(134,129,"TSIBICYzKEEjASAmMyhCIwIgIjMiRiICICIzIkYjAiAiMyJHIwIgIjMiPiMBICYzKD8jAiAiMyI9JAIgIjMiOyUBICYzKDwlAiAiMyI6JgIgIjMi") },
        { 485094, new FramePatch(134,129,"SCICICIzIkkiAiAiMyI/IgIgIjMiQCMCICIzIkYjASAmMyhFJAIgIjMiQiUCICIzIkMlASAmMyhSJgEgJjMo") },
        { 485095, new FramePatch(134,129,"SCECICIzIksiAiAiMyJGIgIgIjMiRSMCICIzIj0kAiAiMyJSJQIgIjMi") },
        { 485190, new FramePatch(48,123,"EB0BICYzKBwdASAmMygLHwEgJjMoGB4BICYzKA0fASAmMygRIAEgJjMo") },
        { 485242, new FramePatch(123,141,"RC4BICYzKEEwASAmMyhCMAEgJjMo") },
        { 485243, new FramePatch(123,141,"RC4BICYzKDcwASAmMyhBMAEgJjMoQjABICYzKA==") },
        { 485244, new FramePatch(123,141,"Oy4BICYzKEQuASAmMyhBMAEgJjMoQjABICYzKA==") },
        { 489283, new FramePatch(85,129,"KCIBICYzKC0jASAmMyguIwEgJjMoJiQBICYzKDUmASAmMyg0JwIgIjMiLScCICIzIg==") },
    };
}
