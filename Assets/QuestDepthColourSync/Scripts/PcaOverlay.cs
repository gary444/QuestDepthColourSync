using System.Globalization;
using UnityEngine;
using UnityEngine.UI;

namespace QuestDepthColourSync
{
    /// <summary>
    /// Overlays the Passthrough Camera API image on the system passthrough, in greyscale bands, so a delay between
    /// the two becomes visible.
    ///
    /// The camera image is projected (shader QuestDepthColourSync/PcaProjector) onto a plane that stays in front of
    /// the head at an adjustable distance. The image lines up with the passthrough only for things near that
    /// distance, because the camera does not sit at your eyes.
    ///
    /// Modes:
    /// - Head-locked: projected from where the camera is now. Turning your head makes the image lag behind the
    ///   passthrough by the image's age at display.
    /// - World-locked: projected from where the camera was when it captured the image (GetCameraPose()).
    ///   Head motion is compensated, as Meta's depth manager does for depth; moving objects still lag.
    /// With your head still, both modes should show the image in the same place. If switching moves it,
    /// the two poses are not in the same space.
    ///
    /// Controller: A mode | B one/two cameras | X band orientation | Y overlay on/off |
    /// left stick click flip image vertically | right stick up/down distance, left/right band count.
    /// </summary>
    [DefaultExecutionOrder(200)]
    public class PcaOverlay : MonoBehaviour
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
        [Tooltip("Quad the camera image is projected onto. Uses a material with the PcaProjector shader.")]
        [SerializeField] Renderer m_Surface;
        [SerializeField] Text m_StatusText;

        [SerializeField] ProjectionMode m_Mode = ProjectionMode.HeadLocked;
        [SerializeField] bool m_UseBothCameras;
        [SerializeField] bool m_HorizontalBands = true;
        [SerializeField] bool m_FlipVertically;
        [SerializeField] bool m_Visible = true;
        [SerializeField] float m_SurfaceDistance = 2f;
        [SerializeField] int m_BandCount = 12;

        const float k_MinDistance = 0.25f;
        const float k_MaxDistance = 10f;
        const int k_MinBands = 2;
        const int k_MaxBands = 64;
        const float k_SurfaceSizePerMetre = 5f; // covers about +-68 degrees, more than the camera's field of view

        static readonly int k_HorizontalBands = Shader.PropertyToID("_PcaHorizontalBands");
        static readonly int k_BandCount = Shader.PropertyToID("_BandCount");
        static readonly CultureInfo k_Culture = CultureInfo.InvariantCulture;

        Material m_Material;
        bool m_BandStickHeld;
        bool m_HasLeft;
        bool m_HasRight;

        public void Configure(Meta.XR.PassthroughCameraAccess leftCamera, Meta.XR.PassthroughCameraAccess rightCamera,
            Transform head, Renderer surface, Text statusText)
        {
            m_LeftCamera = leftCamera;
            m_RightCamera = rightCamera;
            m_Head = head;
            m_Surface = surface;
            m_StatusText = statusText;
        }

        void Awake()
        {
            if (m_Head == null && Camera.main != null)
                m_Head = Camera.main.transform;
            if (m_Surface != null)
                m_Material = m_Surface.material; // per-instance copy, so the material asset is not modified
            ApplyRightCameraEnabled();
        }

        void OnEnable() => Application.onBeforeRender += UpdateProjection;

        void OnDisable() => Application.onBeforeRender -= UpdateProjection;

        void Update()
        {
            HandleInput();
            UpdateStatus();
        }

        void LateUpdate() => UpdateProjection();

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
                m_HorizontalBands = !m_HorizontalBands;
            if (OVRInput.GetDown(OVRInput.Button.Four))
                m_Visible = !m_Visible;
            if (OVRInput.GetDown(OVRInput.Button.PrimaryThumbstick))
                m_FlipVertically = !m_FlipVertically;

            var stick = OVRInput.Get(OVRInput.Axis2D.SecondaryThumbstick);
            if (Mathf.Abs(stick.y) > 0.2f) // full deflection doubles or halves the distance per second
                m_SurfaceDistance = Mathf.Clamp(m_SurfaceDistance * Mathf.Pow(2f, stick.y * Time.deltaTime), k_MinDistance, k_MaxDistance);

            if (!m_BandStickHeld && Mathf.Abs(stick.x) > 0.7f)
            {
                m_BandCount = Mathf.Clamp(m_BandCount + (stick.x > 0f ? 2 : -2), k_MinBands, k_MaxBands);
                m_BandStickHeld = true;
            }
            else if (Mathf.Abs(stick.x) < 0.3f)
            {
                m_BandStickHeld = false;
            }
        }

        void ApplyRightCameraEnabled()
        {
            if (m_RightCamera != null)
                m_RightCamera.enabled = m_UseBothCameras;
        }

        void UpdateProjection()
        {
            if (m_Material == null || m_Head == null)
                return;

            m_Surface.enabled = m_Visible;
            if (!m_Visible)
                return;

            // Plane facing the head at the chosen distance: the depth at which the image will line up.
            var surface = m_Surface.transform;
            surface.SetPositionAndRotation(m_Head.position + m_Head.forward * m_SurfaceDistance, m_Head.rotation);
            surface.localScale = new Vector3(m_SurfaceDistance * k_SurfaceSizePerMetre, m_SurfaceDistance * k_SurfaceSizePerMetre, 1f);

            m_HasLeft = SetCamera(m_LeftCamera, 0);
            m_HasRight = m_UseBothCameras && SetCamera(m_RightCamera, 1);

            PcaProjection.SetUsage(m_Material, m_HasLeft, m_HasRight, m_FlipVertically);
            m_Material.SetFloat(k_HorizontalBands, m_HorizontalBands ? 1f : 0f);
            m_Material.SetFloat(k_BandCount, m_BandCount);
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
                "Camera overlay (greyscale bands = camera image)\n" +
                $"[A] mode: {(m_Mode == ProjectionMode.HeadLocked ? "HEAD-LOCKED (current pose)" : "WORLD-LOCKED (capture pose)")}\n" +
                $"[B] cameras: {(m_UseBothCameras ? "left eye = left, right eye = right" : "left camera, both eyes")}\n" +
                $"[X] bands: {(m_HorizontalBands ? "horizontal" : "vertical")}   [Y] overlay: {(m_Visible ? "on" : "off")}   [L-stick click] flip: {(m_FlipVertically ? "on" : "off")}\n" +
                $"right stick up/down: distance {m_SurfaceDistance.ToString("0.00", k_Culture)} m   left/right: {m_BandCount} bands\n" +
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
            var resolution = cameraAccess.CurrentResolution;
            return $"{resolution.x}x{resolution.y}{(inUse ? "" : " (unused)")}";
        }
    }
}
