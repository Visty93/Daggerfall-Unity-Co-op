using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Utility;
using DaggerfallConnect;
using DaggerfallConnect.Arena2;
using DaggerfallConnect.Utility;

// A private, lazily populated native-resolution albedo cache for ONE remote
// player. DFU continues to select frames/orientations and animate the same
// mesh. Its original atlas UVs (including mirroring) are mapped into the native
// frame via _MainTex_ST, leaving shared materials, UVs, normal/emission maps,
// lighting, collision and ordinary enemies untouched.
internal sealed class PlayerSpriteNativeFrames : IDisposable
{
    const int Border = 4;
    readonly TextureFile textureFile;
    readonly Texture2D stockAtlas;
    readonly int archive;
    readonly Dictionary<RectInt, Slot> slots = new Dictionary<RectInt, Slot>();
    readonly Dictionary<int, Texture2D> frames = new Dictionary<int, Texture2D>();
    readonly List<int> recent = new List<int>();
    const int MaxFrames = 28;
    readonly List<Vector2> uvs = new List<Vector2>(4);
    bool logged, loggedFrontIdle,loggedThiefQuarter,loggedThiefAlternateQuarter;

    sealed class Slot
    {
        internal int Index, Record, Frame, Width, Height;
        internal Rect Packed;
    }

    internal struct View
    {
        internal Texture2D Texture;
        internal Vector4 ScaleOffset;
        internal int Index;
    }

    internal PlayerSpriteNativeFrames(Texture2D atlas, int archive, Rect[] rects, RecordIndex[] indices)
    {
        if (atlas == null || rects == null || indices == null ||
            !PlayerSpriteDye.IsSupportedArchive(archive))
            throw new InvalidOperationException("Missing native frame layout.");
        stockAtlas = atlas;
        this.archive = archive;
        textureFile = new TextureFile();
        if (!textureFile.Load(Path.Combine(DaggerfallUnity.Instance.Arena2Path,
            TextureFile.IndexToFileName(archive)), FileUsage.UseMemory, true) ||
            indices.Length != textureFile.RecordCount)
            throw new InvalidOperationException("Original source does not match the mobile records.");

        for (int record = 0; record < indices.Length; record++)
        {
            RecordIndex entry = indices[record];
            DFSize size = textureFile.GetSize(record);
            if (size == null || size.Width != entry.width || size.Height != entry.height ||
                entry.frameCount != textureFile.GetFrameCount(record) ||
                entry.startIndex < 0 || entry.startIndex + entry.frameCount > rects.Length)
                throw new InvalidOperationException("Original source does not match record " + record);
            for (int frame = 0; frame < entry.frameCount; frame++)
            {
                int index = entry.startIndex + frame;
                Rect rect = rects[index];
                RectInt key = RectKey(rect.xMin, rect.yMin, rect.xMax, rect.yMax);
                if (key.width <= 0 || key.height <= 0 || key.xMin < 0 || key.yMin < 0 ||
                    key.xMax > atlas.width || key.yMax > atlas.height || slots.ContainsKey(key))
                    throw new InvalidOperationException("Invalid or ambiguous atlas rectangle " + index);
                slots.Add(key, new Slot
                {
                    Index = index, Record = record, Frame = frame,
                    Width = size.Width, Height = size.Height, Packed = rect
                });
            }
        }
        if (slots.Count != rects.Length)
            throw new InvalidOperationException("Incomplete native frame layout.");
    }

    RectInt RectKey(float x0, float y0, float x1, float y1)
    {
        int left = Mathf.RoundToInt(x0 * stockAtlas.width);
        int bottom = Mathf.RoundToInt(y0 * stockAtlas.height);
        return new RectInt(left, bottom,
            Mathf.RoundToInt(x1 * stockAtlas.width) - left,
            Mathf.RoundToInt(y1 * stockAtlas.height) - bottom);
    }

