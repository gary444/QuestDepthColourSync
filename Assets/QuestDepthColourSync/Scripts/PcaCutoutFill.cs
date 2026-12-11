using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.UI;

namespace QuestDepthColourSync
{
    /// <summary>
    /// Fills the depth-occlusion cutout of the cube with the Passthrough Camera API image
    /// (shader QuestDepthColourSync/PcaCutoutFill, used as the cube's last material). Everywhere else the
    /// system passthrough stays, so your hand inside the cube's outline comes from the camera image and outside
    /// it from the system passthrough.
    ///
    /// Projection (right trigger): by default each pixel is reprojected through the environment depth image, so the
    /// camera image lines up at every distance. The alternative is scene 3's plane in front of the head, which lines
    /// up only at the plane's distance. Depth mode needs the EnvironmentDepthManager's depth to be available; until
    /// then the cutout shows the system passthrough.
    ///
    /// Colour: the camera image uses Rec.709/sRGB primaries, while the app declares its colours in OVRManager's
    /// colour gamut (P3 by default). Without conversion the compositor shows the camera image over-saturated.
    /// The conversion matrix is chosen from OVRManager.colorGamut at runtime.
    ///
    /// Lens distortion (left trigger): MRUK's intrinsics are a pure pinhole model. The fill shader can add a
    /// Brown-Conrady distortion model: off, manual (k1/k2 tuned live with the left stick, for both cameras), or the
    /// coefficients the device reports in Camera2's LENS_DISTORTION (per camera; may be none).
    ///
    /// Camera metadata (left grip): shows what Camera2 reports for each camera (CameraCharacteristicsReader) next to
    /// MRUK's intrinsics, stream and texture sizes. Also written to the log once.
    ///
    /// Controller: A head-locked / world-locked | B one/two cameras | X fill on/off |
    /// Y colour / greyscale / distance bands | right trigger depth / plane projection |
    /// left trigger lens distortion off / manual / device | left stick up/down k1, left/right k2 (manual) |
    /// right grip reset k1, k2 | left grip camera metadata panel |
    /// left stick click flip image vertically | right stick click gamut conversion on/off |
    /// right stick up/down plane distance (plane projection only).
    /// </summary>
    [DefaultExecutionOrder(200)]
    public class PcaCutoutFill : MonoBehaviour
    {
        public enum ProjectionMode
        {
            HeadLocked,
            WorldLocked
        }

        public enum SourceMode
        {
            Depth, // per-pixel reprojection through the environment depth image
            Plane  // plane at m_PlaneDistance in front of the head
        }

        public enum DisplayMode
        {
            Colour,
            Greyscale,
            DistanceBands // 10 cm bands of the reprojected point's distance, to check the depth reconstruction
        }

        public enum DistortionMode
        {
            Off,    // pinhole, as MRUK
            Manual, // m_K1, m_K2 for both cameras
            Device  // Camera2 LENS_DISTORTION per camera, if reported
        }

        [SerializeField] Meta.XR.PassthroughCameraAccess m_LeftCamera;
        [SerializeField] Meta.XR.PassthroughCameraAccess m_RightCamera;
        [Tooltip("CenterEyeAnchor of the camera rig.")]
        [SerializeField] Transform m_Head;
        [Tooltip("The occluded object. Its last material must use the PcaCutoutFill shader.")]
        [SerializeField] Renderer m_Target;
        [SerializeField] Text m_StatusText;
        [Tooltip("Found in the scene if not set.")]
        [SerializeField] Meta.XR.EnvironmentDepth.EnvironmentDepthManager m_DepthManager;

        [SerializeField] ProjectionMode m_Mode = ProjectionMode.WorldLocked;
        [SerializeField] SourceMode m_Source = SourceMode.Depth;
        [SerializeField] bool m_UseBothCameras;
        [SerializeField] bool m_FillEnabled = true;
        [SerializeField] DisplayMode m_Display = DisplayMode.Colour;
        [SerializeField] bool m_FlipVertically;
        [SerializeField] bool m_ConvertGamut = true;
        [SerializeField] float m_PlaneDistance = 0.5f;
        [SerializeField] DistortionMode m_Distortion = DistortionMode.Off;
        [Tooltip("Radial distortion k1 (manual mode), normalised coordinates, OpenCV convention.")]
        [SerializeField] float m_K1;
        [Tooltip("Radial distortion k2 (manual mode).")]
        [SerializeField] float m_K2;

