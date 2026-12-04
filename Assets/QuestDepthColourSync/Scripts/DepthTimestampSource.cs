using System;
using UnityEngine;
using UnityEngine.XR.OpenXR;

namespace QuestDepthColourSync
{
    /// <summary>
    /// Timestamp of the environment depth image Meta's EnvironmentDepthManager uses for occlusion.
    ///
    /// Values come from <see cref="DepthTimestampHookFeature"/>, which observes the depth manager's own acquire call.
    /// (Asking the occlusion subsystem for a frame ourselves is not possible: OpenXR allows one acquire per frame,
    /// only between xrBeginFrame and xrEndFrame, and the depth manager already makes it.)
    ///
    /// Capture time requires a runtime that supports revision 2 of XR_META_environment_depth. Otherwise the
    /// predicted display time of the frame is reported instead, and labelled as such.
    /// </summary>
    public class DepthTimestampSource : MonoBehaviour
    {
        public enum TimestampKind
        {
            None,
            CaptureTime,
            PredictedDisplayTime
        }

        const string k_DepthExtension = "XR_META_environment_depth";

        long m_LastTimestampNs;

        /// <summary>True once at least one depth timestamp has been read.</summary>
        public bool HasValue { get; private set; }

        /// <summary>Latest depth timestamp in seconds on the XrTime clock.</summary>
        public double TimestampSeconds { get; private set; }

        public TimestampKind Kind { get; private set; }

        /// <summary>
        /// Predicted display time (seconds, XrTime) of the frame that renders occlusion with this depth image.
        /// Display time minus a capture time = that image's age when it reaches the display.
        /// </summary>
        public double DisplayTimeSeconds { get; private set; }

        /// <summary>Revision of XR_META_environment_depth reported by the runtime (2+ provides capture times).</summary>
        public uint ExtensionVersion { get; private set; }

        /// <summary>Number of distinct depth images seen.</summary>
        public int FrameCount { get; private set; }

        public string Status { get; private set; } = "waiting for first depth image";

        /// <summary>Raised on the main thread when a depth image has just been acquired for rendering.</summary>
        public event Action Updated;

        void OnEnable() => DepthTimestampHookFeature.DepthImageAcquired += OnDepthImageAcquired;

        void OnDisable() => DepthTimestampHookFeature.DepthImageAcquired -= OnDepthImageAcquired;

        void Update()
        {
            if (!DepthTimestampHookFeature.HookInstalled)
                Status = "timestamp hook not active: run QuestDepthColourSync > 1. Configure project, then rebuild";
            else if (!DepthTimestampHookFeature.AcquireHooked)
                Status = "hook active, but nothing has looked up the depth acquire function";
            else if (DepthTimestampHookFeature.AcquireCount == 0)
                Status = $"no depth image acquired yet (last result {DepthTimestampHookFeature.LastResult})";
        }

        void OnDepthImageAcquired()
        {
            if (ExtensionVersion == 0)
                ExtensionVersion = OpenXRRuntime.GetExtensionVersion(k_DepthExtension);

            long timestampNs;
            var captureTimeNs = DepthTimestampHookFeature.LastCaptureTimeNs;
            if (captureTimeNs > 0)
            {
                timestampNs = captureTimeNs;
                Kind = TimestampKind.CaptureTime;
                Status = "ok";
            }
            else
            {
                timestampNs = DepthTimestampHookFeature.LastDisplayTimeNs;
                Kind = TimestampKind.PredictedDisplayTime;
                Status = $"runtime gives no capture time (extension rev {ExtensionVersion}; needs 2)";
            }

            if (timestampNs <= 0)
                return;

            if (timestampNs != m_LastTimestampNs)
            {
                m_LastTimestampNs = timestampNs;
                FrameCount++;
            }

            TimestampSeconds = timestampNs * 1e-9;
            DisplayTimeSeconds = DepthTimestampHookFeature.LastDisplayTimeNs * 1e-9;
            HasValue = true;
            Updated?.Invoke();
        }
    }
}
