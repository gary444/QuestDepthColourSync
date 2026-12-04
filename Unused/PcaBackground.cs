using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace QuestDepthColourSync
{
    /// <summary>
    /// Shows the Passthrough Camera API image instead of the system passthrough, reprojected to your eyes through
    /// Meta's environment depth (shader QuestDepthColourSync/PcaBackground).
    ///
    /// The camera image and the depth image are captured within about a millisecond of each other, and the
    /// camera image is placed with its capture pose. So the hand in the image and the hand's occlusion cutout come
    /// from the same moment and the same depth, unlike the system passthrough.
    ///
    /// Controller: A camera image / system passthrough | B one/two cameras | X depth surface / flat surface |
    /// Y stretch / cut depth edges | left stick click flip image vertically | right stick up/down flat distance.
    /// </summary>
    [DefaultExecutionOrder(200)]
    public class PcaBackground : MonoBehaviour
    {
        [SerializeField] Meta.XR.PassthroughCameraAccess m_LeftCamera;
        [SerializeField] Meta.XR.PassthroughCameraAccess m_RightCamera;
        [SerializeField] OVRPassthroughLayer m_SystemPassthrough;
        [Tooltip("Material with the QuestDepthColourSync/PcaBackground shader.")]
        [SerializeField] Material m_Material;
        [SerializeField] Text m_StatusText;

        [SerializeField] bool m_ShowCameraImage = true;
        [SerializeField] bool m_UseBothCameras;
        [SerializeField] bool m_FlatSurface;
        [SerializeField] bool m_CutDepthEdges;
        [SerializeField] bool m_FlipVertically;
        [SerializeField] float m_FlatDistance = 2f;
        [Tooltip("Grid cells across the depth image. Higher follows depth edges more closely.")]
        [SerializeField] int m_GridResolution = 160;
        [Tooltip("With cut edges on: neighbouring depths differing by more than this ratio count as an edge.")]
        [SerializeField] float m_EdgeRatio = 1.15f;
        [SerializeField] float m_MaxDistance = 8f;

        static readonly int k_ReprojectionMatrices = Shader.PropertyToID("_EnvironmentDepthReprojectionMatrices");
        static readonly int k_DepthClipToWorld = Shader.PropertyToID("_QdcsDepthClipToWorld");
        static readonly int k_Flat = Shader.PropertyToID("_QdcsFlat");
        static readonly int k_FlatDistance = Shader.PropertyToID("_QdcsFlatDistance");
        static readonly int k_CutEdges = Shader.PropertyToID("_QdcsCutEdges");
        static readonly int k_EdgeRatio = Shader.PropertyToID("_QdcsEdgeRatio");
        static readonly int k_GridStep = Shader.PropertyToID("_QdcsGridStep");
        static readonly int k_MaxDistance = Shader.PropertyToID("_QdcsMaxDistance");
        static readonly CultureInfo k_Culture = CultureInfo.InvariantCulture;

        readonly List<Matrix4x4> m_Matrices = new List<Matrix4x4>();
        Mesh m_Mesh;
        Material m_Instance;
        MeshRenderer m_Renderer;
        bool m_HasDepth;
        bool m_HasLeft;
        bool m_HasRight;

        public void Configure(Meta.XR.PassthroughCameraAccess leftCamera, Meta.XR.PassthroughCameraAccess rightCamera,
            OVRPassthroughLayer systemPassthrough, Material material, Text statusText)
        {
            m_LeftCamera = leftCamera;
            m_RightCamera = rightCamera;
            m_SystemPassthrough = systemPassthrough;
            m_Material = material;
            m_StatusText = statusText;
        }

        void Awake()
        {
            if (m_Material == null)
            {
                Debug.LogError("[QuestDepthColourSync] PcaBackground has no material (shader QuestDepthColourSync/PcaBackground missing?).", this);
                enabled = false;
                return;
            }

            m_Mesh = BuildGrid(Mathf.Clamp(m_GridResolution, 8, 250));

            // The shader computes world positions itself; this object's transform is irrelevant.
            var meshObject = new GameObject("CameraImageBackgroundMesh");
            meshObject.transform.SetParent(transform, false);
            meshObject.AddComponent<MeshFilter>().sharedMesh = m_Mesh;
            m_Renderer = meshObject.AddComponent<MeshRenderer>();
            m_Instance = new Material(m_Material);
            m_Renderer.sharedMaterial = m_Instance;
            m_Renderer.shadowCastingMode = ShadowCastingMode.Off;
            m_Renderer.receiveShadows = false;
            m_Renderer.allowOcclusionWhenDynamic = false;
            m_Renderer.enabled = false;

            ApplyRightCameraEnabled();
            ApplySystemPassthrough();
        }

        void OnEnable() => RenderPipelineManager.beginContextRendering += OnBeginContextRendering;

        void OnDisable() => RenderPipelineManager.beginContextRendering -= OnBeginContextRendering;

        void OnDestroy()
        {
            if (m_Instance != null)
                Destroy(m_Instance);
            if (m_Mesh != null)
                Destroy(m_Mesh);
        }

        void Update()
        {
            HandleInput();
            UpdateStatus();
        }

        void HandleInput()
        {
            if (OVRInput.GetDown(OVRInput.Button.One))
            {
                m_ShowCameraImage = !m_ShowCameraImage;
                ApplySystemPassthrough();
            }
            if (OVRInput.GetDown(OVRInput.Button.Two))
            {
                m_UseBothCameras = !m_UseBothCameras;
                ApplyRightCameraEnabled();
            }
            if (OVRInput.GetDown(OVRInput.Button.Three))
                m_FlatSurface = !m_FlatSurface;
            if (OVRInput.GetDown(OVRInput.Button.Four))
                m_CutDepthEdges = !m_CutDepthEdges;
            if (OVRInput.GetDown(OVRInput.Button.PrimaryThumbstick))
                m_FlipVertically = !m_FlipVertically;

            var stick = OVRInput.Get(OVRInput.Axis2D.SecondaryThumbstick);
            if (Mathf.Abs(stick.y) > 0.2f)
                m_FlatDistance = Mathf.Clamp(m_FlatDistance * Mathf.Pow(2f, stick.y * Time.deltaTime), 0.25f, m_MaxDistance);
        }

        void ApplyRightCameraEnabled()
        {
            if (m_RightCamera != null)
                m_RightCamera.enabled = m_UseBothCameras;
        }

        void ApplySystemPassthrough()
        {
            // Hidden by opacity, not disabled: the Depth API needs passthrough to stay running.
            if (m_SystemPassthrough != null)
                m_SystemPassthrough.textureOpacity = m_ShowCameraImage ? 0f : 1f;
        }

        /// <summary>
        /// Runs after every Application.onBeforeRender callback, so the depth manager has already published this
        /// frame's depth texture and reprojection matrices.
        /// </summary>
        void OnBeginContextRendering(ScriptableRenderContext context, List<Camera> cameras)
        {
            if (m_Renderer == null)
                return;

            m_Matrices.Clear();
            Shader.GetGlobalMatrixArray(k_ReprojectionMatrices, m_Matrices);
            m_HasDepth = m_Matrices.Count > 0 && Mathf.Abs(m_Matrices[0].determinant) > 0f;

            m_HasLeft = m_ShowCameraImage && PcaProjection.IsReady(m_LeftCamera) &&
                        PcaProjection.Apply(m_Instance, 0, m_LeftCamera, m_LeftCamera.GetCameraPose());
            m_HasRight = m_ShowCameraImage && m_UseBothCameras && PcaProjection.IsReady(m_RightCamera) &&
                         PcaProjection.Apply(m_Instance, 1, m_RightCamera, m_RightCamera.GetCameraPose());

            m_Renderer.enabled = m_ShowCameraImage && m_HasDepth && m_HasLeft;
            if (!m_Renderer.enabled)
                return;

            m_Instance.SetMatrix(k_DepthClipToWorld, m_Matrices[0].inverse);
            m_Instance.SetFloat(k_Flat, m_FlatSurface ? 1f : 0f);
            m_Instance.SetFloat(k_FlatDistance, m_FlatDistance);
            m_Instance.SetFloat(k_CutEdges, m_CutDepthEdges ? 1f : 0f);
            m_Instance.SetFloat(k_EdgeRatio, m_EdgeRatio);
            m_Instance.SetFloat(k_GridStep, 1f / Mathf.Clamp(m_GridResolution, 8, 250));
            m_Instance.SetFloat(k_MaxDistance, m_MaxDistance);
            PcaProjection.SetUsage(m_Instance, m_HasLeft, m_HasRight, m_FlipVertically);
        }

        static Mesh BuildGrid(int cells)
        {
            var size = cells + 1;
            var vertices = new Vector3[size * size];
            var uvs = new Vector2[size * size];
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var uv = new Vector2(x / (float)cells, y / (float)cells);
                    vertices[y * size + x] = uv; // unused by the shader
                    uvs[y * size + x] = uv;
                }
            }

            var triangles = new int[cells * cells * 6];
            var t = 0;
            for (var y = 0; y < cells; y++)
            {
                for (var x = 0; x < cells; x++)
                {
                    var i = y * size + x;
                    triangles[t++] = i;
                    triangles[t++] = i + size;
                    triangles[t++] = i + 1;
                    triangles[t++] = i + 1;
                    triangles[t++] = i + size;
                    triangles[t++] = i + size + 1;
                }
            }

            var mesh = new Mesh
            {
                name = "DepthGrid",
                indexFormat = vertices.Length > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16
            };
            mesh.vertices = vertices;
            mesh.uv = uvs;
            mesh.triangles = triangles;
            // Vertices are placed in the shader, so never let the mesh be culled.
            mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 10000f);
            return mesh;
        }

        void UpdateStatus()
        {
            if (m_StatusText == null)
                return;

            m_StatusText.text =
                "Background from the camera image (Passthrough Camera API)\n" +
                $"[A] showing: {(m_ShowCameraImage ? "CAMERA IMAGE (system passthrough hidden)" : "SYSTEM PASSTHROUGH")}\n" +
                $"[B] cameras: {(m_UseBothCameras ? "left eye = left, right eye = right" : "left camera, both eyes")}\n" +
                $"[X] surface: {(m_FlatSurface ? $"flat at {m_FlatDistance.ToString("0.00", k_Culture)} m (right stick)" : "depth")}   " +
                $"[Y] depth edges: {(m_CutDepthEdges ? "cut" : "stretched")}   [L-stick click] flip: {(m_FlipVertically ? "on" : "off")}\n" +
                $"depth: {(m_HasDepth ? "ok" : "waiting")}   left camera: {CameraLabel(m_LeftCamera)}   right camera: {CameraLabel(m_RightCamera)}";
        }

        static string CameraLabel(Meta.XR.PassthroughCameraAccess cameraAccess)
        {
            if (cameraAccess == null)
                return "none";
            if (!cameraAccess.isActiveAndEnabled)
                return "off";
            return cameraAccess.IsPlaying ? "playing" : "starting";
        }
    }
}