        const float k_MinDistance = 0.2f;
        const float k_MaxDistance = 5f;
        const float k_KRate = 0.1f; // k change per second at full stick deflection (cubic response for fine control)
        static readonly Vector2 k_PanelSize = new Vector2(640f, 260f);
        static readonly Vector2 k_InfoPanelSize = new Vector2(800f, 600f);

        static readonly int k_PlanePoint = Shader.PropertyToID("_QdcsPlanePoint");
        static readonly int k_PlaneNormal = Shader.PropertyToID("_QdcsPlaneNormal");
        static readonly int k_FillEnabled = Shader.PropertyToID("_QdcsFillEnabled");
        static readonly int k_DisplayMode = Shader.PropertyToID("_QdcsDisplayMode");
        static readonly int k_UseDepth = Shader.PropertyToID("_QdcsUseDepth");
        static readonly int k_DepthAvailable = Shader.PropertyToID("_QdcsDepthAvailable");
        static readonly int k_ColourMatrix = Shader.PropertyToID("_QdcsColourMatrix");

        // Linear Rec.709 (sRGB primaries, D65) to the app's declared gamut, computed from the primaries.
        static readonly Matrix4x4 k_Rec709ToP3 = Rows(
            new Vector3(0.822462f, 0.177538f, 0f),
            new Vector3(0.033194f, 0.966806f, 0f),
            new Vector3(0.017083f, 0.072397f, 0.910520f));
        static readonly Matrix4x4 k_Rec709ToRec2020 = Rows(
            new Vector3(0.627404f, 0.329283f, 0.043313f),
            new Vector3(0.069097f, 0.919540f, 0.011362f),
            new Vector3(0.016391f, 0.088013f, 0.895595f));
        static readonly CultureInfo k_Culture = CultureInfo.InvariantCulture;

        Material m_Material;
        string m_ColourLabel = "";
        bool m_HasLeft;
        bool m_HasRight;

        RectTransform m_Panel;
        bool m_ShowCameraInfo;
        bool m_CameraInfoRead;
        List<CameraCharacteristicsReader.CameraInfo> m_CameraInfos;
        string m_CameraInfoText = "";

        public void Configure(Meta.XR.PassthroughCameraAccess leftCamera, Meta.XR.PassthroughCameraAccess rightCamera,
            Transform head, Renderer target, Text statusText)
        {
            m_LeftCamera = leftCamera;
            m_RightCamera = rightCamera;
            m_Head = head;
            m_Target = target;
            m_StatusText = statusText;
        }

        void Awake()
        {
            if (m_Head == null && Camera.main != null)
                m_Head = Camera.main.transform;
            if (m_DepthManager == null)
                m_DepthManager = FindAnyObjectByType<Meta.XR.EnvironmentDepth.EnvironmentDepthManager>();
            if (m_DepthManager == null)
                Debug.LogWarning("[QuestDepthColourSync] PcaCutoutFill: no EnvironmentDepthManager in the scene; depth projection unavailable.", this);
            if (m_Target != null)
            {
                var materials = m_Target.materials; // per-instance copies, so the material assets are not modified
                m_Material = materials[materials.Length - 1];
            }

            if (m_Material == null || m_Material.shader.name != "QuestDepthColourSync/PcaCutoutFill")
                Debug.LogError("[QuestDepthColourSync] PcaCutoutFill: the target's last material does not use the PcaCutoutFill shader.", this);

            if (m_StatusText != null && m_StatusText.canvas != null)
                m_Panel = (RectTransform)m_StatusText.canvas.transform;
            ApplyPanelSize();
            ApplyRightCameraEnabled();
        }

        void OnEnable() => Application.onBeforeRender += UpdateMaterial;

        void OnDisable() => Application.onBeforeRender -= UpdateMaterial;

        void Update()
        {
            HandleInput();
            ReadCameraInfoOnce();
            UpdateStatus();
        }

        /// <summary>Reads Camera2 metadata once the left camera runs (camera permission granted by then).</summary>
        void ReadCameraInfoOnce()
        {
            if (m_CameraInfoRead || !PcaProjection.IsReady(m_LeftCamera))
                return;
            m_CameraInfoRead = true;
            m_CameraInfos = CameraCharacteristicsReader.Read(out var error);
            m_CameraInfoText = CameraCharacteristicsReader.Format(m_CameraInfos, error);
            Debug.Log("[QuestDepthColourSync] Camera2 metadata:\n" + m_CameraInfoText);
        }

