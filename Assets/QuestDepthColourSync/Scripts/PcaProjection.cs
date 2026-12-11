using UnityEngine;

namespace QuestDepthColourSync
{
    /// <summary>
    /// Sets the material properties the PcaProjector and PcaCutoutFill shaders use to project a world position into
    /// a Passthrough Camera API image. The maths matches MRUK's PassthroughCameraAccess.WorldToViewportPoint().
    /// </summary>
    public static class PcaProjection
    {
        static readonly int[] k_Texture = { Shader.PropertyToID("_PcaTexL"), Shader.PropertyToID("_PcaTexR") };
        static readonly int[] k_WorldToCamera = { Shader.PropertyToID("_PcaWorldToCamL"), Shader.PropertyToID("_PcaWorldToCamR") };
        static readonly int[] k_Intrinsics = { Shader.PropertyToID("_PcaIntrinsicsL"), Shader.PropertyToID("_PcaIntrinsicsR") };
        static readonly int[] k_Crop = { Shader.PropertyToID("_PcaCropL"), Shader.PropertyToID("_PcaCropR") };
        static readonly int[] k_Radial = { Shader.PropertyToID("_PcaRadialL"), Shader.PropertyToID("_PcaRadialR") };
        static readonly int[] k_Tangential = { Shader.PropertyToID("_PcaTangentialL"), Shader.PropertyToID("_PcaTangentialR") };
        static readonly int k_HasLeft = Shader.PropertyToID("_PcaHasL");
        static readonly int k_UseRight = Shader.PropertyToID("_PcaUseRight");
        static readonly int k_FlipV = Shader.PropertyToID("_PcaFlipV");

        /// <summary>True if the camera is running and has delivered an image with valid intrinsics.</summary>
        public static bool IsReady(Meta.XR.PassthroughCameraAccess cameraAccess)
        {
            if (cameraAccess == null || !cameraAccess.isActiveAndEnabled || !cameraAccess.IsPlaying)
                return false;
            var intrinsics = cameraAccess.Intrinsics;
            return intrinsics.FocalLength.x > 0f && intrinsics.SensorResolution.x > 0 && cameraAccess.CurrentResolution.x > 0;
        }

        /// <summary>Camera pose computed from the current head pose (same composition as GetCameraPose()).</summary>
        public static Pose CurrentCameraPose(Meta.XR.PassthroughCameraAccess cameraAccess, Transform head)
        {
            var lens = cameraAccess.Intrinsics.LensOffset;
            return new Pose(head.position + head.rotation * lens.position, head.rotation * lens.rotation);
        }

        /// <summary>
        /// Sets texture, pose and intrinsics for one camera slot (0 = "L", 1 = "R").
        /// Call only when <see cref="IsReady"/> is true.
        /// </summary>
        public static bool Apply(Material material, int slot, Meta.XR.PassthroughCameraAccess cameraAccess, Pose cameraPose)
        {
            var texture = cameraAccess.GetTexture();
            if (texture == null)
                return false;

            var intrinsics = cameraAccess.Intrinsics;
            var worldToCamera = Matrix4x4.TRS(cameraPose.position, cameraPose.rotation, Vector3.one).inverse;
            // Principal point mirrored to bottom-up, and the sensor region the current resolution covers.
            var principalPoint = new Vector2(intrinsics.PrincipalPoint.x, intrinsics.SensorResolution.y - intrinsics.PrincipalPoint.y);
            var crop = SensorCropRegion(intrinsics.SensorResolution, cameraAccess.CurrentResolution);

            material.SetTexture(k_Texture[slot], texture);
            material.SetMatrix(k_WorldToCamera[slot], worldToCamera);
            material.SetVector(k_Intrinsics[slot], new Vector4(intrinsics.FocalLength.x, intrinsics.FocalLength.y, principalPoint.x, principalPoint.y));
            material.SetVector(k_Crop[slot], new Vector4(crop.x, crop.y, crop.width, crop.height));
            return true;
        }

        /// <summary>
        /// Lens distortion for one camera slot (0 = "L", 1 = "R"), Brown-Conrady model in OpenCV / Android
        /// LENS_DISTORTION order: k1, k2, k3 (radial), p1, p2 (tangential), for normalised image coordinates with
        /// y pointing down (the calibration convention). All zeros = pinhole (no distortion).
        /// Only the PcaCutoutFill shader uses these.
        /// </summary>
        public static void SetDistortion(Material material, int slot, float k1, float k2, float k3, float p1, float p2)
        {
            material.SetVector(k_Radial[slot], new Vector4(k1, k2, k3, 0f));
            material.SetVector(k_Tangential[slot], new Vector4(p1, p2, 0f, 0f));
        }

        /// <summary>Which cameras the shader should use: left for both eyes, or left/right per eye.</summary>
        public static void SetUsage(Material material, bool hasLeft, bool useRight, bool flipVertically)
        {
            material.SetFloat(k_HasLeft, hasLeft ? 1f : 0f);
            material.SetFloat(k_UseRight, useRight ? 1f : 0f);
            material.SetFloat(k_FlipV, flipVertically ? 1f : 0f);
        }

        /// <summary>Copy of PassthroughCameraAccess.CalcSensorCropRegion() (private in MRUK).</summary>
        static Rect SensorCropRegion(Vector2Int sensorResolution, Vector2Int currentResolution)
        {
            var sensor = (Vector2)sensorResolution;
            var scale = (Vector2)currentResolution / sensor;
            scale /= Mathf.Max(scale.x, scale.y);
            return new Rect(
                sensor.x * (1f - scale.x) * 0.5f,
                sensor.y * (1f - scale.y) * 0.5f,
                sensor.x * scale.x,
                sensor.y * scale.y);
        }
    }
}
