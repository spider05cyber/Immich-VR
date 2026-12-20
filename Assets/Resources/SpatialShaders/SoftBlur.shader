// One-direction 9-tap Gaussian blur, used by BlurredSurroundGenerator via
// Graphics.Blit to build the soft surround texture once per photo.
// Run it horizontally then vertically (separable), a few times with growing
// spread, for a wide, smooth blur with no blocky/pixel steps when the
// texture is stretched across the immersive surround.
//
// Plain UnityCG blit shader: Graphics.Blit works the same in URP.
Shader "Hidden/Immich/SoftBlur"
{
    Properties
    {
        _MainTex ("Source", 2D) = "white" {}
    }

    SubShader
    {
        Cull Off
        ZWrite Off
        ZTest Always

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_TexelSize;
            // xy = blur direction in texels (e.g. (spread, 0) or (0, spread)).
            float4 _BlurDirection;

            fixed4 frag(v2f_img i) : SV_Target
            {
                float2 stepUv = _BlurDirection.xy * _MainTex_TexelSize.xy;

                // Gaussian weights for offsets 0..4 (sigma ~ 2), sum = 1.
                const float w0 = 0.2270270270;
                const float w1 = 0.1945945946;
                const float w2 = 0.1216216216;
                const float w3 = 0.0540540541;
                const float w4 = 0.0162162162;

                fixed4 c = tex2D(_MainTex, i.uv) * w0;
                c += (tex2D(_MainTex, i.uv + stepUv * 1.0) + tex2D(_MainTex, i.uv - stepUv * 1.0)) * w1;
                c += (tex2D(_MainTex, i.uv + stepUv * 2.0) + tex2D(_MainTex, i.uv - stepUv * 2.0)) * w2;
                c += (tex2D(_MainTex, i.uv + stepUv * 3.0) + tex2D(_MainTex, i.uv - stepUv * 3.0)) * w3;
                c += (tex2D(_MainTex, i.uv + stepUv * 4.0) + tex2D(_MainTex, i.uv - stepUv * 4.0)) * w4;
                return c;
            }
            ENDCG
        }
    }
}