        void LateUpdate() => UpdateMaterial();

        void HandleInput()
        {
            if (OVRInput.GetDown(OVRInput.Button.One))
                m_Mode = m_Mode == ProjectionMode.HeadLocked ? ProjectionMode.WorldLocked : ProjectionMode.HeadLocked;
            if (OVRInput.GetDown(OVRInput.Button.Two))
            {
                m_UseBothCameras = !m_UseBothCameras;
                ApplyRightCameraEnabled();
            }
            if (OVRInput.GetDown(OVRInput.Button.Three))
                m_FillEnabled = !m_FillEnabled;
            if (OVRInput.GetDown(OVRInput.Button.Four))
                m_Display = (DisplayMode)(((int)m_Display + 1) % 3);
            if (OVRInput.GetDown(OVRInput.Button.SecondaryIndexTrigger))
                m_Source = m_Source == SourceMode.Depth ? SourceMode.Plane : SourceMode.Depth;
            if (OVRInput.GetDown(OVRInput.Button.PrimaryThumbstick))
                m_FlipVertically = !m_FlipVertically;
            if (OVRInput.GetDown(OVRInput.Button.SecondaryThumbstick))
                m_ConvertGamut = !m_ConvertGamut;
            if (OVRInput.GetDown(OVRInput.Button.PrimaryIndexTrigger))
                m_Distortion = (DistortionMode)(((int)m_Distortion + 1) % 3);
            if (OVRInput.GetDown(OVRInput.Button.SecondaryHandTrigger))
                m_K1 = m_K2 = 0f;
            if (OVRInput.GetDown(OVRInput.Button.PrimaryHandTrigger))
            {
                m_ShowCameraInfo = !m_ShowCameraInfo;
                ApplyPanelSize();
            }

            var stick = OVRInput.Get(OVRInput.Axis2D.SecondaryThumbstick);
            if (Mathf.Abs(stick.y) > 0.2f) // full deflection doubles or halves the distance per second
                m_PlaneDistance = Mathf.Clamp(m_PlaneDistance * Mathf.Pow(2f, stick.y * Time.deltaTime), k_MinDistance, k_MaxDistance);

            if (m_Distortion == DistortionMode.Manual)
            {
                var left = OVRInput.Get(OVRInput.Axis2D.PrimaryThumbstick);
                if (Mathf.Abs(left.y) > 0.2f)
                    m_K1 += k_KRate * left.y * left.y * left.y * Time.deltaTime;
                if (Mathf.Abs(left.x) > 0.2f)
                    m_K2 += k_KRate * left.x * left.x * left.x * Time.deltaTime;
            }
        }

        void ApplyPanelSize()
        {
            if (m_Panel != null)
                m_Panel.sizeDelta = m_ShowCameraInfo ? k_InfoPanelSize : k_PanelSize;
        }

        bool DepthAvailable => m_DepthManager != null && m_DepthManager.IsDepthAvailable;

        void ApplyRightCameraEnabled()
        {
            if (m_RightCamera != null)
                m_RightCamera.enabled = m_UseBothCameras;
        }

        void UpdateMaterial()
        {
            if (m_Material == null || m_Head == null)
                return;

            // Plane facing the head at the chosen distance, as in scene 3.
            var forward = m_Head.forward;
            m_Material.SetVector(k_PlanePoint, m_Head.position + forward * m_PlaneDistance);
            m_Material.SetVector(k_PlaneNormal, forward);
            m_Material.SetFloat(k_FillEnabled, m_FillEnabled ? 1f : 0f);
            m_Material.SetFloat(k_DisplayMode, (float)(int)m_Display);
            m_Material.SetFloat(k_UseDepth, m_Source == SourceMode.Depth ? 1f : 0f);
            m_Material.SetFloat(k_DepthAvailable, DepthAvailable ? 1f : 0f);
            m_Material.SetMatrix(k_ColourMatrix, ColourMatrix(out m_ColourLabel));

            m_HasLeft = SetCamera(m_LeftCamera, 0);
            m_HasRight = m_UseBothCameras && SetCamera(m_RightCamera, 1);
            PcaProjection.SetUsage(m_Material, m_HasLeft, m_HasRight, m_FlipVertically);
            ApplyDistortion(0);
            ApplyDistortion(1);
        }

