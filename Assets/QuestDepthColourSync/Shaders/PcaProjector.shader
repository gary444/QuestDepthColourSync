// Projects the Passthrough Camera API image onto a surface, in greyscale, in alternating bands, so the system
// passthrough shows through the gaps. Driven by PcaOverlay, which sets the camera pose and intrinsics each frame.
//
// Projection matches MRUK's PassthroughCameraAccess.WorldToViewportPoint():
//   p_cam  = inverse(cameraPose) * p_world                      (x right, y up, z forward)
//   sensor = p_cam.xy / p_cam.z * focalLength + principalPoint  (principal point y mirrored to bottom-up)
//   uv     = (sensor - crop.xy) / crop.zw                       (crop = sensor region of the current resolution)
Shader "QuestDepthColourSync/PcaProjector"
{
    Properties
    {
        [NoScaleOffset] _PcaTexL ("Camera texture (left)", 2D) = "black" {}
        [NoScaleOffset] _PcaTexR ("Camera texture (right)", 2D) = "black" {}
        _BandCount ("Band count", Float) = 12
        _Opacity ("Opacity", Range(0, 1)) = 1
        _Tint ("Tint", Color) = (1, 1, 1, 1)
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Transparent"
            "Queue" = "Transparent-1" // before UI, so the panels stay readable
            "RenderPipeline" = "UniversalPipeline"
            "IgnoreProjector" = "True"
        }

        Pass
        {
            Name "PcaProjector"
            Tags { "LightMode" = "UniversalForward" }

            ZWrite Off
            ZTest Always // draw over the cube, so its occlusion cutout is visible only in the gaps
            Cull Off
            Blend SrcAlpha OneMinusSrcAlpha, One OneMinusSrcAlpha

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            #if defined(UNITY_STEREO_INSTANCING_ENABLED) || defined(UNITY_STEREO_MULTIVIEW_ENABLED)
                #define QDCS_EYE_INDEX unity_StereoEyeIndex
            #else
                #define QDCS_EYE_INDEX 0
            #endif

            TEXTURE2D(_PcaTexL);
            SAMPLER(sampler_PcaTexL);
            TEXTURE2D(_PcaTexR);
            SAMPLER(sampler_PcaTexR);

            float _BandCount;
            float _Opacity;
            float4 _Tint;

            float4x4 _PcaWorldToCamL;
            float4x4 _PcaWorldToCamR;
            float4 _PcaIntrinsicsL; // focal length x, y; principal point x, y (bottom-up), sensor pixels
            float4 _PcaIntrinsicsR;
            float4 _PcaCropL;       // crop region x, y, width, height, sensor pixels
            float4 _PcaCropR;
            float _PcaHasL;         // 1 if the left camera has an image
            float _PcaUseRight;     // 1: right eye uses the right camera; 0: both eyes use the left camera
            float _PcaHorizontalBands;
            float _PcaFlipV;

            struct Attributes
            {
                float4 positionOS : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings Vert(Attributes input)
            {
                Varyings output = (Varyings)0;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                output.positionWS = TransformObjectToWorld(input.positionOS.xyz);
                output.positionCS = TransformWorldToHClip(output.positionWS);
                return output;
            }

            bool ProjectToCamera(float3 positionWS, float4x4 worldToCam, float4 intrinsics, float4 crop, out float2 uv)
            {
                float3 p = mul(worldToCam, float4(positionWS, 1.0)).xyz;
                uv = float2(0, 0);
                if (p.z <= 1e-4)
                    return false;
                float2 sensor = p.xy / p.z * intrinsics.xy + intrinsics.zw;
                uv = (sensor - crop.xy) / crop.zw;
                return all(uv >= 0.0) && all(uv <= 1.0);
            }

            half4 Frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                bool useRight = _PcaUseRight > 0.5 && QDCS_EYE_INDEX == 1;
                if (!useRight && _PcaHasL < 0.5)
                    discard;

                // if/else rather than ?: because HLSL may evaluate both branches of ?:, and both write uv.
                float2 uv;
                bool inside;
                if (useRight)
                    inside = ProjectToCamera(input.positionWS, _PcaWorldToCamR, _PcaIntrinsicsR, _PcaCropR, uv);
                else
                    inside = ProjectToCamera(input.positionWS, _PcaWorldToCamL, _PcaIntrinsicsL, _PcaCropL, uv);
                if (!inside)
                    discard;

                // Bands in camera-image space, so they sit at the surface's depth in both eyes.
                float bandCoordinate = _PcaHorizontalBands > 0.5 ? uv.y : uv.x;
                if (frac(bandCoordinate * _BandCount * 0.5) < 0.5)
                    discard;

                float2 textureUV = float2(uv.x, _PcaFlipV > 0.5 ? 1.0 - uv.y : uv.y);
                half3 rgb;
                if (useRight)
                    rgb = SAMPLE_TEXTURE2D_LOD(_PcaTexR, sampler_PcaTexR, textureUV, 0).rgb;
                else
                    rgb = SAMPLE_TEXTURE2D_LOD(_PcaTexL, sampler_PcaTexL, textureUV, 0).rgb;
                half luminance = dot(rgb, half3(0.299, 0.587, 0.114));
                return half4(luminance * _Tint.rgb, _Opacity);
            }
            ENDHLSL
        }
    }
}
