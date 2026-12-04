// Fills the depth-occlusion cutout of an object with the Passthrough Camera API image. Driven by PcaCutoutFill.
//
// Used as an extra (last) material on the occluded object, so it runs after Meta's occlusion shader on the same
// geometry. The occlusion shader writes premultiplied colour with alpha = how visible the object is (0 where your
// hand covers it). This pass blends the camera image UNDER that (result = camera * (1 - frame alpha) + frame),
// so it only shows where the object was occluded. Elsewhere the system passthrough stays.
//
// Colour: camera images use Rec.709/sRGB primaries, but the app tells the compositor its colours are in another
// gamut (OVRManager default: P3). _QdcsColourMatrix converts linear Rec.709 to that gamut, so the camera image is
// not shown over-saturated. (The texture is sRGB, so sampling already returns linear values.)
//
// Projection is the same as scene 3: the eye ray through each pixel meets a plane at an adjustable distance
// in front of the head, and that point is projected into the camera image (MRUK WorldToViewportPoint() maths).
Shader "QuestDepthColourSync/PcaCutoutFill"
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
            "RenderType" = "Opaque"
            "Queue" = "AlphaTest+50" // after the occluded object's own pass
            "RenderPipeline" = "UniversalPipeline"
            "IgnoreProjector" = "True"
        }

        Pass
        {
            Name "PcaCutoutFill"
            Tags { "LightMode" = "UniversalForward" }

            ZWrite Off
            ZTest LEqual
            Offset -1, -1 // same geometry as the object's own pass: make sure it passes the depth test
            Cull Back
            Blend OneMinusDstAlpha One, OneMinusDstAlpha One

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

            float4 _QdcsPlanePoint;  // xyz: a point on the projection plane (world)
            float4 _QdcsPlaneNormal; // xyz: plane normal, pointing away from the head (world)
            float _QdcsFillEnabled;
            float _QdcsGreyscale;
            float4x4 _QdcsColourMatrix; // linear Rec.709 -> app colour gamut (upper-left 3x3), identity if off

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
                if (_QdcsFillEnabled < 0.5)
                    discard;

                bool useRight = _PcaUseRight > 0.5 && QDCS_EYE_INDEX == 1;
                if (!useRight && _PcaHasL < 0.5)
                    discard;

                // Where this eye's ray through the pixel meets the projection plane.
                float3 eye = GetCameraPositionWS();
                float3 direction = normalize(input.positionWS - eye);
                float denominator = dot(direction, _QdcsPlaneNormal.xyz);
                if (denominator <= 1e-4)
                    discard;
                float t = dot(_QdcsPlanePoint.xyz - eye, _QdcsPlaneNormal.xyz) / denominator;
                if (t <= 0.0)
                    discard;
                float3 pointOnPlane = eye + direction * t;

                // if/else rather than ?: because HLSL may evaluate both branches of ?:, and both write uv.
                float2 uv;
                bool inside;
                if (useRight)
                    inside = ProjectToCamera(pointOnPlane, _PcaWorldToCamR, _PcaIntrinsicsR, _PcaCropR, uv);
                else
                    inside = ProjectToCamera(pointOnPlane, _PcaWorldToCamL, _PcaIntrinsicsL, _PcaCropL, uv);
                if (!inside)
                    discard;

                float2 textureUV = float2(uv.x, _PcaFlipV > 0.5 ? 1.0 - uv.y : uv.y);
                half3 rgb;
                if (useRight)
                    rgb = SAMPLE_TEXTURE2D_LOD(_PcaTexR, sampler_PcaTexR, textureUV, 0).rgb;
                else
                    rgb = SAMPLE_TEXTURE2D_LOD(_PcaTexL, sampler_PcaTexL, textureUV, 0).rgb;
                if (_QdcsGreyscale > 0.5)
                    rgb = dot(rgb, half3(0.2126, 0.7152, 0.0722)).xxx; // Rec.709 luminance (linear)
                rgb = mul((float3x3)_QdcsColourMatrix, (float3)rgb);
                return half4(rgb, 1.0); // premultiplied, opaque; the blend puts it under the object
            }
            ENDHLSL
        }
    }
}
