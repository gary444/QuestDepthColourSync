// Replaces the system passthrough with the Passthrough Camera API image, reprojected through Meta's environment
// depth. Driven by PcaBackground.
//
// Geometry: a grid mesh whose vertices are the depth image's pixels. Each vertex reads its depth and is
// un-projected to world space with the inverse of the depth manager's reprojection matrix (left depth view), so
// the mesh follows the real surfaces, including your hand. Optionally all vertices are put at one fixed distance
// instead (flat surface), to show what depth adds.
//
// Colour: each surface point is projected into the camera at the image's capture pose (same maths as MRUK's
// PassthroughCameraAccess.WorldToViewportPoint()) and the camera image is sampled there.
//
// Compositing: drawn after opaque geometry and blended UNDER what is already in the frame
// (result = camera * (1 - frame alpha) + frame), the way the compositor puts passthrough under the app.
// Where the occlusion shader made the cube transparent (your hand), the camera image shows through.
Shader "QuestDepthColourSync/PcaBackground"
{
    Properties
    {
        [NoScaleOffset] _PcaTexL ("Camera texture (left)", 2D) = "black" {}
        [NoScaleOffset] _PcaTexR ("Camera texture (right)", 2D) = "black" {}
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Transparent"
            "Queue" = "AlphaTest+50" // after all opaque geometry (the cube), before transparent UI
            "RenderPipeline" = "UniversalPipeline"
            "IgnoreProjector" = "True"
        }

        Pass
        {
            Name "PcaBackground"
            Tags { "LightMode" = "UniversalForward" }

            ZWrite Off
            ZTest Always
            Cull Off
            Blend OneMinusDstAlpha One, OneMinusDstAlpha One

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #pragma target 3.5

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            #if defined(UNITY_STEREO_INSTANCING_ENABLED) || defined(UNITY_STEREO_MULTIVIEW_ENABLED)
                #define QDCS_EYE_INDEX unity_StereoEyeIndex
            #else
                #define QDCS_EYE_INDEX 0
            #endif

            // Set globally by Meta's EnvironmentDepthManager.
            TEXTURE2D_X_FLOAT(_EnvironmentDepthTexture);
            SAMPLER(sampler_EnvironmentDepthTexture);
            float4 _EnvironmentDepthZBufferParams;

            // Set by PcaBackground.
            float4x4 _QdcsDepthClipToWorld; // inverse of _EnvironmentDepthReprojectionMatrices[0]
            float _QdcsFlat;                // 1: all vertices at _QdcsFlatDistance
            float _QdcsFlatDistance;
            float _QdcsCutEdges;            // 1: drop triangles that span a depth jump
            float _QdcsEdgeRatio;           // depth ratio between neighbours that counts as a jump
            float _QdcsGridStep;            // grid spacing in depth-texture UV
            float _QdcsMaxDistance;

            TEXTURE2D(_PcaTexL);
            SAMPLER(sampler_PcaTexL);
            TEXTURE2D(_PcaTexR);
            SAMPLER(sampler_PcaTexR);
            float4x4 _PcaWorldToCamL;
            float4x4 _PcaWorldToCamR;
            float4 _PcaIntrinsicsL; // focal length x, y; principal point x, y (bottom-up), sensor pixels
            float4 _PcaIntrinsicsR;
            float4 _PcaCropL;       // crop region x, y, width, height, sensor pixels
            float4 _PcaCropR;
            float _PcaHasL;
            float _PcaUseRight;     // 1: right eye uses the right camera
            float _PcaFlipV;

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv : TEXCOORD0; // depth-texture UV of this grid vertex
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float edge : TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            // Depth of the LEFT depth view (slice 0) for both eyes: the mesh is world geometry, seen by both eyes.
            float SampleDepthNdc(float2 uv)
            {
                #if defined(USE_TEXTURE2D_X_AS_ARRAY)
                    float depth = SAMPLE_TEXTURE2D_ARRAY_LOD(_EnvironmentDepthTexture, sampler_EnvironmentDepthTexture, uv, 0, 0).r;
                #else
                    float depth = SAMPLE_TEXTURE2D_LOD(_EnvironmentDepthTexture, sampler_EnvironmentDepthTexture, uv, 0).r;
                #endif
                return depth * 2.0 - 1.0;
            }

            // Same conversion as Meta's SampleEnvironmentDepthLinear(); NDC 1 means "no depth" (far).
            float NdcToLinear(float ndc)
            {
                if (ndc >= 0.99999)
                    return _QdcsMaxDistance;
                return min(_EnvironmentDepthZBufferParams.x / (ndc + _EnvironmentDepthZBufferParams.y), _QdcsMaxDistance);
            }

            float LinearToNdc(float linearDepth)
            {
                return _EnvironmentDepthZBufferParams.x / linearDepth - _EnvironmentDepthZBufferParams.y;
            }

            Varyings Vert(Attributes input)
            {
                Varyings output = (Varyings)0;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);

                float2 uv = input.uv;
                float linearDepth = NdcToLinear(SampleDepthNdc(uv));

                float edge = 0.0;
                if (_QdcsCutEdges > 0.5)
                {
                    float2 dx = float2(_QdcsGridStep, 0.0);
                    float2 dy = float2(0.0, _QdcsGridStep);
                    float d1 = NdcToLinear(SampleDepthNdc(uv + dx));
                    float d2 = NdcToLinear(SampleDepthNdc(uv - dx));
                    float d3 = NdcToLinear(SampleDepthNdc(uv + dy));
                    float d4 = NdcToLinear(SampleDepthNdc(uv - dy));
                    float nearest = min(linearDepth, min(min(d1, d2), min(d3, d4)));
                    float farthest = max(linearDepth, max(max(d1, d2), max(d3, d4)));
                    edge = farthest > nearest * _QdcsEdgeRatio ? 1.0 : 0.0;
                }

                if (_QdcsFlat > 0.5)
                    linearDepth = _QdcsFlatDistance;
                linearDepth = clamp(linearDepth, 0.1, _QdcsMaxDistance);

                // Depth-view clip space -> world, exactly inverting Meta's reprojection (uv = ndc.xy * 0.5 + 0.5).
                float4 clip = float4(uv * 2.0 - 1.0, LinearToNdc(linearDepth), 1.0);
                float4 world = mul(_QdcsDepthClipToWorld, clip);
                output.positionWS = world.xyz / world.w;
                output.positionCS = TransformWorldToHClip(output.positionWS);
                output.edge = edge;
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
                if (input.edge > 0.001)
                    discard;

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
                    discard; // outside the camera's field of view: stays black

                float2 textureUV = float2(uv.x, _PcaFlipV > 0.5 ? 1.0 - uv.y : uv.y);
                half3 rgb;
                if (useRight)
                    rgb = SAMPLE_TEXTURE2D_LOD(_PcaTexR, sampler_PcaTexR, textureUV, 0).rgb;
                else
                    rgb = SAMPLE_TEXTURE2D_LOD(_PcaTexL, sampler_PcaTexL, textureUV, 0).rgb;
                return half4(rgb, 1.0); // premultiplied, opaque; the blend puts it under the existing frame
            }
            ENDHLSL
        }
    }
}