    // Resolve the frame actually present on the mesh, not CurrentFrame:
    // DaggerfallMobileUnit increments its frame counter AFTER orienting the
    // mesh and before yielding. The counter can already refer to the NEXT pose.
    bool TryGetSlot(Mesh mesh, out Slot slot)
    {
        slot = null;
        if (mesh == null || !mesh.isReadable) return false;
        uvs.Clear();
        mesh.GetUVs(0, uvs);
        if (uvs.Count != 4) return false;
        float x0 = uvs[0].x, y0 = uvs[0].y, x1 = x0, y1 = y0;
        for (int i = 1; i < uvs.Count; i++)
        {
            x0 = Mathf.Min(x0, uvs[i].x);
            x1 = Mathf.Max(x1, uvs[i].x);
            y0 = Mathf.Min(y0, uvs[i].y);
            y1 = Mathf.Max(y1, uvs[i].y);
        }
        if (!slots.TryGetValue(RectKey(x0, y0, x1, y1), out slot))
            return false;
        // Don't accept a merely nearby rounded rectangle from modified art.
        float tx = .1f / stockAtlas.width, ty = .1f / stockAtlas.height;
        if (Mathf.Abs(x0 - slot.Packed.xMin) > tx || Mathf.Abs(x1 - slot.Packed.xMax) > tx ||
            Mathf.Abs(y0 - slot.Packed.yMin) > ty || Mathf.Abs(y1 - slot.Packed.yMax) > ty)
            return false;
        return true;
    }

    internal bool TryGetView(Mesh mesh, ulong visual, PlayerSpriteFace.Portrait portrait,
        Color32? skin, uint metal, float skinStrength, out View view)
    {
        view = new View();
        Slot slot;
        if (!TryGetSlot(mesh, out slot))
            return false; // a transient non-mobile/initialization pose
        Texture2D frame;
        if (!frames.TryGetValue(slot.Index, out frame) || frame == null)
        {
            frame = CreateFrame(slot, visual, portrait, skin, metal, skinStrength);
            frames[slot.Index] = frame;
        }
        recent.Remove(slot.Index);
        recent.Add(slot.Index);
        while(recent.Count>MaxFrames)
        {
            int old=recent[0];recent.RemoveAt(0);
            Texture2D evicted;
            if(frames.TryGetValue(old,out evicted)&&evicted!=null)UnityEngine.Object.Destroy(evicted);
            frames.Remove(old);
        }
        // Match live filter setting changes even if the source texture object
        // has not been replaced by the game's material cache.
        if (frame.filterMode != stockAtlas.filterMode) frame.filterMode = stockAtlas.filterMode;
        if (frame.anisoLevel != stockAtlas.anisoLevel) frame.anisoLevel = stockAtlas.anisoLevel;
        if (frame.mipMapBias != stockAtlas.mipMapBias) frame.mipMapBias = stockAtlas.mipMapBias;
        // Map the stock rectangle to exactly the native interior, excluding
        // four native transparent border texels on each side. The mirrored
        // quad already has reversed U coordinates, so no additional flip.
        float scaleX = (slot.Width / (float)frame.width) / slot.Packed.width;
        float scaleY = (slot.Height / (float)frame.height) / slot.Packed.height;
        view.Texture = frame;
        view.ScaleOffset = new Vector4(scaleX, scaleY,
            Border / (float)frame.width - slot.Packed.xMin * scaleX,
            Border / (float)frame.height - slot.Packed.yMin * scaleY);
        view.Index = slot.Index;
        return true;
    }

