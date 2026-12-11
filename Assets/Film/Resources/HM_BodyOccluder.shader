// Depth-only body occluder of the film's POV shots (owner 2026-12-11: "occlude the arm poses if they are getting occluded by a body"; the Gaussian
// splats stay hidden in a POV, but the dancers' bodies still hide the skeleton lines that run BEHIND them). Draws no colour, writes depth, pushed
// `_Push` metres away from the camera so a line inside the body's own surface (a spine, a forearm) stays visible and only a line that is clearly
// behind a body (an arm round her back, seen from the front) is hidden. Queue Geometry-10: before the skeleton lines.
Shader "HeadMovement/BodyOccluder"
{
    Properties { _Push ("Push away from the camera (m)", Float) = 0.14 }
    SubShader
    {
        Tags { "RenderType" = "Opaque" "Queue" = "Geometry-10" "RenderPipeline" = "UniversalPipeline" }
        Pass
        {
            Name "BodyOccluder"
            Tags { "LightMode" = "UniversalForward" }
            Cull Off
            ZWrite On
            ZTest LEqual
            ColorMask 0
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            CBUFFER_START(UnityPerMaterial)
                float _Push;
            CBUFFER_END
            struct A { float3 pos : POSITION; };
            struct V { float4 pos : SV_POSITION; };
            V vert(A a)
            {
                V o;
                float3 pw = TransformObjectToWorld(a.pos);
                float3 d = pw - _WorldSpaceCameraPos;
                pw += d / max(length(d), 1e-4) * _Push;
                o.pos = TransformWorldToHClip(pw);
                return o;
            }
            half4 frag(V i) : SV_Target { return 0; }
            ENDHLSL
        }
    }
}
