using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using DaggerfallWorkshop;
using DaggerfallWorkshop.Utility;
using DaggerfallConnect;
using DaggerfallConnect.Arena2;
using DaggerfallConnect.Utility;

// Recolor at original source resolution, THEN sample the edited frame into
// its exact existing DFU atlas cell. The original atlas dimensions, alpha,
// UV rectangles, shared material, geometry, animation and lighting stay as
// they were. No per-animation texture switching or source mask rescaling.
internal sealed class PlayerSpritePackedAppearance
{
    const int Border = 4;
    readonly Texture2D source;
    readonly Color32[] original, output;
    readonly List<Cell> cells = new List<Cell>();

    struct AxisSample
    {
        internal int A, B;
        internal float T;
        internal AxisSample(int a, int b, float t) { A = a; B = b; T = t; }
    }

    sealed class Cell
    {
        internal int X, Y, W, H, Record, Frame, NativeW, NativeH;
        internal DFSize Size;
        internal PlayerSpriteDye.Mask Mask;
        internal AxisSample[] XSamples, YSamples;
    }

    static AxisSample[] BuildSamples(int src, int dst)
    {
        var samples = new AxisSample[dst];
        for (int i = 0; i < dst; i++)
        {
            // Pixel-centered bilinear resampling of the already-dyed RGBA.
            // At a 1:1 size, this picks the exact original native texel.
            float p = Mathf.Clamp(((i + .5f) * src / dst) - .5f, 0f, src - 1f);
            int a = Mathf.FloorToInt(p);
            samples[i] = new AxisSample(a, Mathf.Min(a + 1, src - 1), p - a);
        }
        return samples;
    }