    Texture2D CreateFrame(Slot slot, ulong visual, PlayerSpriteFace.Portrait portrait,
        Color32? skin, uint metal, float skinStrength)
    {
        DFSize size;
        Color32[] pixels = textureFile.GetColor32(slot.Record, slot.Frame, 0, Border, out size);
        if (size == null || pixels == null || size.Width != slot.Width + Border * 2 ||
            size.Height != slot.Height + Border * 2 || pixels.Length != size.Width * size.Height)
            throw new InvalidOperationException("Native source frame dimensions changed.");
        Texture2D result = null;
        try
        {
            bool mips = stockAtlas.mipmapCount > 1;
            result = new Texture2D(size.Width, size.Height, TextureFormat.RGBA32, mips, false);
            result.name = "Co-op native sprite " + archive + " " + slot.Record + "-" + slot.Frame;
            result.filterMode = stockAtlas.filterMode;
            result.wrapMode = TextureWrapMode.Clamp;
            result.anisoLevel = stockAtlas.anisoLevel;
            result.mipMapBias = stockAtlas.mipMapBias;
            var mask=PlayerSpriteDye.CreateNativeFrameMask(null,pixels,size.Width,size.Height,
                archive,slot.Record,slot.Frame,Border);
            if(mask==null)throw new InvalidOperationException("Could not read the native source mask.");
            // Every pose stays on the native grid, including those without
            // an exposed face. The same source masks are used by the preview.
            Color32[] rendered=PlayerSpriteDye.CompositePixels(mask,visual,portrait,skin,metal,skinStrength)?
                mask.Output:pixels;
            for (int i = 0; i < rendered.Length; i++)
                if (rendered[i].a == 0) rendered[i] = new Color32(0, 0, 0, 0);
            ImageProcessing.DilateColors(ref rendered, size);
            result.SetPixels32(rendered);
            result.Apply(mips, true);

            // Confirm that the actual displayed 483/11-0 pose (or alternate 16-0) matches the
            // aperture and contains opaque samples, independent of lighting.
            if(archive==483&&slot.Frame==0&&((slot.Record==11&&!loggedThiefQuarter)||
                (slot.Record==16&&!loggedThiefAlternateQuarter)))
            {
                if(slot.Record==11)loggedThiefQuarter=true;else loggedThiefAlternateQuarter=true;
                int opaque=0,changed=0;
                foreach(var q in mask.FacePixels)
                {
                    if(q.HalfGeometry==null||portrait==null||portrait.HalfSpec==null)continue;
                    var sample=q.HalfGeometry.Sample(portrait,q.HalfX,q.HalfY);
                    if(sample.a>=128)opaque++;
                    var a=pixels[q.Index];var b=rendered[q.Index];
                    if(a.r!=b.r||a.g!=b.g||a.b!=b.b)changed++;
                }
                var f=PlayerSpriteFaceMasks.Get(archive,slot.Record,slot.Frame);
                PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] TEST66 female Thief stock 483/"+slot.Record+"-0: aperture="+mask.FacePixels.Length+
                    " opaque="+opaque+" changed="+changed+" fingerprint="+(f!=null&&f.Matches(pixels,size.Width,size.Height,Border))+
                    " portrait="+(portrait!=null?portrait.HalfIndex:-1)+".");
            }
            bool frontIdle = slot.Record == 15 && slot.Frame == 0;
            if (!logged || (frontIdle && !loggedFrontIdle))
            {
                logged = true;
                if (frontIdle) loggedFrontIdle = true;
                PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] Native albedo " + archive + " " + slot.Record + "-" + slot.Frame +
                    ": original " + slot.Width + "x" + slot.Height + ", stock packed interior " +
                    Mathf.RoundToInt(slot.Packed.width * stockAtlas.width) + "x" +
                    Mathf.RoundToInt(slot.Packed.height * stockAtlas.height) + ", native skin pixels " +
                    mask.SkinPixels.Length + ", face aperture pixels "+mask.FacePixels.Length+
                    ". TEST62 native grid, unchanged geometry.");
            }
            return result;
        }
        catch
        {
            if (result != null) UnityEngine.Object.Destroy(result);
            throw;
        }
    }

    internal void ClearFrames()
    {
        foreach (Texture2D texture in frames.Values)
            if (texture != null) UnityEngine.Object.Destroy(texture);
        frames.Clear();recent.Clear();
    }

    public void Dispose()
    {
        ClearFrames();
    }
}
