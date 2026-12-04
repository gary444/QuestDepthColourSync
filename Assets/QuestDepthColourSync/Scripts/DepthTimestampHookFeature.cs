using System;
using System.Runtime.InteropServices;
using System.Threading;
using AOT;
using UnityEngine;
using UnityEngine.XR.OpenXR.Features;
#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.XR.OpenXR.Features;
#endif

namespace QuestDepthColourSync
{
    /// <summary>
    /// Observes every xrAcquireEnvironmentDepthImageMETA call that Meta's depth manager makes (through Unity's
    /// "Meta Quest: Occlusion" feature) and records that image's timestamps. It never acquires an image itself:
    /// OpenXR allows only one acquire per frame, and that one belongs to the depth manager.
    ///
    /// How: OpenXR features can wrap xrGetInstanceProcAddr. This one returns its own function for
    /// xrAcquireEnvironmentDepthImageMETA, which calls the real function and then reads the result.
    /// If the runtime supports revision 2 of XR_META_environment_depth, Unity's Meta OpenXR package chains an
    /// XrEnvironmentDepthImageTimestampMETA to the image, whose captureTime is read here.
    /// The acquire's displayTime (predicted display time) is always recorded as well.
    /// </summary>
#if UNITY_EDITOR
    [OpenXRFeature(
        UiName = "QuestDepthColourSync: Depth timestamp hook",
        Desc = "Reads the timestamps of each environment depth image acquired by the depth manager.",
        Company = "QuestDepthColourSync",
        Version = "0.1.0",
        BuildTargetGroups = new[] { BuildTargetGroup.Android, BuildTargetGroup.Standalone },
        Category = FeatureCategory.Feature,
        Priority = int.MinValue, // hooked first = closest to the runtime, so every caller's lookup passes through it
        FeatureId = FeatureId)]
#endif
    public class DepthTimestampHookFeature : OpenXRFeature
    {
        public const string FeatureId = "com.questdepthcoloursync.depth-timestamp-hook";

        const string k_AcquireFunctionName = "xrAcquireEnvironmentDepthImageMETA";
        const int k_XrSuccess = 0;
        const int k_TypeDepthImageTimestamp = 1000291008; // XR_TYPE_ENVIRONMENT_DEPTH_IMAGE_TIMESTAMP_META

        // Struct offsets (64-bit). XrEnvironmentDepthImageAcquireInfoMETA: type, next, space, displayTime.
        const int k_AcquireInfoDisplayTimeOffset = 24;
        // XrEnvironmentDepthImageMETA: type, next, swapchainIndex, nearZ, farZ, views[2].
        const int k_NextOffset = 8;
        const int k_ImageSwapchainIndexOffset = 16;
        // XrEnvironmentDepthImageTimestampMETA: type, next, captureTime.
        const int k_TimestampCaptureTimeOffset = 16;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        delegate int GetInstanceProcAddrDelegate(ulong instance, IntPtr name, IntPtr function);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        delegate int AcquireDepthImageDelegate(ulong provider, IntPtr acquireInfo, IntPtr image);

        // Delegates are kept in static fields so the garbage collector never frees them while native code holds them.
        static readonly GetInstanceProcAddrDelegate s_HookedGetInstanceProcAddr = HookedGetInstanceProcAddr;
        static readonly AcquireDepthImageDelegate s_HookedAcquire = HookedAcquire;
        static GetInstanceProcAddrDelegate s_NextGetInstanceProcAddr;
        static AcquireDepthImageDelegate s_OriginalAcquire;
        static IntPtr s_HookedAcquirePtr;
        static int s_MainThreadId = -1;

        /// <summary>True once Unity has installed this feature's xrGetInstanceProcAddr hook.</summary>
        public static bool HookInstalled { get; private set; }

        /// <summary>True once something looked up xrAcquireEnvironmentDepthImageMETA through the hook.</summary>
        public static bool AcquireHooked { get; private set; }

        /// <summary>Number of successful acquires (one per rendered frame while depth is running).</summary>
        public static long AcquireCount { get; private set; }

        /// <summary>XrResult of the latest acquire (0 = success, 1000291000 = no depth yet).</summary>
        public static int LastResult { get; private set; }

        /// <summary>Capture time of the latest acquired depth image, ns on the XrTime clock; 0 if not provided.</summary>
        public static long LastCaptureTimeNs { get; private set; }

