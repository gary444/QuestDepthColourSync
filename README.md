# QuestDepthColourSync

Four minimal Quest 3 mixed-reality scenes:

1. **1_PassthroughOcclusion**: passthrough, plus one cube using Meta's `Meta/Depth/URP/Occlusion Lit` shader. Depth API is on, so your hand occludes the cube.
2. **2_PassthroughDepthTimestamps**: the same, plus a world-space panel showing
   1. the timestamp of the latest passthrough camera image the app can access (Passthrough Camera API, left camera),
   2. the timestamp of the depth image used for occlusion,
   3. passthrough − depth in ms (latest value and 1 s mean).
   Each image's age is shown both now and at display time (the predicted display time of the frame that uses it).
3. **3_CameraImageOverlay**: the same as scene 2, plus the camera image overlaid on the system passthrough in greyscale bands, so you can see how far it lags (see below).
4. **4_CameraImageInCutout**: like scene 1, but where your hand occludes the cube, the hole shows the camera image (Passthrough Camera API) instead of the system passthrough (see below).

## Versions

| | |
|---|---|
| Unity | 6000.3.29f1 (6.3 LTS), with Android Build Support (OpenJDK, Android SDK & NDK) |
| Meta XR Core SDK / MR Utility Kit | 209.0.0 |
| Unity OpenXR: Meta | 2.7.0 (provides runtime depth capture timestamps) |
| Depth API URP shaders | `com.meta.xr.depthapi.urp` from oculus-samples/Unity-DepthAPI, pinned commit |
| Render pipeline | URP 17.3 |
| Headset | Quest 3, Horizon OS v81 or later (needed for PassthroughCameraAccess) |

Git must be on your PATH, because Unity fetches the depth shader package from GitHub.

## Setup

1. **Open the project.** Use Unity Hub > Add > this folder, with 6000.3.29f1. The first open resolves the packages and takes a while. If Meta's SDK asks whether to use OpenXR, choose **OpenXR**. If Unity asks to restart for the input system, say yes.
2. **Run the setup script.** Choose **QuestDepthColourSync > Run full setup**. This does the following:
   - switches to Android and sets IL2CPP, ARM64, Vulkan, Linear colour and min API 32
   - creates a URP asset (4× MSAA, no HDR)
   - assigns the OpenXR loader and enables the same OpenXR features as Meta's Depth API and Passthrough Camera samples
   - sets passthrough and scene support to Required, and turns on passthrough camera access
   - creates both scenes in `Assets/QuestDepthColourSync/Scenes`

   Check the Console for `[QuestDepthColourSync]` warnings. A warning means a setting name didn't exist in this SDK version and was skipped.
3. **Run Meta's checks.** Open **Window > Meta > Tools > Project Setup Tool** (or Edit > Project Settings > Meta XR), go to the Android tab and choose **Fix All**. Repeat until nothing required is left. Don't switch to the Oculus XR plug-in if it suggests that. This also creates `Assets/Plugins/Android/AndroidManifest.xml`.
4. **Build.** Connect the Quest over USB with developer mode on. Then choose **QuestDepthColourSync > Build and Run scene 1 (occlusion)**, **… scene 2 (timestamps)** or **… scene 3 (camera image overlay)** or **… scene 4 (camera image in cutout)**. They install as separate apps, *QDCS Occlusion*, *QDCS Timestamps*, *QDCS Camera Overlay* and *QDCS Camera Cutout*.
5. **Grant permissions.** In the headset, accept the spatial data permission (depth) and, for scene 2, the headset camera permission.

The cube appears about 60 cm in front of where your head was when the app started, slightly below eye level.

## How the timestamps are read

