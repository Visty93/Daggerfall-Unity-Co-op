using UnityEngine;
using DaggerfallWorkshop.Game.Entity;

// A race-inspired skin tone for stock humanoid sprite artwork.
internal static class PlayerSpriteSkin
{
    internal struct Pixel
    {
        internal readonly int Index;
        internal readonly float Shade;
        internal Pixel(int index,float shade) { Index=index; Shade=shade; }
    }

    internal static bool Supports(int archive) { return archive>=475 && archive<=490; }

    internal static Color32? RaceColor(int race)
    {
        switch ((Races)race)
        {
            case Races.Breton: return new Color32(196,145,108,255);
            case Races.Redguard: return new Color32(109,68,43,255);
            case Races.Nord: return new Color32(218,175,140,255);
            case Races.DarkElf: return new Color32(87,103,127,255);
            case Races.HighElf: return new Color32(208,177,104,255);
            case Races.WoodElf: return new Color32(173,125,81,255);
            case Races.Khajiit: return new Color32(165,119,70,255);
            case Races.Argonian: return new Color32(73,115,67,255);
            default: return null;
        }
    }

    internal static int LocalRace()
    {
        var entity=DaggerfallWorkshop.Game.GameManager.HasInstance ?
            DaggerfallWorkshop.Game.GameManager.Instance.PlayerEntity:null;
        return entity!=null && entity.BirthRaceTemplate!=null ? entity.BirthRaceTemplate.ID : -1;
    }

    internal static Pixel Project(int destination,int sx,int sy,int width,int height,int border,
        PlayerSpriteSkinMasks.Frame frame,Color32 source)
    {
        if(!frame.Has(sx-border,height-1-sy-border)) return new Pixel(-1,0f);
        float luma=.299f*source.r+.587f*source.g+.114f*source.b;
        return new Pixel(destination,Mathf.Clamp01((luma-17f)/220f));
    }

    internal static Color32? ResolveTone(bool enabled,int race,uint custom)
    {
        if(!enabled)return null;
        custom=PlayerVisualOptions.ValidateCustomSkinVisual(custom);
        if(custom==0)return RaceColor(race);
        return PlayerVisualOptions.VisualSkinStrength(custom)>0 ?
            (Color32?)PlayerVisualOptions.VisualSkinColor(custom):null;
    }

    internal static void Composite(Color32[] pixels,Pixel[] locations,Color32? tone,float strength=1f)
    {
        if(!tone.HasValue || locations==null) return;
        Color target=tone.Value;
        Color shadow=target*.23f;
        Color highlight=Color.Lerp(target,Color.white,.66f);
        for(int i=0;i<locations.Length;i++)
        {
            Pixel p=locations[i];
            Color32 c=p.Shade<.58f ? Color.Lerp(shadow,target,p.Shade/.58f) :
                Color.Lerp(target,highlight,(p.Shade-.58f)/.42f);
            Color32 old=pixels[p.Index];
            c=Color.Lerp(old,c,Mathf.Clamp01(strength));
            c.a=old.a;
            pixels[p.Index]=c;
        }
    }
}
