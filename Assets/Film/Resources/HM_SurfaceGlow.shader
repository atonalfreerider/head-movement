// Surface glow of the film's POV shots (owner 2026-12-11: "a similar, very well fit illumination effect on the anatomical parts ... not the big
// bubble, low-polygon look"). Draws the dancer's own 10,475-vertex SMPL-X body (skinned) additively, lit ONLY where the skin weights say the named
// anatomical region is: a soft fill, a bright fresnel rim that follows the silhouette, a band of light that travels up the region, fine
// sparkle and thin contour lines that drift along the limb. Smooth because the region weight is the mesh's own blended bone weights.
// The Gaussian splats are never shown in a POV; this only adds light on the real video.
Shader "HeadMovement/SurfaceGlow"
{
    Properties
    {
        _Col ("Colour", Color) = (1, 0.6, 0.2, 1)
        _Strength ("Strength", Float) = 1
        _Band ("Band centre 0..1", Float) = 0.5
        _BandW ("Band width", Float) = 0.25
        _Y0 ("Region y min", Float) = 0
        _Y1 ("Region y max", Float) = 1
        _T ("Time", Float) = 0
    }
    SubShader
    {
        Tags { "RenderType" = "Transparent" "Queue" = "Transparent+20" "RenderPipeline" = "UniversalPipeline" }
        Pass
        {
            Name "SurfaceGlow"
            Tags { "LightMode" = "UniversalForward" }
            Cull Back
            ZWrite Off
            ZTest LEqual
            Blend One One
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            float _JW[64];
            float4 _Col;
            float _Strength, _Band, _BandW, _Y0, _Y1, _T;
            struct A { float3 pos : POSITION; float3 nrm : NORMAL; float4 idx : TEXCOORD2; float4 wgt : TEXCOORD3; float2 ry : TEXCOORD4; };
            struct V { float4 pos : SV_POSITION; float3 wp : TEXCOORD0; float3 wn : TEXCOORD1; float w : TEXCOORD2; float ry : TEXCOORD3; };
            V vert(A a)
            {
                V o;
                o.wp = TransformObjectToWorld(a.pos);
                o.wn = TransformObjectToWorldNormal(a.nrm);
                o.pos = TransformWorldToHClip(o.wp);
                float w = 0;
                [unroll] for (int k = 0; k < 4; k++) w += a.wgt[k] * _JW[(int)(a.idx[k] + 0.5)];
                o.w = w;
                o.ry = a.ry.x;
                return o;
            }
            float hash31(float3 p)
            {
                p = frac(p * 0.1031);
                p += dot(p, p.zyx + 31.32);
                return frac((p.x + p.y) * p.z);
            }
            float vnoise(float3 p)
            {
                float3 i = floor(p), f = frac(p);
                f = f * f * (3 - 2 * f);
                float n000 = hash31(i), n100 = hash31(i + float3(1, 0, 0)), n010 = hash31(i + float3(0, 1, 0)), n110 = hash31(i + float3(1, 1, 0));
                float n001 = hash31(i + float3(0, 0, 1)), n101 = hash31(i + float3(1, 0, 1)), n011 = hash31(i + float3(0, 1, 1)), n111 = hash31(i + float3(1, 1, 1));
                return lerp(lerp(lerp(n000, n100, f.x), lerp(n010, n110, f.x), f.y), lerp(lerp(n001, n101, f.x), lerp(n011, n111, f.x), f.y), f.z);
            }
            half4 frag(V i) : SV_Target
            {
                float region = smoothstep(0.04, 0.80, i.w);
                if (region <= 0.001) return 0;
                float3 n = normalize(i.wn);
                float3 v = normalize(_WorldSpaceCameraPos - i.wp);
                float nv = saturate(dot(n, v));
                float rim = pow(1.0 - nv, 2.4);
                float fill = 0.16 + 0.22 * pow(nv, 0.6);
                // a travelling band of light up the region (rest-pose height inside the region's own range)
                float u = saturate((i.ry - _Y0) / max(_Y1 - _Y0, 1e-3));
                float d = (u - _Band) / max(_BandW, 0.02);
                float band = exp(-d * d);
                // flowing energy: slow noise along the body, thin drifting contour lines
                float flow = vnoise(i.wp * 9.0 + float3(0, -_T * 0.9, 0));
                float lines = smoothstep(0.80, 1.0, 0.5 + 0.5 * sin((i.ry * 55.0) - _T * 2.4 + flow * 3.0));
                float sp = step(0.985, hash31(floor(i.wp * 140.0) + floor(_T * 9.0)));
                float e = fill * (0.7 + 0.6 * flow) + rim * 1.15 + band * (0.45 + 0.9 * rim) + lines * (0.10 + 0.25 * rim) + sp * 0.9;
                e *= region * _Strength;
                float3 c = _Col.rgb * e;
                c += saturate(e - 1.1) * 0.30;   // the hottest points burn toward white
                return half4(c, 1);
            }
            ENDHLSL
        }
    }
}
