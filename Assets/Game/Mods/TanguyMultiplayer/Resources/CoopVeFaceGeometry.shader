// Co-op's own generic image-difference stencil. All input textures come from
// the player's locally installed mod. No replacement artwork or mod code.
Shader "Hidden/Coop/VeFaceGeometry"
{
    Properties
    {
        _MainTex("Mask",2D)="black"{}
        [HideInInspector] _Current("Current",2D)="black"{}
        [HideInInspector] _Alternate1("Sibling one",2D)="black"{}
        [HideInInspector] _Alternate2("Sibling two",2D)="black"{}
        [HideInInspector] _Head("Crop",Vector)=(0,0,1,1)
        [HideInInspector] _Size("Dimensions",Vector)=(1,1,0,0)
        [HideInInspector] _HasSecond("Second sibling",Float)=0
        [HideInInspector] _DreamAllowed("DREAM bounded aperture",2D)="black"{}
        [HideInInspector] _DreamMode("DREAM warm opening",Float)=0
        [HideInInspector] _VeEdgeAllowed("VE bounded edge geometry",2D)="black"{}
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        CGINCLUDE
        #include "UnityCG.cginc"
        sampler2D _MainTex, _Current, _Alternate1, _Alternate2, _DreamAllowed, _VeEdgeAllowed;
        float4 _Head, _Size;
        float _HasSecond,_DreamMode;
        float3 Bytes(float3 c)
        {
            #ifndef UNITY_COLORSPACE_GAMMA
            c=float3(LinearToGammaSpaceExact(c.r),LinearToGammaSpaceExact(c.g),LinearToGammaSpaceExact(c.b));
            #endif
            return saturate(c);
        }
        float Diff(float4 a,float4 b)
        {
            float3 d=abs(Bytes(a.rgb)-Bytes(b.rgb));
            return a.a>=.5&&b.a>=.5?max(d.r,max(d.g,d.b)):0;
        }
        float4 Different(v2f_img i):SV_Target
        {
            float2 uv=_Head.xy+i.uv*_Head.zw;
            float4 a=tex2D(_Current,uv), b=tex2D(_Alternate1,uv);
            float d=Diff(a,b);
            if(_HasSecond>.5)
            {
                float4 c=tex2D(_Alternate2,uv);
                d=max(d,max(Diff(a,c),Diff(b,c)));
            }
            // Avoid compression noise. Differences between matching outfits
            // and frames identify the baked face, including eyes/mouth.
            float m=d>=.04&&a.a>=.5?1:0;
            return float4(m,m,m,m);
        }
        float At(float2 uv)
        {
            if(any(uv<0)||any(uv>=1))return 0;
            return tex2Dlod(_MainTex,float4(uv,0,0)).r;
        }
        float4 Interior(v2f_img i):SV_Target
        {
            float m=At(i.uv);
            if(m<.5)
            {
                // Recover unchanged pixels between two altered facial
                // features (eyes, highlights, mouth). Never dilate the rim.
                float l=0,r=0,b=0,t=0;
                [unroll] for(int j=1;j<=6;j++)
                {
                    float2 d=float2(j/_Size.x,j/_Size.y);
                    l=max(l,At(i.uv-float2(d.x,0)));r=max(r,At(i.uv+float2(d.x,0)));
                    b=max(b,At(i.uv-float2(0,d.y)));t=max(t,At(i.uv+float2(0,d.y)));
                }
                m=max(l*r,b*t);
            }
            return float4(m,m,m,m);
        }
        float4 Bounds(v2f_img i):SV_Target
        {
            float2 lo=_Size.xy,hi=float2(-1,-1);
            float count=0;
            float coreCount=0;
            // A single tiny 1x1 render target, evaluated once per unique
            // variant and pose. No CPU readback or per-pixel search at draw.
            [loop] for(int y=0;y<64;y++)
            {
                if(y>=_Size.y)break;
                [loop] for(int x=0;x<64;x++)
                {
                    if(x>=_Size.x)break;
                    float2 uv=(float2(x,y)+.5)/_Size.xy;
                    if(_DreamMode>1.5&&tex2Dlod(_DreamAllowed,float4(uv,0,0)).r>.5)coreCount++;
                    if(At(uv)>.5)
                    {
                        lo=min(lo,float2(x,y));hi=max(hi,float2(x,y));count++;
                    }
                }
            }
            float2 span=hi-lo+1;
            // Reject tiny/no differences, and mismatched entire head/cloth
            // variations. In that case the existing stock fallback is used.
            if(_DreamMode>.5&&_DreamMode<1.5&&(count<35||span.x<6||span.y<12))return float4(1,1,0,0);
            // Quarter-view Thief can expose just a narrow, dark strip.
            // A sparse handful of warm speckles is not a usable detected
            // face: prefer the intact portrait in the authenticated stock
            // proxy if the measured mask is fragmented or undersized.
            if(_DreamMode>1.5&&(count<40||span.x<5||span.y<18||
                count<coreCount*.55||count<span.x*span.y*.42))return float4(1,1,0,0);
            if(count<6||span.x<2||span.y<3||count>_Size.x*_Size.y*.62||
                (span.x>=_Size.x-1&&span.y>=_Size.y-1))return float4(1,1,0,0);
            return float4(lo/_Size.xy,(hi+1)/_Size.xy);
        }
        bool DreamWarm(float3 c)
        {
            float l=dot(c,float3(.299,.587,.114));
            return c.r>=c.g+5&&c.g>=c.b+2&&c.r>=c.b+12&&l>13&&l<205;
        }
        bool DreamDark(float3 c)
        {
            float l=dot(c,float3(.299,.587,.114));
            float chroma=max(c.r,max(c.g,c.b))-min(c.r,min(c.g,c.b));
            return l<86&&chroma<48&&c.g<=c.r+12&&c.b<=c.r+15;
        }
        float4 DreamCandidates(v2f_img i):SV_Target
        {
            float4 a=tex2D(_DreamAllowed,i.uv);
            float4 c=tex2D(_Current,_Head.xy+i.uv*_Head.zw);
            float3 rgb=Bytes(c.rgb)*255;
            // The very dark original cheek can be missed by the regular
            // warm threshold. Only accept these weaker warm samples in
            // Thief's validated stock aperture (not its hood rim).
            bool partialWarm=_DreamMode>1.5&&a.r>.5&&rgb.r>=rgb.g+3&&rgb.g>=rgb.b+1&&rgb.r>=rgb.b+7&&
                dot(rgb,float3(.299,.587,.114))>7;
            float m=a.g>.5&&c.a>=.5&&(DreamWarm(rgb)||partialWarm)?1:0;
            return float4(m,m,m,m);
        }
        float4 DreamInterior(v2f_img i):SV_Target
        {
            float4 a=tex2D(_DreamAllowed,i.uv);
            float4 c=tex2D(_Current,_Head.xy+i.uv*_Head.zw);
            if(a.g<.5||c.a<.5)return float4(0,0,0,0);
            float m=At(i.uv);
            if(m<.5&&DreamDark(Bytes(c.rgb)*255))
            {
                // Reconstruct an eye/forehead shadow line from the actual
                // visible warm face on both sides. A one-native-pixel bridge
                // towards the top is allowed only in the verified core.
                float l=0,r=0,b=0,t=0,nearB=0,nearT=0;
                [unroll] for(int j=1;j<=6;j++)
                {
                    float2 d=float2(j/_Size.x,j/_Size.y);
                    l=max(l,At(i.uv-float2(d.x,0)));r=max(r,At(i.uv+float2(d.x,0)));
                    float below=At(i.uv-float2(0,d.y)),above=At(i.uv+float2(0,d.y));
                    b=max(b,below);t=max(t,above);
                    if(j<=3){nearB=max(nearB,below);nearT=max(nearT,above);}
                }
                m=max(l*r,b*t);
                if(a.r>.5)
                {
                    m=max(m,nearB);
                    // Only inside the validated core, bridge dark old facial
                    // details between perpendicular warm neighbors. Keep
                    // the extension/hood boundary on the regular rule.
                    if(_DreamMode>1.5)m=max(m,max(l,r)*max(b,t));
                }
            }
            return float4(m,m,m,m);
        }
        // Preserve the measured mask and its previously computed bounds.
        // Recover only warm pixels contiguous to a facial feature, in a
        // small validated non-equipment region of the original sprite.
        // This is a one-pass operation: added pixels never seed new growth.
        bool VeWarmEdge(float2 uv)
        {
            if(any(uv<0)||any(uv>=1)||tex2D(_VeEdgeAllowed,uv).r<.5)return false;
            float4 source=tex2D(_Current,_Head.xy+uv*_Head.zw);
            float3 c=Bytes(source.rgb)*255;
            float luma=dot(c,float3(.299,.587,.114));
            // Dull warm face residue, not brighter visor highlights.
            return source.a>=.5&&c.r>=c.g+5&&c.g>=c.b+2&&c.r>=c.b+12&&luma>13&&luma<160;
        }
        float4 VeEdgeRepair(v2f_img i):SV_Target
        {
            float m=At(i.uv);
            if(m<.5&&VeWarmEdge(i.uv))
            {
                float2 d=1.0/_Size.xy;
                float l=0,r=0,b=0,t=0;
                // Need direct support along the same row/column and a
                // second adjacent face pixel. The second sample is
                // never taken farther than one row/column from the seed.
                [unroll] for(int j=1;j<=2;j++)
                {
                    float2 vertical=float2(0,j*d.y),horizontal=float2(j*d.x,0);
                    float low=At(i.uv-vertical),high=At(i.uv+vertical);
                    // Never jump over a protected/cool rim to a brown
                    // pixel on the other side of a one-pixel gap.
                    if(j==1||VeWarmEdge(i.uv-float2(0,d.y)))
                        b=max(b,low*max(At(i.uv-vertical+float2(d.x,0)),At(i.uv-vertical-float2(d.x,0))));
                    if(j==1||VeWarmEdge(i.uv+float2(0,d.y)))
                        t=max(t,high*max(At(i.uv+vertical+float2(d.x,0)),At(i.uv+vertical-float2(d.x,0))));
                    if(j==1)
                    {
                        float left=At(i.uv-horizontal),right=At(i.uv+horizontal);
                        l=max(l,left*max(At(i.uv-horizontal+float2(0,d.y)),At(i.uv-horizontal-float2(0,d.y))));
                        r=max(r,right*max(At(i.uv+horizontal+float2(0,d.y)),At(i.uv+horizontal-float2(0,d.y))));
                    }
                }
                m=max(max(l,r),max(b,t));
            }
            return float4(m,m,m,m);
        }
        ENDCG
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment Different
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment Interior
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment Bounds
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment DreamCandidates
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment DreamInterior
            ENDCG
        }
        Pass
        {
            Name "VE_EDGE_REPAIR"
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment VeEdgeRepair
            ENDCG
        }
    }
    Fallback Off
}