        /// <summary>displayTime passed to the latest acquire (predicted display time of the frame), ns XrTime.</summary>
        public static long LastDisplayTimeNs { get; private set; }

        public static uint LastSwapchainIndex { get; private set; }

        /// <summary>
        /// Raised on the main thread right after each successful acquire, i.e. at the moment Meta's depth manager
        /// takes the depth image it will render this frame's occlusion with.
        /// </summary>
        public static event Action DepthImageAcquired;

        protected override IntPtr HookGetInstanceProcAddr(IntPtr func)
        {
            try
            {
                s_MainThreadId = Thread.CurrentThread.ManagedThreadId;
                s_NextGetInstanceProcAddr = Marshal.GetDelegateForFunctionPointer<GetInstanceProcAddrDelegate>(func);
                HookInstalled = true;
                return Marshal.GetFunctionPointerForDelegate(s_HookedGetInstanceProcAddr);
            }
            catch (Exception e)
            {
                Debug.LogError($"[QuestDepthColourSync] Could not install the depth timestamp hook: {e}");
                return func;
            }
        }

        [MonoPInvokeCallback(typeof(GetInstanceProcAddrDelegate))]
        static int HookedGetInstanceProcAddr(ulong instance, IntPtr name, IntPtr function)
        {
            var result = s_NextGetInstanceProcAddr(instance, name, function);
            try
            {
                if (result != k_XrSuccess || name == IntPtr.Zero || function == IntPtr.Zero)
                    return result;
                if (Marshal.PtrToStringAnsi(name) != k_AcquireFunctionName)
                    return result;

                var original = Marshal.ReadIntPtr(function);
                if (original == IntPtr.Zero)
                    return result;

                if (s_HookedAcquirePtr == IntPtr.Zero)
                    s_HookedAcquirePtr = Marshal.GetFunctionPointerForDelegate(s_HookedAcquire);
                if (original == s_HookedAcquirePtr)
                    return result;

                s_OriginalAcquire = Marshal.GetDelegateForFunctionPointer<AcquireDepthImageDelegate>(original);
                Marshal.WriteIntPtr(function, s_HookedAcquirePtr);
                AcquireHooked = true;
            }
            catch (Exception e)
            {
                Debug.LogError($"[QuestDepthColourSync] Depth timestamp hook lookup failed: {e}");
            }

            return result;
        }

        [MonoPInvokeCallback(typeof(AcquireDepthImageDelegate))]
        static int HookedAcquire(ulong provider, IntPtr acquireInfo, IntPtr image)
        {
            var original = s_OriginalAcquire;
            if (original == null)
                return -1; // XR_ERROR_VALIDATION_FAILURE; cannot happen once the hook is installed

            var result = original(provider, acquireInfo, image);
            try
            {
                LastResult = result;
                // Success codes other than XR_SUCCESS (e.g. "no depth yet") leave the output unchanged.
                if (result != k_XrSuccess || image == IntPtr.Zero)
                    return result;

                if (acquireInfo != IntPtr.Zero)
                    LastDisplayTimeNs = Marshal.ReadInt64(acquireInfo, k_AcquireInfoDisplayTimeOffset);
                LastSwapchainIndex = unchecked((uint)Marshal.ReadInt32(image, k_ImageSwapchainIndexOffset));

                long captureTimeNs = 0;
                var next = Marshal.ReadIntPtr(image, k_NextOffset);
                for (var guard = 0; next != IntPtr.Zero && guard < 16; guard++)
                {
                    if (Marshal.ReadInt32(next) == k_TypeDepthImageTimestamp)
                    {
                        captureTimeNs = Marshal.ReadInt64(next, k_TimestampCaptureTimeOffset);
                        break;
                    }

                    next = Marshal.ReadIntPtr(next, k_NextOffset);
                }

                LastCaptureTimeNs = captureTimeNs;
                AcquireCount++;

                if (Thread.CurrentThread.ManagedThreadId == s_MainThreadId)
                    DepthImageAcquired?.Invoke();
            }
            catch (Exception e)
            {
                // Never let an exception cross back into native code.
                Debug.LogError($"[QuestDepthColourSync] Depth timestamp hook failed: {e}");
            }

            return result;
        }
    }
}
