using System;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEditor.XR.Management;
using UnityEditor.XR.Management.Metadata;
using UnityEditor.XR.OpenXR.Features;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using UnityEngine.XR.OpenXR;

namespace QuestDepthColourSync.Editor
{
    /// <summary>
    /// One-click project configuration and scene generation. Menu: QuestDepthColourSync.
    /// Everything here is idempotent: running it again re-applies the settings and regenerates both scenes.
    /// </summary>
    static class ProjectSetup
    {
        const string k_Menu = "QuestDepthColourSync/";
        const string k_Root = "Assets/QuestDepthColourSync";
        const string k_ScenesDir = k_Root + "/Scenes";
        const string k_SettingsDir = k_Root + "/Settings";
        const string k_MaterialsDir = k_Root + "/Materials";
        public const string Scene1Path = k_ScenesDir + "/1_PassthroughOcclusion.unity";
        public const string Scene2Path = k_ScenesDir + "/2_PassthroughDepthTimestamps.unity";
        public const string Scene3Path = k_ScenesDir + "/3_CameraImageOverlay.unity";
        public const string Scene4Path = k_ScenesDir + "/4_CameraImageInCutout.unity";
        const string k_MaterialPath = k_MaterialsDir + "/OcclusionCube.mat";
        const string k_ProjectorMaterialPath = k_MaterialsDir + "/PcaProjector.mat";
        const string k_ProjectorShaderName = "QuestDepthColourSync/PcaProjector";
        const string k_CutoutFillMaterialPath = k_MaterialsDir + "/PcaCutoutFill.mat";
        const string k_CutoutFillShaderName = "QuestDepthColourSync/PcaCutoutFill";

        const string k_ApplicationId = "com.questdepthcoloursync.app";
        const string k_ProductName = "QuestDepthColourSync";

        // OVRCameraRig.prefab in com.meta.xr.sdk.core (GUID as referenced by Meta's Depth API sample scenes).
        const string k_OvrCameraRigPrefabGuid = "126d619cf4daa52469682f85c1378b4a";
        const string k_OcclusionShaderName = "Meta/Depth/URP/Occlusion Lit";
        const string k_XrLoaderSettingsKey = "com.unity.xr.management.loader_settings";
        const string k_OpenXRLoaderType = "UnityEngine.XR.OpenXR.OpenXRLoader";

        // OpenXR features for Android, matching Meta's Depth API (v209) and Passthrough Camera API samples.
        static readonly (string id, bool enabled)[] k_OpenXRFeatures =
        {
            ("com.meta.openxr.feature.metaxr", true),                        // Meta XR feature (OVRPlugin on OpenXR)
            ("com.meta.openxr.feature.foveation", true),
            ("com.meta.openxr.feature.subsampledLayout", true),
            ("com.unity.openxr.feature.input.oculustouch", true),
            ("com.unity.openxr.feature.arfoundation-meta-session", true),    // Meta Quest: Session
            ("com.unity.openxr.feature.arfoundation-meta-occlusion", true),  // Meta Quest: Occlusion (depth provider)
            ("MetaOpenXR-OpenXRLifeCycle", true),
            ("com.unity.openxr.feature.metaquest", false),                   // both Meta samples leave this off
            ("com.unity.openxr.feature.arfoundation-meta-camera", false),    // the Passthrough Camera API owns the cameras
            (DepthTimestampHookFeature.FeatureId, true),                     // reads depth image timestamps (this project)
        };

        // ---------------------------------------------------------------- menu

        [MenuItem(k_Menu + "Run full setup (configure project + create scenes)", priority = 0)]
        static void RunFullSetup()
        {
            ConfigureProject();
            CreateScenes();
            Debug.Log("[QuestDepthColourSync] Full setup finished. Next: Window > Meta > Tools > Project Setup Tool > Fix All, then build.");
        }

        [MenuItem(k_Menu + "1. Configure project", priority = 20)]
        static void ConfigureProject()
        {
            SwitchToAndroid();
            ConfigurePlayer();
            ConfigureUrp();
            ConfigureXr();
            ConfigureMetaProjectConfig();
            EnsureMetaAndroidManifest();
            AssetDatabase.SaveAssets();
            Debug.Log("[QuestDepthColourSync] Project configured.");
        }

