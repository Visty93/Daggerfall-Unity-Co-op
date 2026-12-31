// Based on Daggerfall Unity's MIT-licensed Daggerfall/Billboard shader.
// Copyright (C) 2009-2016 Gavin Clayton (interkarma@dfworkshop.net).
// Co-op runtime per-player customization; no third-party mod artwork or code.
Shader "Coop/PlayerSpriteAppearance"
{
    Properties
    {
        _Color("Color", Color) = (1,1,1,1)
        _Cutoff("Alpha Cutoff", Range(0.0,1.0)) = 0.5
        _MainTex("Albedo Map",2D) = "white" {}
        _BumpMap("Normal Map",2D) = "bump" {}
        _EmissionMap("Emission Map",2D) = "white" {}
        _EmissionColor("Emission Color",Color) = (0,0,0)
        [HideInInspector] _CoopEnabled("Appearance",Float)=0
        [HideInInspector] _CoopMask("Native reference channels",2D)="black"{}
        [HideInInspector] _CoopMaskEnabled("Reference aligned",Float)=0
        [HideInInspector] _CoopMaskSize("Reference dimensions",Vector)=(1,1,0,0)
        [HideInInspector] _CoopLut("Cloth classification",2D)="black"{}
        [HideInInspector] _CoopBlue("Blue fabric",Float)=0
        [HideInInspector] _CoopMagePale("Mage highlights",Float)=0
        [HideInInspector] _CoopPaleHood("DREAM front caster pale fabric",Float)=0
        [HideInInspector] _CoopFace("Face opening",2D)="black"{}
        [HideInInspector] _CoopFaceRect("Face rect",Vector)=(0,0,1,1)
        [HideInInspector] _CoopFaceEnabled("Face enabled",Float)=0
        [HideInInspector] _CoopDye1("Dye 1",Vector)=(0,0,0,0)
        [HideInInspector] _CoopDye2("Dye 2",Vector)=(0,0,0,0)
        [HideInInspector] _CoopMetal("Metal",Vector)=(0,0,0,0)
        [HideInInspector] _CoopSkin("Skin",Vector)=(0,0,0,0)
        [HideInInspector] _CoopVE("VE",Float)=0
        [HideInInspector] _CoopVEFaceEnabled("VE variant stencil enabled",Float)=0
        [HideInInspector] _CoopVEFaceMask("VE stencil",2D)="black"{}
        [HideInInspector] _CoopVEFaceBounds("VE stencil bounds",2D)="black"{}
        [HideInInspector] _CoopVEHeadRect("VE head rectangle",Vector)=(0,0,1,1)
        [HideInInspector] _CoopVEPortrait("Local portrait crop",2D)="black"{}
        [HideInInspector] _CoopVEPortraitSize("Portrait dimensions/shade",Vector)=(1,1,1,0)
        [HideInInspector] _CoopVEPortraitFit("VE portrait scale/lift",Vector)=(1,0,0,0)
        [HideInInspector] _CoopDreamFaceRepair("DREAM specific hood repair",Float)=0
    }
    SubShader
    {
        Tags { "IgnoreProjector"="True" "RenderType"="Transparent" "PreviewType"="Plane" "CanUseSpriteAtlas"="True" }
        LOD 200
        CGPROGRAM
        #pragma target 3.0
        #pragma surface surf Lambert alphatest:_Cutoff addshadow
        #pragma multi_compile_local __ _NORMALMAP
        #pragma multi_compile_local __ _EMISSION
        #include "UnityCG.cginc"
        half4 _Color;
        sampler2D _MainTex, _CoopMask, _CoopFace, _CoopLut;
        sampler2D _CoopVEFaceMask,_CoopVEFaceBounds,_CoopVEPortrait;
        float _CoopVEFaceEnabled,_CoopDreamFaceRepair;
        float4 _CoopVEHeadRect,_CoopVEPortraitSize,_CoopVEPortraitFit;
        float _CoopEnabled,_CoopFaceEnabled,_CoopVE,_CoopMaskEnabled,_CoopBlue,_CoopMagePale,_CoopPaleHood;
        float4 _CoopFaceRect,_CoopDye1,_CoopDye2,_CoopMetal,_CoopSkin,_CoopMaskSize,_MainTex_TexelSize;
        #ifdef _NORMALMAP
            sampler2D _BumpMap;
        #endif
        #ifdef _EMISSION
            sampler2D _EmissionMap;
            half4 _EmissionColor;
        #endif

        struct Input
        {
            float2 uv_MainTex;
            #ifdef _NORMALMAP
                float2 uv_BumpMap;
            #endif
            #ifdef _EMISSION
                float2 uv_EmissionMap;
            #endif
        };

        // CPU version performs all ramp calculations on normalized sRGB
        // bytes. Convert only on linear-color-space projects and preserve
        // the original alpha and the unmodified normal/emission shading.
        float3 ToBytes(float3 rgb)
        {
            #ifndef UNITY_COLORSPACE_GAMMA
                rgb=float3(LinearToGammaSpaceExact(rgb.r),LinearToGammaSpaceExact(rgb.g),LinearToGammaSpaceExact(rgb.b));
            #endif
            return saturate(rgb);
        }
        float3 ToLighting(float3 rgb)
        {
            #ifndef UNITY_COLORSPACE_GAMMA
                rgb=float3(GammaToLinearSpaceExact(rgb.r),GammaToLinearSpaceExact(rgb.g),GammaToLinearSpaceExact(rgb.b));
            #endif
            return rgb;
        }
        float3 ByteRound(float3 rgb)
        {return floor(saturate(rgb)*255.0+0.5)/255.0;}
        float3 Ramp(float3 low,float3 mid,float3 high,float t,float split)
        {return t<split?lerp(low,mid,t/split):lerp(mid,high,(t-split)/(1.0-split));}
        float3 Cloth(float3 rgb,float4 dye,float t)
        {
            float3 dark=lerp(float3(.016,.016,.016),dye.rgb,.20);
            float3 mid=lerp(float3(.055,.055,.055),dye.rgb,.92);
            float3 light=lerp(dye.rgb,float3(1,1,1),.23);
            return ByteRound(lerp(rgb,Ramp(dark,mid,light,t,.58),dye.a));
        }

        float Chroma(float3 c)
        {return max(c.r,max(c.g,c.b))-min(c.r,min(c.g,c.b));}
        float Brightness(float3 c)
        {return dot(c,float3(.299,.587,.114));}
        bool NearRGB(float3 c,float3 stock)
        {return all(abs(c-stock)<=10.5);}
        bool SkinCompatible(float3 c,float3 stock)
        {
            if(NearRGB(c,stock))return true;
            if(c.g>c.r+12||c.b>c.r+15||c.b>c.g+17)return false;
            if(Chroma(c)<13&&Brightness(c)>160&&Chroma(stock)>28&&Brightness(stock)<125)
                return false;
            return true;
        }
        bool MetalCompatible(float3 c,float3 stock)
        {
            if(NearRGB(c,stock))return true;
            if(Chroma(c)>max(38.0,Chroma(stock)+22.0))return false;
            if(c.r>c.g+18&&c.g>c.b+12&&!(stock.r>stock.g+12&&stock.g>stock.b+8))return false;
            return true;
        }
        bool FaceCompatible(float3 c,float3 stock)
        {
            bool dark=Brightness(c)<78&&Chroma(c)<35&&c.g<=c.r+12&&c.b<=c.r+15;
            float warm=saturate((c.r-c.b)/25.0)*saturate(Brightness(c)/38.0);
            bool warmFace=c.r>=c.g+5&&c.g>=c.b+2&&c.r>=c.b+12&&warm>.16&&Brightness(c)<190;
            return dark||warmFace||(SkinCompatible(c,stock)&&(NearRGB(c,stock)||Brightness(c)<=115||Chroma(c)>=22));
        }
        // RGB of the local replacement is sampled directly, compressed or
        // otherwise. No async mask texels from the replacement are needed.
        float ClothCode(float3 rgb)
        {
            float3 q=floor(saturate(rgb)*31.0+0.5);
            return floor(tex2D(_CoopLut,float2((q.r+.5)/32.0,(q.b*32.0+q.g+.5)/1024.0)).a*255.0+.5);
        }
        float Group(float c){return c>=32.0?2.0:(c>=1.0?1.0:0.0);}
        float NeighborCloth(float2 uv)
        {
            float4 c=tex2D(_MainTex,uv);
            return c.a>=.5?Group(ClothCode(ToBytes(c.rgb))):0.0;
        }
        float3 Customize(float3 original,float2 uv)
        {
            float3 baseRGB=ToBytes(original);
            float3 c=baseRGB*255.0;
            float luma=Brightness(c);
            float4 refMap=tex2D(_CoopMask,uv);
            float bits=_CoopMaskEnabled>.5?floor(refMap.a*255.0+.5):0.0;
            float stockCloth=fmod(bits,64.0);
            float metal=fmod(floor(bits/64.0),2.0);
            float skin=floor(bits/128.0);
            float3 stock=refMap.rgb*255.0;
            // Small shared head overlay uses the same placement rules on a
            // reference aperture. Reject actual colorful fabric/bright metal
            // at the live replacement fragment rather than covering the hood.
            bool veOpening=false;
            if(_CoopVEFaceEnabled>.5)
            {
                float4 bounds=tex2D(_CoopVEFaceBounds,float2(.5,.5));
                veOpening=all(bounds.zw>bounds.xy);
                if(veOpening)
                {
                    float2 p=(uv-_CoopVEHeadRect.xy)/max(_CoopVEHeadRect.zw,float2(.00001,.00001));
                    if(all(p>=0.0)&&all(p<1.0)&&tex2D(_CoopVEFaceMask,p).r>.5)
                    {
                        // Fit the unwarped local portrait to the measured
                        // replacement opening, clipped to precisely that
                        // stencil. No old VE eyes/nose/chin beneath it.
                        float2 headSize=_CoopVEHeadRect.zw*_MainTex_TexelSize.zw;
                        float2 span=(bounds.zw-bounds.xy)*headSize;
                        float2 ps=max(_CoopVEPortraitSize.xy,float2(1,1));
                        float hScale=max(.05,span.y/ps.y);
                        float scale=max(hScale,min(span.x/ps.x,hScale*1.22));
                        // Uniform replacement-specific fit adjustment: retain exact stencil
                        // occlusion while giving hooded portraits more chin room.
                        scale*=max(.05,_CoopVEPortraitFit.x);
                        float2 center=(bounds.xy+bounds.zw)*.5;
                        center.y+=(bounds.w-bounds.y)*_CoopVEPortraitFit.y;
                        center.x+=(bounds.z-bounds.x)*_CoopVEPortraitFit.z;
                        float2 q=(p-center)*headSize/(ps*scale)+.5;
                        if(all(q>=0.0)&&all(q<1.0))
                        {
                            float4 f=tex2D(_CoopVEPortrait,q);
                            if(f.a>=.5)return ToLighting(ByteRound(f.rgb*_CoopVEPortraitSize.z));
                        }
                        // The original face must not survive transparent
                        // edges of the selected portrait.
                        return ToLighting(float3(.035,.029,.024));
                    }
                }
            }
            if(!veOpening&&_CoopFaceEnabled>.5&&_CoopMaskEnabled>.5)
            {
                float2 p=(uv-_CoopFaceRect.xy)/max(_CoopFaceRect.zw,float2(.00001,.00001));
                if(all(p>=0.0)&&all(p<1.0))
                {
                    float4 f=tex2D(_CoopFace,p);
                    bool darkRepair=_CoopDreamFaceRepair>.5&&Brightness(c)<78&&Chroma(c)<30;
                    if(f.a>=.5&&FaceCompatible(c,stock)&&(ClothCode(baseRGB)==0||darkRepair))
                        return ToLighting(f.rgb);
                }
            }

            float cloth=0.0;
            if(_CoopDye1.a>0.0||_CoopDye2.a>0.0)
            {
                cloth=ClothCode(baseRGB);
                // DREAM's Mage and Spellsword Color 2 can be much bluer
                // than the original teal swatches. Permit those shades only
                // within the matching native Color 2 region.
                bool blueFabric=c.b>=c.g+4&&c.b>=c.r+9&&c.g>=c.r+1;
                bool paleFabric=_CoopPaleHood>.5&&luma>125&&Chroma(c)<=75&&c.b>=c.r+3&&c.g>=c.r-7&&c.b>=c.g-6;
                if(_CoopBlue>.5&&stockCloth>=32&&(blueFabric||paleFabric))
                    cloth=32.0+floor(saturate((luma-26.0)/177.0)*16.0+.5);
                float group=Group(cloth);
                // Native cloth geometry confirms the material. Away from it,
                // retain the established dynamic classifier but require
                // neighboring source pixels of the same cloth family.
                if(group>0&&group!=Group(stockCloth))
                {
                    float2 d=abs(_MainTex_TexelSize.xy);
                    float count=0.0;
                    count+=NeighborCloth(uv+float2(d.x,0))==group?1.0:0.0;
                    count+=NeighborCloth(uv-float2(d.x,0))==group?1.0:0.0;
                    count+=NeighborCloth(uv+float2(0,d.y))==group?1.0:0.0;
                    count+=NeighborCloth(uv-float2(0,d.y))==group?1.0:0.0;
                    if(count<2)cloth=0.0;
                }
            }
            float3 rgb=baseRGB;
            if(cloth>0.5&&cloth<18.0&&_CoopDye1.a>0.0)
                rgb=Cloth(rgb,_CoopDye1,(cloth-1.0)/16.0);
            else if(cloth>=32.0&&cloth<49.0&&_CoopDye2.a>0.0)
                rgb=Cloth(rgb,_CoopDye2,(cloth-32.0)/16.0);
            if(metal>0.5&&_CoopMetal.a>0.0&&MetalCompatible(c,stock))
            {
                float t=saturate((luma-24.0)/225.0);
                rgb=ByteRound(lerp(rgb,Ramp(_CoopMetal.rgb*.12,_CoopMetal.rgb,
                    lerp(_CoopMetal.rgb,float3(1,1,1),.78),t,.62),_CoopMetal.a));
            }

            if(skin>0.5&&_CoopSkin.a>0.0)
            {
                bool ordinary=SkinCompatible(c,stock);
                bool pale=_CoopVE<.5&&luma>135&&c.g<=c.r+8&&c.b<=c.g+9&&c.b<=c.r+12;
                float row=floor((1.0-uv.y)*_CoopMaskSize.y);
                bool magePale=_CoopMagePale>.5&&row>=34&&row<=53&&luma>=128&&
                    Chroma(c)<=50&&c.r+18>=c.g&&c.g+20>=c.b;
                if(ordinary||pale||magePale)
                {
                    float t=saturate((luma-17.0)/220.0);
                    float3 shade=Ramp(_CoopSkin.rgb*.23,_CoopSkin.rgb,
                        lerp(_CoopSkin.rgb,float3(1,1,1),lerp(.30,.66,_CoopVE)),t,.58);
                    if(_CoopVE>.5)shade=ByteRound(shade);
                    rgb=ByteRound(lerp(rgb,shade,_CoopSkin.a));
                }
            }
            return all(rgb==baseRGB)?original:ToLighting(rgb);
        }

        #ifdef _EMISSION
            // Some replacement billboards use their full original albedo as
            // an emission map. Once albedo is dyed, that old glow can mask the
            // new color. Carry the original self-lit fraction to the changed
            // albedo, never emitting more light than before or more than the
            // new surface color. All unchanged fragments keep their exact
            // original emission (including the staff and other light effects).
            float3 RecolorEmission(float3 oldAlbedo,float3 newAlbedo,float3 emission)
            {
                float oldLight=Brightness(max(oldAlbedo,0.0));
                float newLight=Brightness(max(newAlbedo,0.0));
                float emissionLight=Brightness(max(emission,0.0));
                float fraction=saturate(emissionLight/max(oldLight,.00001));
                float cap=saturate(emissionLight/max(newLight,.00001));
                return max(newAlbedo,0.0)*min(fraction,cap);
            }
        #endif

        void surf(Input IN,inout SurfaceOutput o)
        {
            float4 albedo=tex2D(_MainTex,IN.uv_MainTex);
            #ifdef _EMISSION
                float3 sourceAlbedo=albedo.rgb;
            #endif
            if(_CoopEnabled>0.5&&albedo.a>=.5)
                albedo.rgb=Customize(albedo.rgb,IN.uv_MainTex);
            #ifdef _EMISSION
                bool altered=any(abs(albedo.rgb-sourceAlbedo)>.00001);
            #endif
            albedo*=_Color;
            #ifdef _NORMALMAP
                o.Normal=UnpackNormal(tex2D(_BumpMap,IN.uv_BumpMap));
            #endif
            #ifdef _EMISSION
                half3 emission=tex2D(_EmissionMap,IN.uv_EmissionMap).rgb*_EmissionColor;
                if(altered)
                    emission=RecolorEmission(sourceAlbedo*_Color.rgb,albedo.rgb,emission);
                o.Albedo=albedo.rgb-emission;
                o.Emission=emission;
            #else
                o.Albedo=albedo.rgb;
            #endif
            o.Alpha=albedo.a;
        }
        ENDCG
    }
    FallBack "Diffuse"
}