        /// <summary>Distortion coefficients for camera slot 0 (left camera) or 1 (right camera).</summary>
        void ApplyDistortion(int slot)
        {
            float k1 = 0f, k2 = 0f, k3 = 0f, p1 = 0f, p2 = 0f;
            if (m_Distortion == DistortionMode.Manual)
            {
                k1 = m_K1;
                k2 = m_K2;
            }
            else if (m_Distortion == DistortionMode.Device)
            {
                // Android's LENS_DISTORTION is [k1, k2, k3, k4, k5] with k4, k5 in the places of OpenCV's p1, p2.
                var info = DeviceCamera(slot);
                if (info != null && info.HasDistortion && info.Distortion.Length >= 5)
                {
                    var d = info.Distortion;
                    k1 = d[0]; k2 = d[1]; k3 = d[2]; p1 = d[3]; p2 = d[4];
                }
            }
            PcaProjection.SetDistortion(m_Material, slot, k1, k2, k3, p1, p2);
        }

        /// <summary>Camera2 metadata of the camera at slot 0 (left) or 1 (right), by Meta's position tag.</summary>
        CameraCharacteristicsReader.CameraInfo DeviceCamera(int slot)
        {
            if (m_CameraInfos == null)
                return null;
            foreach (var info in m_CameraInfos)
                if (info.Position == slot)
                    return info;
            return null;
        }

        /// <summary>Rec.709 -> app gamut matrix for OVRManager's current colour gamut, or identity.</summary>
        Matrix4x4 ColourMatrix(out string label)
        {
            var gamut = OVRManager.instance != null ? OVRManager.instance.colorGamut : OVRManager.ColorSpace.Unknown;
            if (!m_ConvertGamut)
            {
                label = $"off (app gamut {gamut})";
                return Matrix4x4.identity;
            }

            switch (gamut)
            {
                case OVRManager.ColorSpace.P3:
                case OVRManager.ColorSpace.Unknown: // treated as P3 on Quest
                    label = $"Rec.709 -> P3 (app gamut {gamut})";
                    return k_Rec709ToP3;
                case OVRManager.ColorSpace.Rec_2020:
                    label = "Rec.709 -> Rec.2020 (app gamut Rec_2020)";
                    return k_Rec709ToRec2020;
                default:
                    label = $"none needed or unsupported (app gamut {gamut})";
                    return Matrix4x4.identity;
            }
        }

        static Matrix4x4 Rows(Vector3 r0, Vector3 r1, Vector3 r2)
        {
            var m = Matrix4x4.identity;
            m.SetRow(0, new Vector4(r0.x, r0.y, r0.z, 0f));
            m.SetRow(1, new Vector4(r1.x, r1.y, r1.z, 0f));
            m.SetRow(2, new Vector4(r2.x, r2.y, r2.z, 0f));
            return m;
        }

        bool SetCamera(Meta.XR.PassthroughCameraAccess cameraAccess, int slot)
        {
            if (!PcaProjection.IsReady(cameraAccess))
                return false;

            var cameraPose = m_Mode == ProjectionMode.WorldLocked
                ? cameraAccess.GetCameraPose()                          // pose at the image's capture time
                : PcaProjection.CurrentCameraPose(cameraAccess, m_Head); // pose now
            return PcaProjection.Apply(m_Material, slot, cameraAccess, cameraPose);
        }

        void UpdateStatus()
        {
            if (m_StatusText == null)
                return;

            if (m_ShowCameraInfo)
            {
                m_StatusText.text =
                    "Camera metadata   [L grip] back\n" +
                    MrukLabel("left", m_LeftCamera) +
                    MrukLabel("right", m_RightCamera) +
                    (m_CameraInfoRead ? "Camera2:\n" + m_CameraInfoText : "Camera2: waiting for the left camera to start\n");
                return;
            }

            m_StatusText.text =
                "Cube cutout filled with the camera image\n" +
                $"[A] mode: {(m_Mode == ProjectionMode.HeadLocked ? "HEAD-LOCKED (current pose)" : "WORLD-LOCKED (capture pose)")}\n" +
                $"[B] cameras: {(m_UseBothCameras ? "left eye = left, right eye = right" : "left camera, both eyes")}\n" +
                $"[X] fill: {(m_FillEnabled ? "CAMERA IMAGE" : "off (system passthrough)")}   [Y] {DisplayLabel(m_Display)}   [L-stick click] flip: {(m_FlipVertically ? "on" : "off")}\n" +
                $"[R-stick click] colour conversion: {m_ColourLabel}\n" +
                $"[R trigger] projection: {SourceLabel()}\n" +
                (m_Source == SourceMode.Plane ? $"right stick up/down: plane distance {m_PlaneDistance.ToString("0.00", k_Culture)} m\n" : "") +
                $"[L trigger] lens distortion: {DistortionLabel()}\n" +
                (m_Distortion == DistortionMode.Manual ? "left stick up/down: k1, left/right: k2   [R grip] reset to 0\n" : "") +
                $"left camera: {CameraLabel(m_LeftCamera, m_HasLeft)}   right camera: {CameraLabel(m_RightCamera, m_HasRight)}   [L grip] camera metadata";
        }