        [MenuItem(k_Menu + "2. Create scenes", priority = 21)]
        static void CreateScenes()
        {
            EnsureFolder(k_ScenesDir);
            EnsureFolder(k_MaterialsDir);
            var material = GetOrCreateOcclusionMaterial();

            CreateScene(Scene1Path, material, withTimestamps: false, withOverlay: false);
            CreateScene(Scene2Path, material, withTimestamps: true, withOverlay: false);
            CreateScene(Scene3Path, material, withTimestamps: true, withOverlay: true);
            CreateScene(Scene4Path, material, withTimestamps: false, withOverlay: false, withCutoutFill: true);

            EditorBuildSettings.scenes = new[]
            {
                new EditorBuildSettingsScene(Scene1Path, true),
                new EditorBuildSettingsScene(Scene2Path, true),
                new EditorBuildSettingsScene(Scene3Path, true),
                new EditorBuildSettingsScene(Scene4Path, true)
            };

            EditorSceneManager.OpenScene(Scene1Path);
            Debug.Log("[QuestDepthColourSync] Scenes created and added to the build settings.");
        }

        [MenuItem(k_Menu + "Build and Run scene 1 (occlusion)", priority = 40)]
        static void BuildScene1() => BuildAndRun(Scene1Path, ".occlusion", "QDCS Occlusion", "QDCS_Occlusion.apk");

        [MenuItem(k_Menu + "Build and Run scene 2 (timestamps)", priority = 41)]
        static void BuildScene2() => BuildAndRun(Scene2Path, ".timestamps", "QDCS Timestamps", "QDCS_Timestamps.apk");

        [MenuItem(k_Menu + "Build and Run scene 3 (camera image overlay)", priority = 42)]
        static void BuildScene3() => BuildAndRun(Scene3Path, ".overlay", "QDCS Camera Overlay", "QDCS_CameraOverlay.apk");

        [MenuItem(k_Menu + "Build and Run scene 4 (camera image in cutout)", priority = 43)]
        static void BuildScene4() => BuildAndRun(Scene4Path, ".cutout", "QDCS Camera Cutout", "QDCS_CameraCutout.apk");

        // ---------------------------------------------------------------- project settings

