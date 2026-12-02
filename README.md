# QuestDepthColourSync

Two minimal Quest 3 mixed-reality scenes:

1. **1_PassthroughOcclusion**: passthrough, plus one cube using Meta's `Meta/Depth/URP/Occlusion Lit` shader. Depth API is on, so your hand occludes the cube.
2. **2_PassthroughDepthTimestamps**: the same, plus a world-space panel showing
   1. the timestamp of the latest passthrough camera image the app can access (Passthrough Camera API, left camera),
   2. the timestamp of the depth image used for occlusion,
   3. passthrough − depth in ms (latest value and 1 s mean).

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
   - generates Meta's Android manifest
   - creates both scenes in `Assets/QuestDepthColourSync/Scenes`

   Check the Console for `[QuestDepthColourSync]` warnings. A warning means a setting name didn't exist in this SDK version and was skipped.
3. **Run Meta's checks.** Open **Meta > Tools > Project Setup Tool**, go to the Android tab and choose **Fix All**. Repeat until nothing required is left. Don't switch to the Oculus XR plug-in if it suggests that.
4. **Build.** Connect the Quest over USB with developer mode on. Then choose **QuestDepthColourSync > Build and Run scene 1 (occlusion)** or **… scene 2 (timestamps)**. They install as separate apps, *QDCS Occlusion* and *QDCS Timestamps*.
5. **Grant permissions.** In the headset, accept the spatial data permission (depth) and, for scene 2, the headset camera permission.

The cube appears about 60 cm in front of where your head was when the app started, slightly below eye level.

## How the timestamps are read

- **Depth (2):** Meta's `EnvironmentDepthManager` gets depth through Unity's *Meta Quest: Occlusion* OpenXR feature. `DepthTimestampSource` reads the same subsystem's current frame (`XROcclusionSubsystem.TryGetFrame` → `TryGetTimestamp`). From com.unity.xr.meta-openxr 2.5.0, this is the runtime's **capture time**, if the headset runtime supports revision 2 of `XR_META_environment_depth`. The status line shows that revision. On older runtimes it is the predicted display time, and the panel labels it so. The value is in seconds on the OpenXR clock (XrTime).
- **Passthrough (1):** `PassthroughCameraAccess.Timestamp` is a `DateTime`, and Meta doesn't document its clock. A value before the year 2000 is read as an XrTime offset. Otherwise it is read as wall-clock time.
- **Difference (3):**
  - If both timestamps are on XrTime, the difference is a direct subtraction.
  - Otherwise both images' ages are measured at the same moment, each against its own clock, and the difference is depth age − camera age. XrTime "now" comes from `OVRPlugin.GetTimeInSeconds()`.
  - **Check the ages:** they should be tens of milliseconds and positive. If either is hours or negative, that clock was misread and the difference is meaningless.
- `adb logcat -s Unity | findstr QuestDepthColourSync` prints the mean difference and frame rates once per second.

## Files

- `Assets/QuestDepthColourSync/Scripts/`: runtime (`DepthTimestampSource`, `PassthroughTimestampSource`, `TimestampPanel`, `XrClock`, `PermissionRequester`)
- `Assets/QuestDepthColourSync/Editor/ProjectSetup.cs`: menu, project configuration, scene generation, builds
- `Assets/QuestDepthColourSync/Editor/AndroidManifestPermissions.cs`: makes sure `HEADSET_CAMERA` and `USE_SCENE` are in the built manifest