- **Depth (2):** Meta's `EnvironmentDepthManager` gets depth through Unity's *Meta Quest: Occlusion* OpenXR feature, which calls `xrAcquireEnvironmentDepthImageMETA` once per frame in `Application.onBeforeRender`. OpenXR allows only that one call per frame, so the app can't ask for the frame itself. Instead, the project's own OpenXR feature, **QuestDepthColourSync: Depth timestamp hook** (`DepthTimestampHookFeature`), wraps `xrGetInstanceProcAddr` and observes that call. It reads the `captureTime` from the `XrEnvironmentDepthImageTimestampMETA` that Unity's Meta OpenXR package (2.5.0+) chains to the image. That only happens if the headset runtime supports revision 2 of `XR_META_environment_depth`; the status line shows the revision. Otherwise the frame's predicted display time is shown, labelled as not being a capture time. Values are in seconds on the OpenXR clock (XrTime).
- **Pairing:** at the moment each depth image is acquired for rendering, the latest camera image timestamp is read. That gives one pair per rendered frame.
- **Passthrough (1):** `PassthroughCameraAccess.Timestamp` is a `DateTime`, and Meta doesn't document its clock. A value before the year 2000 is read as an XrTime offset. Otherwise it is read as wall-clock time.
- **Difference (3):**
  - If both timestamps are on XrTime, the difference is a direct subtraction.
  - Otherwise both images' ages are measured at the same moment, each against its own clock, and the difference is depth age − camera age. XrTime "now" comes from `OVRPlugin.GetTimeInSeconds()`.
  - **Check the ages:** they should be tens of milliseconds and positive. If either is hours or negative, that clock was misread and the difference is meaningless.
- `adb logcat -s Unity | findstr QuestDepthColourSync` prints the mean difference and frame rates once per second.

## Scene 3: camera image overlay

The left camera's image is projected onto a plane in front of your head and drawn in greyscale bands. The system passthrough shows through the gaps. The bands are fixed in the camera image, so they sit at the plane's depth in both eyes.

| Control | Effect |
|---|---|
| A | **Head-locked** (image projected from where the camera is now) ↔ **world-locked** (from where it was at capture, `GetCameraPose()`) |
| B | One camera for both eyes ↔ left camera for the left eye, right camera for the right eye |
| X | Horizontal bands (best for side-to-side head turns) ↔ vertical bands |
| Y | Overlay on/off |
| Left stick click | Flip the camera image vertically (in case it is upside down) |
| Right stick up/down | Plane distance (the depth at which the image lines up) |
| Right stick left/right | Number of bands |

How to read it:
- **Head-locked:** turning your head makes the camera image lag behind the passthrough by roughly its "age at display" (panel line 1). The passthrough is re-projected to your head pose at display time, so it is the stable reference.
- **World-locked:** head motion is compensated, as Meta's depth manager does for depth, so turning your head should show little lag. A moving hand still lags. Its edge in the bands should line up with the cube's occlusion cutout, because the camera and depth images are captured within about 1 ms of each other.
- **First check:** keep your head still and press A. The image should not move. If it jumps, the capture pose (MRUK) and the current pose (camera rig) are not in the same space.
- The image only lines up at the plane's distance. The camera isn't at your eye, so nearer and farther things show parallax error. Set the distance to the wall for head turns, and to your hand's distance for hand tests.

## Scene 4: camera image in the depth cutout

The system passthrough stays as in scene 1. Only where your hand (or anything else) occludes the cube does the hole show the camera image. Your hand inside the cube's outline then comes from the camera, and outside it from the system passthrough, so you can compare them across the cube's edge.

How: the cube has a second material, `PcaCutoutFill`, that runs after Meta's occlusion shader on the same geometry. The occlusion shader writes premultiplied colour with alpha = how visible the cube is (0 where occluded). The second pass blends the camera image *under* that (`Blend OneMinusDstAlpha One`), the way the compositor puts passthrough under an app, so it only appears where the cube was occluded.

Projection (right trigger to switch):
- **Depth, per pixel (default).** The pixel's point on the cube is projected into the environment depth image with the same matrix Meta's occlusion shader uses, so it reads the same depth texel that decided the cutout. The real surface lies on the depth camera's ray through that point, at the depth read there. That world point is then projected into the camera image. This lines up at every distance, and also shows the right background in the soft edge of the cutout. Depth is point-sampled, so the low depth resolution shows as small steps at the hand's edge. Pixels without valid depth (outside the depth image) show the system passthrough.
- **Plane.** As in scene 3: each eye's ray through a pixel meets a plane at an adjustable distance in front of your head, and that point is projected into the camera image. Exact only at the plane's distance.

The depth image comes from the depth frame's own head pose, so with fast head movement the fill shares the occlusion cutout's head-motion error: it matches the cutout, not necessarily your current view.

