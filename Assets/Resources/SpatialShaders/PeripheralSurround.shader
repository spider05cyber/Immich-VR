// Soft, unlit, transparent surround for the spatial photo. Alpha fades from
// fully opaque at the seam with the sharp photo (ring = 0) to nothing at the
// outer edge (ring = 1), so the blurred surround dissolves instead of
// stopping at a hard border. _Opacity is the overall master knob that
// immersion progress drives later.
//
// Written for URP (single-pass instanced stereo safe for Quest).
Shader "Immich/PeripheralSurround"
{
    Properties
    {
        _MainTex ("Blurred Surround", 2D) = "white" {}
        _Opacity ("Overall Opacity", Range(0, 1)) = 1
        _FadeStart ("Fade Start (0 = right at the photo edge)", Range(0, 1)) = 0.1
        _FadePower ("Fade Falloff Power", Range(0.5, 4)) = 1.6
        _Brightness ("Brightness", Range(0, 1.5)) = 0.9
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Transparent"
            "Queue" = "Transparent"
            "RenderPipeline" = "UniversalPipeline"
        }

        Pass
        {
            Name "Unlit"

            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            Cull Off

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);

            CBUFFER_START(UnityPerMaterial)
                float4 _MainTex_ST;
                half _Opacity;
                half _FadeStart;
                half _FadePower;
                half _Brightness;
            CBUFFER_END

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv : TEXCOORD0;
                float2 ring : TEXCOORD1; // x = 0 at the photo edge .. 1 at the outer edge
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                half ring : TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings vert(Attributes IN)
            {
                Varyings OUT;
                UNITY_SETUP_INSTANCE_ID(IN);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);

                OUT.positionCS = TransformObjectToHClip(IN.positionOS.xyz);
                OUT.uv = TRANSFORM_TEX(IN.uv, _MainTex);
                OUT.ring = IN.ring.x;
                return OUT;
            }

            half4 frag(Varyings IN) : SV_Target
            {
                half3 color = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, IN.uv).rgb * _Brightness;

                // Tiny screen-space dither (interleaved gradient noise) breaks
                // up 8-bit banding in the large, soft immersive gradients.
                float noise = frac(52.9829189 * frac(dot(IN.positionCS.xy, float2(0.06711056, 0.00583715))));
                color += (half)((noise - 0.5) / 255.0);

                half fade = 1.0h - smoothstep(_FadeStart, 1.0h, IN.ring);
                fade = pow(saturate(fade), _FadePower);

                return half4(color, fade * _Opacity);
            }
            ENDHLSL
        }
    }
}
