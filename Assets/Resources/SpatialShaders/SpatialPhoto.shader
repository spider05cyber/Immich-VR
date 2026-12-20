// Sharp, depth-displaced spatial photo.
//
// The mesh is a FLAT grid over the photo's rect (see SpatialPhotoRenderer).
// The vertex stage reads the depth map and pushes each vertex along the ray
// from a virtual eye point through that vertex, so from the eye the picture
// looks unchanged and the depth shows up as parallax when the head moves.
// Doing this on the GPU means _DepthAmount can be animated every frame (the
// "come to life" effect) without rebuilding anything.
//
// Edges:
// - Depth tapers to zero near the border (_EdgeTaper) so the photo's edge
//   stays on the window plane, exactly where the blurred surround starts —
//   no gap or seam between them.
// - Colour blends into the blurred copy of the photo near the border
//   (_EdgeFeather), matching the surround's colour, so the sharp photo
//   dissolves into the soft surround like visionOS spatial photos.
//
// Depth Anything gives INVERSE depth: bigger value = closer = toward the eye.
// Written for URP; single-pass instanced stereo safe for Quest.
Shader "Immich/SpatialPhoto"
{
    Properties
    {
        _MainTex ("Photo", 2D) = "white" {}
        _DepthTex ("Depth (inverse, bigger = closer)", 2D) = "gray" {}
        _BlurTex ("Blurred Photo (edge blend)", 2D) = "black" {}
        _DepthAmount ("Depth Amount", Range(0, 1)) = 1
        _DepthRange ("Depth Range (object units, signed)", Float) = 0.1
        _EyePosOS ("Virtual Eye (object space)", Vector) = (0, 0, -1, 0)
        _Aspect ("Photo Width / Height", Float) = 1
        _EdgeTaper ("Edge Depth Taper (photo heights)", Range(0.001, 0.5)) = 0.08
        _EdgeFeather ("Edge Colour Feather (photo heights)", Range(0.001, 0.5)) = 0.04
        _BlurBrightness ("Blur Brightness (match surround)", Range(0, 1.5)) = 0.9
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque"
            "Queue" = "Geometry"
            "RenderPipeline" = "UniversalPipeline"
        }

        Pass
        {
            Name "Unlit"

            Cull Off
            ZWrite On
            ZTest LEqual

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_MainTex);  SAMPLER(sampler_MainTex);
            TEXTURE2D(_DepthTex); SAMPLER(sampler_DepthTex);
            TEXTURE2D(_BlurTex);  SAMPLER(sampler_BlurTex);

            CBUFFER_START(UnityPerMaterial)
                float4 _MainTex_ST;
                float _DepthAmount;
                float _DepthRange;
                float4 _EyePosOS;
                float _Aspect;
                float _EdgeTaper;
                float _EdgeFeather;
                float _BlurBrightness;
            CBUFFER_END

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            // Distance to the nearest photo edge, measured in photo HEIGHTS so
            // the taper/feather is the same physical width on all four sides.
            float EdgeDistance(float2 uv)
            {
                float dx = min(uv.x, 1.0 - uv.x) * _Aspect;
                float dy = min(uv.y, 1.0 - uv.y);
                return min(dx, dy);
            }

            Varyings vert(Attributes IN)
            {
                Varyings OUT;
                UNITY_SETUP_INSTANCE_ID(IN);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);

                float3 flat = IN.positionOS.xyz;
                float depth01 = SAMPLE_TEXTURE2D_LOD(_DepthTex, sampler_DepthTex, IN.uv, 0).r;
                float taper = smoothstep(0.0, _EdgeTaper, EdgeDistance(IN.uv));

                // Mid-depth (0.5) stays on the plane; closer moves toward the eye.
                float push = (depth01 - 0.5) * _DepthRange * _DepthAmount * taper;
                float3 rayDir = normalize(flat - _EyePosOS.xyz);

                OUT.positionCS = TransformObjectToHClip(flat - rayDir * push);
                OUT.uv = IN.uv;
                return OUT;
            }

            half4 frag(Varyings IN) : SV_Target
            {
                half3 photo = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, IN.uv).rgb;
                half3 blur = SAMPLE_TEXTURE2D(_BlurTex, sampler_BlurTex, IN.uv).rgb * _BlurBrightness;

                half edge = smoothstep(0.0h, (half)_EdgeFeather, (half)EdgeDistance(IN.uv));
                return half4(lerp(blur, photo, edge), 1.0h);
            }
            ENDHLSL
        }
    }
}
