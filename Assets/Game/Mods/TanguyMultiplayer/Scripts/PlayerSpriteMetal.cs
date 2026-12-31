using UnityEngine;

// Independent third dye. Original source luminance supplies the metallic
// shade; the bright end of the ramp stays almost white for specular glints.
internal static class PlayerSpriteMetal
{
    internal struct Pixel
    {
        internal readonly int Index;
        internal readonly float Shade;
        internal Pixel(int index,float shade) { Index=index; Shade=shade; }
    }

    internal static Pixel Project(int destination,int sx,int sy,int width,int height,int border,
        PlayerSpriteMetalMasks.Frame frame,Color32 source)
    {
        if(!frame.Has(sx-border,height-1-sy-border)) return new Pixel(-1,0f);
        float luma=.299f*source.r+.587f*source.g+.114f*source.b;
        return new Pixel(destination,Mathf.Clamp01((luma-24f)/225f));
    }

    internal static void Composite(Color32[] pixels,Pixel[] locations,uint visual)
    {
        visual=PlayerVisualOptions.ValidateMetalVisual(visual);
        if(visual==0 || locations==null) return;
        Color target=PlayerVisualOptions.VisualMetalColor(visual);
        Color dark=target*.12f;
        Color high=Color.Lerp(target,Color.white,.78f);
        float strength=PlayerVisualOptions.VisualMetalStrength(visual);
        for(int i=0;i<locations.Length;i++)
        {
            Pixel p=locations[i];
            Color shade=p.Shade<.62f ? Color.Lerp(dark,target,p.Shade/.62f) :
                Color.Lerp(target,high,(p.Shade-.62f)/.38f);
            Color32 old=pixels[p.Index];
            Color32 c=Color.Lerp(old,shade,strength);
            c.a=old.a;
            pixels[p.Index]=c;
        }
    }
}
