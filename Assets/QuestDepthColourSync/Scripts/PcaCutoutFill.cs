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
    /// The camera image is projected through a plane in front of the head, as in scene 3. Set the plane to roughly
    /// your hand's distance; it lines up exactly only at that distance.
    ///
    /// Colour: the camera image uses Rec.709/sRGB primaries, while the app declares its colours in OVRManager's
    /// colour gamut (P3 by default). Without conversion the compositor shows the camera image over-saturated.
    /// The conversion matrix is chosen from OVRManager.colorGamut at runtime.
    ///
    /// Controller: A head-locked / world-locked | B one/two cameras | X fill on/off | Y colour/greyscale |
    /// left stick click flip image vertically | right stick click gamut conversion on/off |
    /// right stick up/down plane distance.
    /// </summary>
    [DefaultExecutionOrder(200)]
    public class PcaCutoutFill : MonoBehaviour
    {
        public enum ProjectionMode
        {
            HeadLocked,
            WorldLocked
        }

        [SerializeField] Meta.XR.PassthroughCameraAccess m_LeftCamera;
        [SerializeField] Meta.XR.PassthroughCameraAccess m_RightCamera;
        [Tooltip("CenterEyeAnchor of the camera rig.")]
        [SerializeField] Transform m_Head;
        [Tooltip("The occluded object. Its last material must use the PcaCutoutFill shader.")]
        [SerializeField] Renderer m_Target;
        [SerializeField] Text m_StatusText;

        [SerializeField] ProjectionMode m_Mode = ProjectionMode.WorldLocked;
        [SerializeField] bool m_UseBothCameras;
        [SerializeField] bool m_FillEnabled = true;
        [SerializeField] bool m_Greyscale;
        [SerializeField] bool m_FlipVertically;
        [SerializeField] bool m_ConvertGamut = true;
        [SerializeField] float m_PlaneDistance = 0.5f;

        const float k_MinDistance = 0.2f;
        const float k_MaxDistance = 5f;

        static readonly int k_PlanePoint = Shader.PropertyToID("_QdcsPlanePoint");
        static readonly int k_PlaneNormal = Shader.PropertyToID("_QdcsPlaneNormal");
        static readonly int k_FillEnabled = Shader.PropertyToID("_QdcsFillEnabled");
        static readonly int k_Greyscale = Shader.PropertyToID("_QdcsGreyscale");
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
            if (m_Target != null)
            {
                var materials = m_Target.materials; // per-instance copies, so the material assets are not modified
                m_Material = materials[materials.Length - 1];
            }

            if (m_Material == null || m_Material.shader.name != "QuestDepthColourSync/PcaCutoutFill")
                Debug.LogError("[QuestDepthColourSync] PcaCutoutFill: the target's last material does not use the PcaCutoutFill shader.", this);

            ApplyRightCameraEnabled();
        }

        void OnEnable() => Application.onBeforeRender += UpdateMaterial;

        void OnDisable() => Application.onBeforeRender -= UpdateMaterial;

        void Update()
        {
            HandleInput();
            UpdateStatus();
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
                m_Greyscale = !m_Greyscale;
            if (OVRInput.GetDown(OVRInput.Button.PrimaryThumbstick))
                m_FlipVertically = !m_FlipVertically;
            if (OVRInput.GetDown(OVRInput.Button.SecondaryThumbstick))
                m_ConvertGamut = !m_ConvertGamut;

            var stick = OVRInput.Get(OVRInput.Axis2D.SecondaryThumbstick);
            if (Mathf.Abs(stick.y) > 0.2f) // full deflection doubles or halves the distance per second
                m_PlaneDistance = Mathf.Clamp(m_PlaneDistance * Mathf.Pow(2f, stick.y * Time.deltaTime), k_MinDistance, k_MaxDistance);
        }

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
            m_Material.SetFloat(k_Greyscale, m_Greyscale ? 1f : 0f);
            m_Material.SetMatrix(k_ColourMatrix, ColourMatrix(out m_ColourLabel));

            m_HasLeft = SetCamera(m_LeftCamera, 0);
            m_HasRight = m_UseBothCameras && SetCamera(m_RightCamera, 1);
            PcaProjection.SetUsage(m_Material, m_HasLeft, m_HasRight, m_FlipVertically);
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

            m_StatusText.text =
                "Cube cutout filled with the camera image\n" +
                $"[A] mode: {(m_Mode == ProjectionMode.HeadLocked ? "HEAD-LOCKED (current pose)" : "WORLD-LOCKED (capture pose)")}\n" +
                $"[B] cameras: {(m_UseBothCameras ? "left eye = left, right eye = right" : "left camera, both eyes")}\n" +
                $"[X] fill: {(m_FillEnabled ? "CAMERA IMAGE" : "off (system passthrough)")}   [Y] {(m_Greyscale ? "greyscale" : "colour")}   [L-stick click] flip: {(m_FlipVertically ? "on" : "off")}\n" +
                $"[R-stick click] colour conversion: {m_ColourLabel}\n" +
                $"right stick up/down: plane distance {m_PlaneDistance.ToString("0.00", k_Culture)} m\n" +
                $"left camera: {CameraLabel(m_LeftCamera, m_HasLeft)}   right camera: {CameraLabel(m_RightCamera, m_HasRight)}";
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