        string DistortionLabel()
        {
            switch (m_Distortion)
            {
                case DistortionMode.Manual:
                    return $"MANUAL k1 {m_K1.ToString("+0.0000;-0.0000", k_Culture)}  k2 {m_K2.ToString("+0.0000;-0.0000", k_Culture)}";
                case DistortionMode.Device:
                    return $"DEVICE (left: {DeviceDistortionLabel(0)}, right: {DeviceDistortionLabel(1)})";
                default:
                    return "OFF (pinhole, as MRUK)";
            }
        }

        string DeviceDistortionLabel(int slot)
        {
            if (!m_CameraInfoRead)
                return "not read yet";
            var info = DeviceCamera(slot);
            if (info == null)
                return "camera not identified";
            if (!info.HasDistortion)
                return "none reported = pinhole";
            var d = info.Distortion;
            var parts = new string[d.Length];
            for (int i = 0; i < d.Length; i++)
                parts[i] = d[i].ToString("0.0000", k_Culture);
            return string.Join(" ", parts);
        }

        static string MrukLabel(string name, Meta.XR.PassthroughCameraAccess cameraAccess)
        {
            if (!PcaProjection.IsReady(cameraAccess))
                return $"MRUK {name}: not running\n";
            var intrinsics = cameraAccess.Intrinsics;
            var texture = cameraAccess.GetTexture();
            var offsetPosition = intrinsics.LensOffset.position;
            var offsetRotation = intrinsics.LensOffset.rotation.eulerAngles;
            return $"MRUK {name}: focal {V2(intrinsics.FocalLength)}  principal {V2(intrinsics.PrincipalPoint)}  " +
                   $"sensor {intrinsics.SensorResolution.x}x{intrinsics.SensorResolution.y}  " +
                   $"stream {cameraAccess.CurrentResolution.x}x{cameraAccess.CurrentResolution.y}  " +
                   $"texture {(texture != null ? $"{texture.width}x{texture.height}" : "none")}\n" +
                   $"    lens offset {offsetPosition.x.ToString("0.0000", k_Culture)}, {offsetPosition.y.ToString("0.0000", k_Culture)}, " +
                   $"{offsetPosition.z.ToString("0.0000", k_Culture)} m, euler {offsetRotation.x.ToString("0.00", k_Culture)}, " +
                   $"{offsetRotation.y.ToString("0.00", k_Culture)}, {offsetRotation.z.ToString("0.00", k_Culture)} deg\n";
        }

        static string V2(Vector2 value) => $"{value.x.ToString("0.00", k_Culture)}, {value.y.ToString("0.00", k_Culture)}";

        string SourceLabel()
        {
            if (m_Source == SourceMode.Plane)
                return "PLANE (exact at one distance)";
            if (m_DepthManager == null)
                return "DEPTH, per pixel (no EnvironmentDepthManager!)";
            return DepthAvailable ? "DEPTH, per pixel" : "DEPTH, per pixel (waiting for depth)";
        }

        static string DisplayLabel(DisplayMode mode)
        {
            switch (mode)
            {
                case DisplayMode.Greyscale: return "greyscale";
                case DisplayMode.DistanceBands: return "distance bands (10 cm)";
                default: return "colour";
            }
        }

        static string CameraLabel(Meta.XR.PassthroughCameraAccess cameraAccess, bool inUse)
        {
            if (cameraAccess == null)
                return "none";
            if (!cameraAccess.isActiveAndEnabled)
                return "off";
            if (!cameraAccess.IsPlaying)
                return "starting";
            return inUse ? "in use" : "playing (unused)";
        }
    }
}