        static void SwitchToAndroid()
        {
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.Android)
                EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.Android, BuildTarget.Android);
            EditorUserBuildSettings.androidBuildSubtarget = MobileTextureSubtarget.ASTC;
        }

        static void ConfigurePlayer()
        {
            var android = NamedBuildTarget.Android;
            PlayerSettings.productName = k_ProductName;
            PlayerSettings.SetApplicationIdentifier(android, k_ApplicationId);
            PlayerSettings.SetScriptingBackend(android, ScriptingImplementation.IL2CPP);
            PlayerSettings.SetManagedStrippingLevel(android, ManagedStrippingLevel.Minimal);
            PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
            PlayerSettings.Android.minSdkVersion = (AndroidSdkVersions)32;
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.Android, false);
            PlayerSettings.SetGraphicsAPIs(BuildTarget.Android, new[] { GraphicsDeviceType.Vulkan });
            PlayerSettings.colorSpace = ColorSpace.Linear;
        }

        static void ConfigureUrp()
        {
            var urp = GraphicsSettings.defaultRenderPipeline as UniversalRenderPipelineAsset;
            if (urp == null)
            {
                EnsureFolder(k_SettingsDir);
                var rendererData = ScriptableObject.CreateInstance<UniversalRendererData>();
                AssetDatabase.CreateAsset(rendererData, k_SettingsDir + "/URP_Quest_Renderer.asset");
                urp = UniversalRenderPipelineAsset.Create(rendererData);
                AssetDatabase.CreateAsset(urp, k_SettingsDir + "/URP_Quest.asset");
            }

            urp.msaaSampleCount = 4;
            urp.supportsHDR = false;
            urp.renderScale = 1f;
            EditorUtility.SetDirty(urp);

            GraphicsSettings.defaultRenderPipeline = urp;
            var currentLevel = QualitySettings.GetQualityLevel();
            for (var i = 0; i < QualitySettings.names.Length; i++)
            {
                QualitySettings.SetQualityLevel(i, false);
                QualitySettings.renderPipeline = urp;
            }

            QualitySettings.SetQualityLevel(currentLevel, false);
        }

        static void ConfigureXr()
        {
            // XR Plug-in Management: OpenXR loader for Android.
            EditorBuildSettings.TryGetConfigObject(k_XrLoaderSettingsKey, out XRGeneralSettingsPerBuildTarget perTarget);
            if (perTarget == null)
            {
                var guid = AssetDatabase.FindAssets("t:XRGeneralSettingsPerBuildTarget").FirstOrDefault();
                if (guid != null)
                    perTarget = AssetDatabase.LoadAssetAtPath<XRGeneralSettingsPerBuildTarget>(AssetDatabase.GUIDToAssetPath(guid));
            }

            if (perTarget == null)
            {
                EnsureFolder("Assets/XR");
                perTarget = ScriptableObject.CreateInstance<XRGeneralSettingsPerBuildTarget>();
                AssetDatabase.CreateAsset(perTarget, "Assets/XR/XRGeneralSettingsPerBuildTarget.asset");
            }

            EditorBuildSettings.AddConfigObject(k_XrLoaderSettingsKey, perTarget, true);

            if (!perTarget.HasManagerSettingsForBuildTarget(BuildTargetGroup.Android))
                perTarget.CreateDefaultManagerSettingsForBuildTarget(BuildTargetGroup.Android);

            var general = perTarget.SettingsForBuildTarget(BuildTargetGroup.Android);
            general.InitManagerOnStart = true;
            if (!XRPackageMetadataStore.AssignLoader(general.Manager, k_OpenXRLoaderType, BuildTargetGroup.Android))
                Debug.LogError("[QuestDepthColourSync] Could not assign the OpenXR loader for Android. Enable it in Project Settings > XR Plug-in Management.");
            EditorUtility.SetDirty(perTarget);

            // OpenXR features and render mode.
            FeatureHelpers.RefreshFeatures(BuildTargetGroup.Android);
            foreach (var (id, enabled) in k_OpenXRFeatures)
            {
                var feature = FeatureHelpers.GetFeatureWithIdForBuildTarget(BuildTargetGroup.Android, id);
                if (feature == null)
                {
                    Debug.LogWarning($"[QuestDepthColourSync] OpenXR feature '{id}' not found for Android.");
                    continue;
                }

                if (feature.enabled != enabled)
                {
                    feature.enabled = enabled;
                    EditorUtility.SetDirty(feature);
                }
            }

            var openXrSettings = OpenXRSettings.GetSettingsForBuildTargetGroup(BuildTargetGroup.Android);
            if (openXrSettings != null)
            {
                openXrSettings.renderMode = OpenXRSettings.RenderMode.SinglePassInstanced;
                EditorUtility.SetDirty(openXrSettings);
            }
        }

        static void ConfigureMetaProjectConfig()
        {
            var config = FindOrCreateOvrProjectConfig();
            if (config == null)
            {
                Debug.LogWarning("[QuestDepthColourSync] OVRProjectConfig not found; set passthrough and scene support with Window > Meta > Tools > Project Setup Tool.");
                return;
            }

            // FeatureSupport enum: 0 None, 1 Supported, 2 Required. Field names as serialized by Meta's samples.
            SetSerialized(config, "_insightPassthroughSupport", p => p.intValue = 2);
            SetSerialized(config, "sceneSupport", p => p.intValue = 2);
            SetSerialized(config, "isPassthroughCameraAccessEnabled", p => p.boolValue = true);
            EditorUtility.SetDirty(config);
        }

        static UnityEngine.Object FindOrCreateOvrProjectConfig()
        {
            var asset = AssetDatabase.LoadMainAssetAtPath("Assets/Oculus/OculusProjectConfig.asset");
            if (asset != null)
                return asset;

            var type = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("OVRProjectConfig", false))
                .FirstOrDefault(t => t != null);
            if (type == null)
                return null;

            const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
            var getter = type.GetProperty("CachedProjectConfig", flags)?.GetGetMethod()
                         ?? type.GetMethod("GetProjectConfig", flags, null, Type.EmptyTypes, null);
            return getter?.Invoke(null, null) as UnityEngine.Object;
        }

        static void EnsureMetaAndroidManifest()
        {
            const string manifestPath = "Assets/Plugins/Android/AndroidManifest.xml";
            if (File.Exists(manifestPath))
                return;

            // Meta's tooling writes the Quest-specific manifest entries (VR intent category, supported devices).
            Debug.LogWarning("[QuestDepthColourSync] No Assets/Plugins/Android/AndroidManifest.xml yet. Create it with " +
                             "Window > Meta > Tools > Project Setup Tool > Fix All (or Window > Meta > Tools > Android Manifest Tool).");
        }

        // ---------------------------------------------------------------- scenes

        static Material GetOrCreateOcclusionMaterial()
        {
            var shader = Shader.Find(k_OcclusionShaderName);
            if (shader == null)
            {
                Debug.LogError($"[QuestDepthColourSync] Shader '{k_OcclusionShaderName}' not found. Is the com.meta.xr.depthapi.urp package installed? Falling back to URP/Lit (no occlusion).");
                shader = Shader.Find("Universal Render Pipeline/Lit");
            }

            var material = AssetDatabase.LoadAssetAtPath<Material>(k_MaterialPath);
            if (material == null)
            {
                material = new Material(shader);
                AssetDatabase.CreateAsset(material, k_MaterialPath);
            }
            else
            {
                material.shader = shader;
            }

            material.SetColor("_BaseColor", new Color(0.95f, 0.45f, 0.1f));
            EditorUtility.SetDirty(material);
            return material;
        }

        static void CreateScene(string path, Material cubeMaterial, bool withTimestamps, bool withOverlay, bool withCutoutFill = false)
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            var light = new GameObject("Directional Light").AddComponent<UnityEngine.Light>();
            light.type = LightType.Directional;
            light.transform.rotation = Quaternion.Euler(50f, -30f, 0f);

            var needsCamera = withTimestamps || withCutoutFill;
            var cameraPermissionRequestedByOvrManager = CreateCameraRig(scene, requestCameraPermission: needsCamera, out var rig);

            // Depth API: makes the environment depth texture available to the occlusion shaders.
            // Defaults: soft occlusion, hands NOT removed from depth (so your hand occludes the cube).
            new GameObject("EnvironmentDepthManager").AddComponent<Meta.XR.EnvironmentDepth.EnvironmentDepthManager>();

            // Origin is eye level at app start (tracking origin EyeLevel); +z is forward.
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.name = "OccludedCube";
            cube.transform.position = new Vector3(0f, -0.25f, 0.6f);
            cube.transform.localScale = Vector3.one * 0.2f;
            cube.GetComponent<Renderer>().sharedMaterial = cubeMaterial;

            if (withTimestamps)
            {
                var leftCamera = CreateTimestampObjects(addPermissionFallback: !cameraPermissionRequestedByOvrManager);
                if (withOverlay)
                    CreateOverlayObjects(leftCamera, FindCenterEye(rig));
            }

            if (withCutoutFill)
                CreateCutoutFillObjects(cube.GetComponent<Renderer>(), cubeMaterial, FindCenterEye(rig),
                    addPermissionFallback: !cameraPermissionRequestedByOvrManager);

            EditorSceneManager.SaveScene(scene, path);
        }

        /// <returns>True if OVRManager will request the headset camera permission on startup.</returns>
        static bool CreateCameraRig(Scene scene, bool requestCameraPermission, out GameObject rig)
        {
            var prefab = LoadOvrCameraRigPrefab();
            if (prefab == null)
                throw new InvalidOperationException("OVRCameraRig prefab not found. Is com.meta.xr.sdk.core installed?");

            rig = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);
            rig.name = "OVRCameraRig";

            var manager = rig.GetComponentInChildren<OVRManager>(true);
            var cameraPermissionHandled = false;
            if (manager != null)
            {
                SetSerialized(manager, "isInsightPassthroughEnabled", p => p.boolValue = true);
                SetSerialized(manager, "requestScenePermissionOnStartup", p => p.boolValue = true);
                SetSerialized(manager, "_trackingOriginType", p => p.intValue = 0); // EyeLevel
                cameraPermissionHandled = SetSerialized(manager, "requestPassthroughCameraAccessPermissionOnStartup",
                    p => p.boolValue = requestCameraPermission);
            }
            else
            {
                Debug.LogWarning("[QuestDepthColourSync] OVRManager not found on the camera rig prefab.");
            }

            var passthrough = rig.GetComponent<OVRPassthroughLayer>();
            if (passthrough == null)
                passthrough = rig.AddComponent<OVRPassthroughLayer>();
            SetSerialized(passthrough, "projectionSurfaceType", p => p.intValue = 0); // Reconstructed
            SetSerialized(passthrough, "overlayType", p => p.intValue = 1);           // Underlay

            var centerEye = FindCenterEye(rig);
            if (centerEye != null)
            {
                centerEye.clearFlags = CameraClearFlags.SolidColor;
                centerEye.backgroundColor = new Color(0f, 0f, 0f, 0f); // transparent so passthrough shows
            }

            return requestCameraPermission && cameraPermissionHandled;
        }

        static Camera FindCenterEye(GameObject rig)
        {
            var cameras = rig.GetComponentsInChildren<Camera>(true);
            return cameras.FirstOrDefault(c => c.name == "CenterEyeAnchor") ?? cameras.FirstOrDefault();
        }

        static GameObject LoadOvrCameraRigPrefab()
        {
            var path = AssetDatabase.GUIDToAssetPath(k_OvrCameraRigPrefabGuid);
            var prefab = string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (prefab != null)
                return prefab;

            path = AssetDatabase.FindAssets("OVRCameraRig t:Prefab")
                .Select(AssetDatabase.GUIDToAssetPath)
                .FirstOrDefault(p => Path.GetFileName(p) == "OVRCameraRig.prefab");
            return path == null ? null : AssetDatabase.LoadAssetAtPath<GameObject>(path);
        }

        /// <returns>The left PassthroughCameraAccess.</returns>
        static Meta.XR.PassthroughCameraAccess CreateTimestampObjects(bool addPermissionFallback)
        {
            var cameraGo = new GameObject("PassthroughCameraAccess (Left)");
            var cameraAccess = cameraGo.AddComponent<Meta.XR.PassthroughCameraAccess>();
            cameraAccess.CameraPosition = Meta.XR.PassthroughCameraAccess.CameraPositionType.Left;

            var sources = new GameObject("TimestampSources");
            var passthroughSource = sources.AddComponent<PassthroughTimestampSource>();
            passthroughSource.CameraAccess = cameraAccess;
            var depthSource = sources.AddComponent<DepthTimestampSource>();
            if (addPermissionFallback)
                sources.AddComponent<PermissionRequester>();

            // World-space panel to the right of the cube, facing the start head position.
            var canvasGo = new GameObject("TimestampCanvas", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
            canvasGo.GetComponent<Canvas>().renderMode = UnityEngine.RenderMode.WorldSpace;
            canvasGo.GetComponent<CanvasScaler>().dynamicPixelsPerUnit = 4f;
            var canvasRect = (RectTransform)canvasGo.transform;
            canvasRect.sizeDelta = new Vector2(640f, 400f);
            canvasRect.localScale = Vector3.one * 0.0008f;
            canvasRect.position = new Vector3(0.42f, -0.05f, 0.75f);
            canvasRect.rotation = Quaternion.LookRotation(canvasRect.position - Vector3.zero, Vector3.up);

            var background = new GameObject("Background", typeof(RectTransform), typeof(Image));
            background.transform.SetParent(canvasGo.transform, false);
            Stretch((RectTransform)background.transform, 0f, 1f);
            background.GetComponent<Image>().color = new Color(0f, 0f, 0f, 0.75f);

            var passthroughText = CreateText(canvasGo.transform, "PassthroughTimestamp", 0.72f, 0.97f, 22);
            var depthText = CreateText(canvasGo.transform, "DepthTimestamp", 0.46f, 0.71f, 22);
            var differenceText = CreateText(canvasGo.transform, "Difference", 0.22f, 0.45f, 24);
            var statusText = CreateText(canvasGo.transform, "Status", 0.03f, 0.20f, 16);
            statusText.color = new Color(0.75f, 0.75f, 0.75f);

            canvasGo.AddComponent<TimestampPanel>()
                .Configure(passthroughSource, depthSource, passthroughText, depthText, differenceText, statusText);
            return cameraAccess;
        }

        static void CreateOverlayObjects(Meta.XR.PassthroughCameraAccess leftCamera, Camera centerEye)
        {
            // Right camera: only switched on when the overlay uses one camera per eye (B button).
            var rightGo = new GameObject("PassthroughCameraAccess (Right)");
            var rightCamera = rightGo.AddComponent<Meta.XR.PassthroughCameraAccess>();
            rightCamera.CameraPosition = Meta.XR.PassthroughCameraAccess.CameraPositionType.Right;
            rightCamera.enabled = false;

            // Surface the camera image is projected onto; PcaOverlay keeps it in front of the head.
            var surface = GameObject.CreatePrimitive(PrimitiveType.Quad);
            surface.name = "CameraImageSurface";
            UnityEngine.Object.DestroyImmediate(surface.GetComponent<Collider>());
            var surfaceRenderer = surface.GetComponent<MeshRenderer>();
            surfaceRenderer.sharedMaterial = GetOrCreateProjectorMaterial();
            surfaceRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            surfaceRenderer.receiveShadows = false;

            // Status and controls panel to the left of the cube.
            var canvasGo = new GameObject("OverlayCanvas", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
            canvasGo.GetComponent<Canvas>().renderMode = UnityEngine.RenderMode.WorldSpace;
            canvasGo.GetComponent<CanvasScaler>().dynamicPixelsPerUnit = 4f;
            var canvasRect = (RectTransform)canvasGo.transform;
            canvasRect.sizeDelta = new Vector2(640f, 200f);
            canvasRect.localScale = Vector3.one * 0.0008f;
            canvasRect.position = new Vector3(-0.42f, -0.05f, 0.75f);
            canvasRect.rotation = Quaternion.LookRotation(canvasRect.position - Vector3.zero, Vector3.up);

            var background = new GameObject("Background", typeof(RectTransform), typeof(Image));
            background.transform.SetParent(canvasGo.transform, false);
            Stretch((RectTransform)background.transform, 0f, 1f);
            background.GetComponent<Image>().color = new Color(0f, 0f, 0f, 0.75f);
            var statusText = CreateText(canvasGo.transform, "OverlayStatus", 0.03f, 0.97f, 16);

            var overlay = new GameObject("CameraImageOverlay").AddComponent<PcaOverlay>();
            overlay.Configure(leftCamera, rightCamera, centerEye != null ? centerEye.transform : null, surfaceRenderer, statusText);
        }

        static Material GetOrCreateProjectorMaterial() => GetOrCreateMaterial(k_ProjectorMaterialPath, k_ProjectorShaderName);

        static Material GetOrCreateMaterial(string path, string shaderName)
        {
            var shader = Shader.Find(shaderName);
            if (shader == null)
            {
                Debug.LogError($"[QuestDepthColourSync] Shader '{shaderName}' not found; check the Console for shader errors.");
                return null;
            }

            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (material == null)
            {
                material = new Material(shader);
                AssetDatabase.CreateAsset(material, path);
            }
            else
            {
                material.shader = shader;
            }

            EditorUtility.SetDirty(material);
            return material;
        }

        static void CreateCutoutFillObjects(Renderer cubeRenderer, Material cubeMaterial, Camera centerEye, bool addPermissionFallback)
        {
            // Second material on the cube: runs after the occlusion shader and fills the cutout with the camera image.
            cubeRenderer.sharedMaterials = new[] { cubeMaterial, GetOrCreateMaterial(k_CutoutFillMaterialPath, k_CutoutFillShaderName) };

            var leftGo = new GameObject("PassthroughCameraAccess (Left)");
            var leftCamera = leftGo.AddComponent<Meta.XR.PassthroughCameraAccess>();
            leftCamera.CameraPosition = Meta.XR.PassthroughCameraAccess.CameraPositionType.Left;

            // Right camera: only switched on when using one camera per eye (B button).
            var rightGo = new GameObject("PassthroughCameraAccess (Right)");
            var rightCamera = rightGo.AddComponent<Meta.XR.PassthroughCameraAccess>();
            rightCamera.CameraPosition = Meta.XR.PassthroughCameraAccess.CameraPositionType.Right;
            rightCamera.enabled = false;

            if (addPermissionFallback)
                leftGo.AddComponent<PermissionRequester>();

            // Status and controls panel to the left of the cube.
            var canvasGo = new GameObject("CutoutFillCanvas", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
            canvasGo.GetComponent<Canvas>().renderMode = UnityEngine.RenderMode.WorldSpace;
            canvasGo.GetComponent<CanvasScaler>().dynamicPixelsPerUnit = 4f;
            var canvasRect = (RectTransform)canvasGo.transform;
            canvasRect.sizeDelta = new Vector2(640f, 200f);
            canvasRect.localScale = Vector3.one * 0.0008f;
            canvasRect.position = new Vector3(-0.42f, -0.05f, 0.75f);
            canvasRect.rotation = Quaternion.LookRotation(canvasRect.position - Vector3.zero, Vector3.up);

            var background = new GameObject("Background", typeof(RectTransform), typeof(Image));
            background.transform.SetParent(canvasGo.transform, false);
            Stretch((RectTransform)background.transform, 0f, 1f);
            background.GetComponent<Image>().color = new Color(0f, 0f, 0f, 0.75f);
            var statusText = CreateText(canvasGo.transform, "CutoutFillStatus", 0.03f, 0.97f, 16);

            new GameObject("CameraImageInCutout").AddComponent<PcaCutoutFill>()
                .Configure(leftCamera, rightCamera, centerEye != null ? centerEye.transform : null, cubeRenderer, statusText);
        }

        static Text CreateText(Transform parent, string name, float anchorMinY, float anchorMaxY, int fontSize)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Text));
            go.transform.SetParent(parent, false);
            Stretch((RectTransform)go.transform, anchorMinY, anchorMaxY, 20f);
            var text = go.GetComponent<Text>();
            text.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            text.fontSize = fontSize;
            text.color = Color.white;
            text.alignment = TextAnchor.UpperLeft;
            text.horizontalOverflow = HorizontalWrapMode.Wrap;
            text.verticalOverflow = VerticalWrapMode.Overflow;
            text.supportRichText = false;
            text.text = name;
            return text;
        }

        static void Stretch(RectTransform rect, float anchorMinY, float anchorMaxY, float horizontalPadding = 0f)
        {
            rect.anchorMin = new Vector2(0f, anchorMinY);
            rect.anchorMax = new Vector2(1f, anchorMaxY);
            rect.offsetMin = new Vector2(horizontalPadding, 0f);
            rect.offsetMax = new Vector2(-horizontalPadding, 0f);
        }

        // ---------------------------------------------------------------- build

        static void BuildAndRun(string scenePath, string idSuffix, string productName, string apkName)
        {
            if (!File.Exists(scenePath))
            {
                EditorUtility.DisplayDialog("QuestDepthColourSync", $"{scenePath} does not exist. Run 'Run full setup' first.", "OK");
                return;
            }

            if (EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo() == false)
                return;

            var android = NamedBuildTarget.Android;
            var previousId = PlayerSettings.GetApplicationIdentifier(android);
            var previousName = PlayerSettings.productName;
            try
            {
                // Separate package names so both apps can be installed side by side.
                PlayerSettings.SetApplicationIdentifier(android, k_ApplicationId + idSuffix);
                PlayerSettings.productName = productName;

                Directory.CreateDirectory("Builds");
                var options = new BuildPlayerOptions
                {
                    scenes = new[] { scenePath },
                    locationPathName = Path.Combine("Builds", apkName),
                    target = BuildTarget.Android,
                    targetGroup = BuildTargetGroup.Android,
                    options = BuildOptions.AutoRunPlayer
                };
                var report = BuildPipeline.BuildPlayer(options);
                Debug.Log($"[QuestDepthColourSync] Build {report.summary.result}: {options.locationPathName} " +
                          $"({report.summary.totalErrors} errors, {report.summary.totalWarnings} warnings)");
            }
            finally
            {
                PlayerSettings.SetApplicationIdentifier(android, previousId);
                PlayerSettings.productName = previousName;
            }
        }

        // ---------------------------------------------------------------- helpers

        /// <returns>False (with a warning) if the property does not exist in this SDK version.</returns>
        static bool SetSerialized(UnityEngine.Object target, string propertyPath, Action<SerializedProperty> set)
        {
            var serialized = new SerializedObject(target);
            var property = serialized.FindProperty(propertyPath);
            if (property == null)
            {
                Debug.LogWarning($"[QuestDepthColourSync] {target.GetType().Name}.{propertyPath} not found in this SDK version; skipped.");
                return false;
            }

            set(property);
            serialized.ApplyModifiedPropertiesWithoutUndo();
            return true;
        }

        static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path))
                return;

            var parent = Path.GetDirectoryName(path)?.Replace('\\', '/');
            if (!string.IsNullOrEmpty(parent))
                EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
        }
    }
}