    internal PlayerSpritePackedAppearance(Texture2D atlas, int archive, Rect[] rects, RecordIndex[] indices)
    {
        if (atlas == null || atlas.width <= 0 || atlas.height <= 0 ||
            (long)atlas.width * atlas.height > 4L * 1024 * 1024 ||
            !PlayerSpriteDye.IsSupportedArchive(archive) || rects == null || indices == null)
            throw new InvalidOperationException("Missing packed appearance layout.");

        source = atlas;
        original = PlayerSpriteDye.ReadPixels(atlas);
        if (original == null || original.Length != atlas.width * atlas.height)
            throw new InvalidOperationException("Cannot read the original packed atlas.");
        output = new Color32[original.Length];
        var occupied = new bool[original.Length];
        var file = new TextureFile();
        if (!file.Load(Path.Combine(DaggerfallUnity.Instance.Arena2Path,
            TextureFile.IndexToFileName(archive)), FileUsage.UseMemory, true) ||
            indices.Length != file.RecordCount)
            throw new InvalidOperationException("Original records do not match the atlas.");

        int skipped = 0, mapped = 0, scaled = 0, skinMismatches = 0;
        string front = "";
        for (int record = 0; record < indices.Length; record++)
        {
            RecordIndex entry = indices[record];
            if (entry.frameCount != file.GetFrameCount(record) || entry.startIndex < 0 ||
                entry.startIndex + entry.frameCount > rects.Length)
                throw new InvalidOperationException("Invalid atlas frame index.");
            for (int frame = 0; frame < entry.frameCount; frame++)
            {
                Rect rect = rects[entry.startIndex + frame];
                // DFU shrinks returned packed UV rectangles by four atlas
                // pixels each side. Recover exactly the original packed cell.
                int x0 = Mathf.RoundToInt(rect.xMin * atlas.width) - Border;
                int x1 = Mathf.RoundToInt(rect.xMax * atlas.width) + Border;
                int y0 = Mathf.RoundToInt(rect.yMin * atlas.height) - Border;
                int y1 = Mathf.RoundToInt(rect.yMax * atlas.height) + Border;
                int pw = x1 - x0, ph = y1 - y0;
                if (pw <= 0 || ph <= 0 || x0 < 0 || y0 < 0 || x1 > atlas.width || y1 > atlas.height)
                {
                    skipped++;
                    continue;
                }

                DFSize size;
                Color32[] native = file.GetColor32(record, frame, 0, Border, out size);
                if (size == null || native == null ||
                    size.Width != entry.width + Border * 2 || size.Height != entry.height + Border * 2 ||
                    native.Length != size.Width * size.Height)
                {
                    skipped++;
                    continue;
                }
                // Refuse to paint a different texture/layout. Alpha is used
                // only to verify; the final atlas retains every original alpha.
                if (!SilhouetteMatches(native, size.Width, size.Height, x0, y0, pw, ph))
                {
                    skipped++;
                    continue;
                }
                for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int i = y * atlas.width + x;
                    if (occupied[i])
                        throw new InvalidOperationException("Overlapping packed frame cells.");
                    occupied[i] = true;
                }

                var mask = PlayerSpriteDye.CreateNativeFrameMask(
                    null, native, size.Width, size.Height, archive, record, frame, Border);
                if (mask == null)
                {
                    skipped++;
                    continue;
                }
                if (mask.SkinPixels.Length == 0 &&
                    PlayerSpriteSkinMasks.Get(archive, record, frame) != null)
                    skinMismatches++;
                // Opaque RGB and alpha stay unchanged. Transparent RGB is
                // filled the same way after tinting, so antialiasing can
                // sample the already-edited edge rather than old human skin.
                Dilate(mask.Original, size);
                cells.Add(new Cell
                {
                    X = x0, Y = y0, W = pw, H = ph,
                    Record = record, Frame = frame,
                    NativeW = size.Width, NativeH = size.Height,
                    Size = size, Mask = mask,
                    XSamples = BuildSamples(size.Width, pw),
                    YSamples = BuildSamples(size.Height, ph)
                });
                mapped++;
                if (pw != size.Width || ph != size.Height) scaled++;
                if (record == 15 && frame == 0)
                    front = "; 15-0 native " + entry.width + "x" + entry.height +
                        ", packed interior " + (pw - Border * 2) + "x" + (ph - Border * 2) +
                        ", native skin pixels " + mask.SkinPixels.Length;
            }
        }
        if (mapped == 0 || skipped > Mathf.Max(2, mapped / 10))
            throw new InvalidOperationException("Packed layout mismatch: mapped " + mapped + ", skipped " + skipped);
        PlayerAppearanceDiagnostics.Trace("[PlayerAppearance] Precolored atlas " + archive + " " + atlas.width + "x" + atlas.height +
            ": mapped " + mapped + ", scaled " + scaled + ", skipped " + skipped +
            ", skin fingerprint mismatches " + skinMismatches + front);
    }

    bool SilhouetteMatches(Color32[] raw, int sw, int sh, int x0, int y0, int pw, int ph)
    {
        int overlap = 0, union = 0;
        for (int y = 0; y < ph; y++)
        {
            int sy = ((2*y + 1) * sh) / (2*ph);
            for (int x = 0; x < pw; x++)
            {
                int sx = ((2*x + 1) * sw) / (2*pw);
                bool a = raw[sy * sw + sx].a >= 128;
                bool b = original[(y0 + y) * source.width + x0 + x].a >= 128;
                if (a || b) union++;
                if (a && b) overlap++;
            }
        }
        return union == 0 || overlap >= union * .70f;
    }

    static void Dilate(Color32[] pixels, DFSize size)
    {
        for (int i = 0; i < pixels.Length; i++)
            if (pixels[i].a == 0) pixels[i] = new Color32(0, 0, 0, 0);
        ImageProcessing.DilateColors(ref pixels, size);
    }

    static bool Different(Color32 a, Color32 b)
    {
        return a.r != b.r || a.g != b.g || a.b != b.b;
    }

    static byte Blend(byte a, byte b, byte c, byte d, float fx, float fy)
    {
        float top = a + (b - a) * fx;
        float bottom = c + (d - c) * fx;
        return (byte)Mathf.Clamp(Mathf.RoundToInt(top + (bottom - top) * fy), 0, 255);
    }

    void CopyEditedCell(Cell cell)
    {
        Color32[] raw = cell.Mask.Original, dyed = cell.Mask.Output;
        for (int y = 0; y < cell.H; y++)
        {
            AxisSample ys = cell.YSamples[y];
            int arow = ys.A * cell.NativeW;
            int brow = ys.B * cell.NativeW;
            for (int x = 0; x < cell.W; x++)
            {
                AxisSample xs = cell.XSamples[x];
                int ia = arow + xs.A, ib = arow + xs.B;
                int ic = brow + xs.A, id = brow + xs.B;
                float fx = xs.T, fy = ys.T;
                Color32 a = dyed[ia], b = dyed[ib], c = dyed[ic], d = dyed[id];
                // Leave the actual original packed RGB untouched if none of
                // the contributors was edited (including uncolored weapons,
                // equipment etc). A zero-weight contributor cannot affect it.
                if (!(fx < 1f && fy < 1f && Different(a, raw[ia])) &&
                    !(fx > 0f && fy < 1f && Different(b, raw[ib])) &&
                    !(fx < 1f && fy > 0f && Different(c, raw[ic])) &&
                    !(fx > 0f && fy > 0f && Different(d, raw[id])))
                    continue;

                int dst = (cell.Y + y) * source.width + cell.X + x;
                // All weighted source samples are already fully recolored.
                // No classification or mask decision on the resized atlas.
                output[dst] = new Color32(
                    Blend(a.r, b.r, c.r, d.r, fx, fy),
                    Blend(a.g, b.g, c.g, d.g, fx, fy),
                    Blend(a.b, b.b, c.b, d.b, fx, fy),
                    original[dst].a); // exact stock silhouette, every texel
            }
        }
    }

    internal Texture2D Apply(Texture2D destination, ulong visual, PlayerSpriteFace.Portrait portrait,
        Color32? skin, uint metal, float strength)
    {
        // Start from stock each time, never layer a color onto a previous dye.
        Array.Copy(original, output, original.Length);
        foreach (Cell cell in cells)
        {
            if (!PlayerSpriteDye.CompositePixels(cell.Mask, visual, portrait, skin, metal, strength))
                continue;
            Dilate(cell.Mask.Output, cell.Size);
            CopyEditedCell(cell);
        }

        bool mips = source.mipmapCount > 1;
        if (destination == null)
        {
            destination = new Texture2D(source.width, source.height, TextureFormat.RGBA32, mips, false);
            destination.name = source.name + " (Co-op precolored atlas)";
        }
        destination.filterMode = source.filterMode;
        destination.wrapMode = source.wrapMode;
        destination.anisoLevel = source.anisoLevel;
        destination.mipMapBias = source.mipMapBias;
        destination.SetPixels32(output);
        destination.Apply(mips, false);
        return destination;
    }
}