| Control | Effect |
|---|---|
| A | **World-locked** (capture pose, default) ↔ **head-locked** (current pose) |
| B | One camera for both eyes ↔ left camera for the left eye, right camera for the right eye |
| X | Fill on ↔ off (cutout shows the system passthrough, as in scene 1) |
| Y | Colour → greyscale → distance bands (10 cm bands of the reprojected point's distance from your eye; on your hand they should follow its surface, to check the depth reconstruction) |
| Right trigger | Projection: **depth, per pixel** (default) ↔ **plane** |
| Left stick click | Flip the camera image vertically |
| Right stick click | Colour conversion Rec.709 → app gamut on ↔ off (see below) |
| Right stick up/down | Plane distance (default 0.5 m), plane projection only: set it to your hand's distance |
| Left trigger | Lens distortion: **off** (pinhole, as MRUK; default) → **manual** → **device** (Camera2 `LENS_DISTORTION`) |
| Left stick up/down, left/right | Manual mode: k1, k2 (both cameras; slow near the centre of the stick, faster at full deflection) |
| Right grip | Reset k1, k2 to 0 |
| Left grip | Camera metadata panel ↔ controls panel |

Lens distortion: MRUK projects into the camera image with a pure pinhole model (focal length, principal point, crop). If the camera images still contain lens distortion, the fill drifts away from the cutout towards the edges of the view, even with everything still. The fill shader can add a Brown–Conrady model (k1, k2, k3, p1, p2, in OpenCV / Android order, for normalised coordinates with y down) in the projection step. It is the forward model, ideal → distorted, which is what a backward lookup needs, so nothing has to be inverted. Manual mode is for testing the explanation by eye: adjust k1 (then k2) until the fill lines up with the system passthrough near the edges. The values it finds also absorb other errors, such as a wrong focal length, so treat them as a diagnosis, not a calibration; a ChArUco calibration of recorded camera frames is the reliable way.

Camera metadata panel: for each camera Camera2 lists, it shows `LENS_DISTORTION` (and the old `LENS_RADIAL_DISTORTION`), `LENS_INTRINSIC_CALIBRATION`, the pre-correction vs. active pixel arrays, the available distortion-correction modes, the lens pose and Meta's position tag (0 left, 1 right), next to MRUK's intrinsics and the stream and texture sizes. If the pre-correction array differs from the active array, or modes other than 0 (off) are listed, the camera pipeline corrects distortion itself. The same text is written to the log once (`adb logcat -s Unity`).

Colour: camera images use Rec.709/sRGB primaries, but OVRManager declares the app's colours as P3 by default, and the compositor converts them to the display on that basis. Unconverted, the camera image is shown over-saturated. The fill shader therefore converts the (linear) camera colours with a 3×3 matrix to the gamut OVRManager reports at runtime (P3 or Rec.2020; computed from the primaries). The brightness curve needs no correction: MRUK's camera texture is sRGB, so sampling returns linear values. Remaining differences in exposure, white balance or tone are likely due to the camera's own image processing, which differs from the system passthrough's.

World-locked is the default because it matches how depth is handled: the depth image is also placed with its capture pose. With depth projection this is the consistent combination: depth and camera image are captured within about 1 ms, so both describe the same moment. With plane projection the image only lines up exactly at the plane's distance, because the camera isn't at your eye.

The `Unused` folder in the project root holds an earlier version of scene 4 that built a mesh from the depth image. It didn't work, and its shader doesn't compile for Quest. It sits outside `Assets`, so Unity ignores it; delete it if you don't need it.

## Files

- `Assets/QuestDepthColourSync/Scripts/`: runtime (`DepthTimestampHookFeature`, `DepthTimestampSource`, `PassthroughTimestampSource`, `TimestampPanel`, `PcaOverlay`, `PcaCutoutFill`, `PcaProjection`, `CameraCharacteristicsReader`, `XrClock`, `PermissionRequester`)
- `Assets/QuestDepthColourSync/Shaders/PcaProjector.shader`: scene 3; projects the camera image (same maths as MRUK's `WorldToViewportPoint`), in greyscale bands
- `Assets/QuestDepthColourSync/Shaders/PcaCutoutFill.shader`: scene 4; fills the cube's occlusion cutout with the camera image, reprojected per pixel through the environment depth image (or a plane)
- `Assets/QuestDepthColourSync/Editor/ProjectSetup.cs`: menu, project configuration, scene generation, builds
- `Assets/QuestDepthColourSync/Editor/AndroidManifestPermissions.cs`: makes sure `HEADSET_CAMERA` and `USE_SCENE` are in the built manifest
