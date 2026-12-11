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
// Projection, two modes (_QdcsUseDepth):
// - Depth (default): per-pixel reprojection through the environment depth image. The pixel's point on the cube is
//   projected into the depth image with the same matrix Meta's occlusion shader uses, so it reads the same depth
//   texel that decided the cutout. The real surface lies on the depth camera's ray through the cube point, at the
//   depth read there; that world point is projected into the camera image (MRUK WorldToViewportPoint() maths).
//   Right for every distance, and for the background showing through soft edges.
// - Plane: as scene 3, the eye ray through each pixel meets a plane at an adjustable distance in front of the head.
//   Exact only at that distance.
// The point is projected into the camera image with a pinhole model plus optional lens distortion (_PcaRadial*,
// _PcaTangential*; see ProjectToCamera). MRUK's intrinsics include no distortion.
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
            float _QdcsDisplayMode;  // 0 colour, 1 greyscale, 2 distance bands (10 cm, from the eye)
            float _QdcsUseDepth;     // 1: per-pixel depth reprojection, 0: plane
            float _QdcsDepthAvailable;

            // Set globally by Meta's EnvironmentDepthManager (same names and maths as EnvironmentOcclusion.cginc).
            // The depth texture is always a two-slice array; it is indexed by eye explicitly, because with multiview
            // TEXTURE2D_X would read slice 0 for both eyes. Point sampling: blending a hand texel with a background
            // texel would put the reconstructed point in mid-air.
            TEXTURE2D_ARRAY_FLOAT(_EnvironmentDepthTexture);
            float4x4 _EnvironmentDepthReprojectionMatrices[2]; // world -> depth clip space, per eye
            float4 _EnvironmentDepthZBufferParams;             // depth NDC -> linear depth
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
            float4 _PcaRadialL;     // lens distortion k1, k2, k3 (calibration convention, see ProjectToCamera)
            float4 _PcaRadialR;
            float4 _PcaTangentialL; // lens distortion p1, p2
            float4 _PcaTangentialR;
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

            // World point -> camera image uv: pinhole projection plus Brown-Conrady lens distortion.
            // radial = (k1, k2, k3), tangential = (p1, p2), in OpenCV / Android LENS_DISTORTION order, for normalised
            // coordinates with y DOWN (the calibration convention). Here y is up (camera space and the bottom-up
            // principal point), which flips the sign of p1; the radial terms and p2 are unchanged. Forward model
            // (ideal -> distorted), so no inversion is needed. All zeros = plain pinhole.
            bool ProjectToCamera(float3 positionWS, float4x4 worldToCam, float4 intrinsics, float4 crop,
                                 float4 radial, float4 tangential, out float2 uv)
            {
                float3 p = mul(worldToCam, float4(positionWS, 1.0)).xyz;
                uv = float2(0, 0);
                if (p.z <= 1e-4)
                    return false;
                float2 n = p.xy / p.z; // normalised image coordinates, y up
                float r2 = dot(n, n);
                if (r2 > 2.0) // far outside the camera's view: polynomial models can fold back into the image there
                    return false;
                float radialFactor = 1.0 + r2 * (radial.x + r2 * (radial.y + r2 * radial.z));
                float p1 = -tangential.x; // y up
                float p2 = tangential.y;
                float2 distorted = n * radialFactor + float2(
                    2.0 * p1 * n.x * n.y + p2 * (r2 + 2.0 * n.x * n.x),
                    p1 * (r2 + 2.0 * n.y * n.y) + 2.0 * p2 * n.x * n.y);
                float2 sensor = distorted * intrinsics.xy + intrinsics.zw;
                uv = (sensor - crop.xy) / crop.zw;
                return all(uv >= 0.0) && all(uv <= 1.0);
            }

            // Depth camera centre (world): the point the reprojection matrix maps to x = y = w = 0. Rows 0, 1 and 3
            // give three linear equations; solved with Cramer's rule.
            float3 DepthCameraPosition(float4x4 m)
            {
                float3 a = m[0].xyz;
                float3 b = m[1].xyz;
                float3 c = m[3].xyz;
                float3 rhs = -float3(m[0].w, m[1].w, m[3].w);
                float3 bc = cross(b, c);
                float3 ca = cross(c, a);
                float3 ab = cross(a, b);
                return (bc * rhs.x + ca * rhs.y + ab * rhs.z) / dot(a, bc);
            }

            // The real surface behind/in front of positionWS, as the depth image saw it: on the depth camera's ray
            // through positionWS, at the depth stored in the texel the occlusion test reads for this pixel.
            bool ReconstructFromDepth(float3 positionWS, uint eye, out float3 realWS)
            {
                realWS = positionWS;
                float4x4 m = _EnvironmentDepthReprojectionMatrices[eye];
                float4 clip = mul(m, float4(positionWS, 1.0));
                if (clip.w <= 1e-4) // clip.w = linear depth of positionWS (the projection's last row is 0 0 -1 0)
                    return false;
                float2 depthUV = (clip.xy / clip.w + 1.0) * 0.5;
                if (any(depthUV < 0.0) || any(depthUV > 1.0))
                    return false;

                float depthNdc = SAMPLE_TEXTURE2D_ARRAY_LOD(_EnvironmentDepthTexture, sampler_PointClamp, depthUV, eye, 0).r * 2.0 - 1.0;
                float denominator = depthNdc + _EnvironmentDepthZBufferParams.y;
                if (abs(denominator) < 1e-6) // no depth (infinite far plane)
                    return false;
                float realDepth = _EnvironmentDepthZBufferParams.x / denominator;
                if (realDepth <= 0.0)
                    return false;

                // Points on a ray from the camera centre scale linearly in view depth.
                float3 depthCamera = DepthCameraPosition(m);
                realWS = depthCamera + (positionWS - depthCamera) * (realDepth / clip.w);
                return true;
            }

            // Where this eye's ray through the pixel meets the projection plane.
            bool IntersectPlane(float3 positionWS, out float3 pointOnPlane)
            {
                float3 eye = GetCameraPositionWS();
                float3 direction = normalize(positionWS - eye);
                pointOnPlane = positionWS;
                float denominator = dot(direction, _QdcsPlaneNormal.xyz);
                if (denominator <= 1e-4)
                    return false;
                float t = dot(_QdcsPlanePoint.xyz - eye, _QdcsPlaneNormal.xyz) / denominator;
                if (t <= 0.0)
                    return false;
                pointOnPlane = eye + direction * t;
                return true;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                if (_QdcsFillEnabled < 0.5)
                    discard;

                bool useRight = _PcaUseRight > 0.5 && QDCS_EYE_INDEX == 1;
                if (!useRight && _PcaHasL < 0.5)
                    discard;

                // The world point whose camera colour this pixel shows. In depth mode, a pixel without valid depth
                // is left to the system passthrough rather than falling back to the plane, so failures stay visible.
                float3 sourceWS = input.positionWS;
                bool found = false;
                if (_QdcsUseDepth > 0.5)
                {
                    if (_QdcsDepthAvailable > 0.5)
                        found = ReconstructFromDepth(input.positionWS, QDCS_EYE_INDEX, sourceWS);
                }
                else
                {
                    found = IntersectPlane(input.positionWS, sourceWS);
                }
                if (!found)
                    discard;

                // if/else rather than ?: because HLSL may evaluate both branches of ?:, and both write uv.
                float2 uv;
                bool inside;
                if (useRight)
                    inside = ProjectToCamera(sourceWS, _PcaWorldToCamR, _PcaIntrinsicsR, _PcaCropR, _PcaRadialR, _PcaTangentialR, uv);
                else
                    inside = ProjectToCamera(sourceWS, _PcaWorldToCamL, _PcaIntrinsicsL, _PcaCropL, _PcaRadialL, _PcaTangentialL, uv);
                if (!inside)
                    discard;

                if (_QdcsDisplayMode > 1.5)
                {
                    // Distance bands: a 10 cm sawtooth of the source point's distance from the eye, to check the
                    // reconstruction (bands should follow the hand's surface, not the cube's).
                    float band = frac(distance(GetCameraPositionWS(), sourceWS) * 10.0);
                    return half4(band.xxx, 1.0);
                }

                float2 textureUV = float2(uv.x, _PcaFlipV > 0.5 ? 1.0 - uv.y : uv.y);
                half3 rgb;
                if (useRight)
                    rgb = SAMPLE_TEXTURE2D_LOD(_PcaTexR, sampler_PcaTexR, textureUV, 0).rgb;
                else
                    rgb = SAMPLE_TEXTURE2D_LOD(_PcaTexL, sampler_PcaTexL, textureUV, 0).rgb;
                if (_QdcsDisplayMode > 0.5)
                    rgb = dot(rgb, half3(0.2126, 0.7152, 0.0722)).xxx; // Rec.709 luminance (linear)
                rgb = mul((float3x3)_QdcsColourMatrix, (float3)rgb);
                return half4(rgb, 1.0); // premultiplied, opaque; the blend puts it under the object
            }
            ENDHLSL
        }
    }
}
