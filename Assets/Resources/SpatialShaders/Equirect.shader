// Shows an equirectangular (2:1) 360 panorama by DIRECTION, not by mesh UV.
//
// For every pixel: direction = pixel's world position - _PanoOrigin (the
// viewer's head centre), rotated into panorama space with _WorldToPano, then
// converted to longitude/latitude -> UV. That means:
// - On a flat quad (the viewer window) it acts as a portal: you see the part
//   of the panorama in the direction you're looking through the window.
// - On a big sphere around the head it is the full immersive view.
// Both show exactly the same picture for the same direction, so the window
// can open out into the sphere with no visible jump.
//
// _ConeAngle / _ConeFeather (radians) reveal only a soft-edged circle around
// _CenterDir — grown from the window's size to the whole sphere to animate
// the transition into immersive.
//
// The longitude wraps at the back of the sphere; gradients are corrected
// there so mipmapping doesn't show a seam. Uses _PanoOrigin (one point for
// both eyes) rather than each eye's camera position: a 360 photo has no
// depth, so both eyes should see the same direction.
Shader "Immich/Equirect"
{
    Properties
    {
        _MainTex ("Panorama (equirectangular)", 2D) = "black" {}
        _Opacity ("Opacity", Range(0, 1)) = 1
        _Brightness ("Brightness", Range(0, 1.5)) = 1
        _ConeAngle ("Reveal Cone Angle (radians)", Float) = 4
        _ConeFeather ("Reveal Cone Feather (radians)", Float) = 0.25
        _CenterDir ("Reveal Centre Direction (world)", Vector) = (0, 0, 1, 0)
        _PanoOrigin ("Panorama Origin (world)", Vector) = (0, 0, 0, 0)
        _RectSize ("Rounded Rect Size (local units; 0 = off)", Vector) = (0, 0, 0, 0)
        _CornerRadius ("Rounded Rect Corner Radius (local units)", Float) = 0
        [Enum(Off, 0, On, 1)] _ZWrite ("ZWrite", Float) = 0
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
            ZWrite [_ZWrite]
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
                half _Brightness;
                float _ConeAngle;
                float _ConeFeather;
                float4 _CenterDir;
                float4 _PanoOrigin;
                float4 _RectSize;
                float _CornerRadius;
                float _ZWrite;
            CBUFFER_END

            // World -> panorama-space rotation (set from C#, not per material
            // property block, so it isn't in the CBUFFER).
            float4x4 _WorldToPano;

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv : TEXCOORD0; // portal quad only: 0..1 across the window
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float2 uv : TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            // PI and TWO_PI come from URP's Core.hlsl (Macros.hlsl).

            Varyings vert(Attributes IN)
            {
                Varyings OUT;
                UNITY_SETUP_INSTANCE_ID(IN);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);

                OUT.positionWS = TransformObjectToWorld(IN.positionOS.xyz);
                OUT.positionCS = TransformWorldToHClip(OUT.positionWS);
                OUT.uv = IN.uv;
                return OUT;
            }

            half4 frag(Varyings IN) : SV_Target
            {
                float3 dirWS = normalize(IN.positionWS - _PanoOrigin.xyz);
                float3 d = mul((float3x3)_WorldToPano, dirWS);

                // Longitude 0 = straight ahead (image centre), +x = right.
                float lon = atan2(d.x, d.z);
                float lat = asin(clamp(d.y, -1.0, 1.0));
                float2 uv = float2(0.5 + lon / TWO_PI, 0.5 + lat / PI);

                // Fix the mip gradient across the wrap at the back (u 1 -> 0).
                float2 dx = ddx(uv);
                float2 dy = ddy(uv);
                dx.x -= round(dx.x);
                dy.x -= round(dy.x);

                half3 color = SAMPLE_TEXTURE2D_GRAD(_MainTex, sampler_MainTex, uv, dx, dy).rgb * _Brightness;

                // Soft circular reveal around _CenterDir.
                float angle = acos(clamp(dot(dirWS, normalize(_CenterDir.xyz)), -1.0, 1.0));
                half reveal = 1.0h - (half)smoothstep(_ConeAngle, _ConeAngle + _ConeFeather, angle);

                // Rounded corners (portal only), matching the viewer window's
                // mask: signed distance to a rounded rectangle, anti-aliased.
                if (_RectSize.x > 0.0)
                {
                    float2 halfSize = _RectSize.xy * 0.5;
                    float radius = min(_CornerRadius, min(halfSize.x, halfSize.y));
                    float2 p = (IN.uv - 0.5) * _RectSize.xy;
                    float2 q = abs(p) - (halfSize - radius);
                    float dist = length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - radius;
                    float aa = max(fwidth(dist), 1e-4);
                    clip(aa - dist);                       // drop pixels outside the corner
                    reveal *= (half)saturate(-dist / aa + 0.5);
                }

                return half4(color, reveal * _Opacity);
            }
            ENDHLSL
        }
    }
}
