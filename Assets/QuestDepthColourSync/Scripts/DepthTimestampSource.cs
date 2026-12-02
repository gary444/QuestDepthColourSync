using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.XR.ARSubsystems;
using UnityEngine.XR.OpenXR;

namespace QuestDepthColourSync
{
    /// <summary>
    /// Reads the timestamp of the environment depth frame that the occlusion subsystem currently provides.
    ///
    /// With the OpenXR provider, Meta's EnvironmentDepthManager gets its depth from Unity's
    /// "Meta Quest: Occlusion" feature (com.unity.xr.meta-openxr). From version 2.5.0 that subsystem reports the
    /// runtime's capture time for each depth image when the runtime supports revision 2 of
    /// XR_META_environment_depth; on older runtimes it reports the predicted display time instead.
    /// If neither is available, a new depth frame is detected from its pose changing and stamped with its
    /// arrival time on the XrTime clock.
    /// </summary>
    public class DepthTimestampSource : MonoBehaviour
    {
        public enum TimestampKind
        {
            None,
            CaptureTime,
            PredictedDisplayTime,
            ArrivalTime
        }

        const string k_DepthExtension = "XR_META_environment_depth";
        static readonly List<XROcclusionSubsystem> s_Subsystems = new List<XROcclusionSubsystem>();

        XROcclusionSubsystem m_Subsystem;
        long m_LastTimestampNs;
        Pose m_LastPose;
        bool m_HasLastPose;

        /// <summary>True once at least one depth timestamp has been read.</summary>
        public bool HasValue { get; private set; }

        /// <summary>Latest depth timestamp in seconds on the XrTime clock.</summary>
        public double TimestampSeconds { get; private set; }

        public TimestampKind Kind { get; private set; }

        /// <summary>Revision of XR_META_environment_depth reported by the runtime (2+ provides capture times).</summary>
        public uint ExtensionVersion { get; private set; }

        /// <summary>Number of distinct depth frames seen.</summary>
        public int FrameCount { get; private set; }

        public string Status { get; private set; } = "waiting for occlusion subsystem";

        void LateUpdate()
        {
            if (m_Subsystem == null || !m_Subsystem.running)
            {
                m_Subsystem = FindRunningSubsystem();
                if (m_Subsystem == null)
                {
                    Status = "occlusion subsystem not running";
                    return;
                }

                ExtensionVersion = OpenXRRuntime.GetExtensionVersion(k_DepthExtension);
            }

            var gotFrame = m_Subsystem.TryGetFrame(Allocator.Temp, out var frame);
            try
            {
                if (!gotFrame)
                {
                    Status = "no depth frame yet (permission or depth not started?)";
                    return;
                }

                if (frame.TryGetTimestamp(out long timestampNs) && timestampNs > 0)
                {
                    if (timestampNs != m_LastTimestampNs)
                    {
                        m_LastTimestampNs = timestampNs;
                        FrameCount++;
                    }

                    TimestampSeconds = timestampNs * 1e-9;
                    Kind = ExtensionVersion >= 2 ? TimestampKind.CaptureTime : TimestampKind.PredictedDisplayTime;
                    HasValue = true;
                    Status = "ok";
                    return;
                }

                // Fallback: no timestamp from the provider. Detect a new frame from its pose and use arrival time.
                if (frame.TryGetPoses(out var poses) && poses.Length > 0)
                {
                    var pose = poses[0];
                    var isNew = !m_HasLastPose ||
                                !pose.position.Equals(m_LastPose.position) ||
                                !pose.rotation.Equals(m_LastPose.rotation);
                    if (isNew && XrClock.TryGetNowSeconds(out var now))
                    {
                        m_LastPose = pose;
                        m_HasLastPose = true;
                        TimestampSeconds = now;
                        Kind = TimestampKind.ArrivalTime;
                        HasValue = true;
                        FrameCount++;
                    }

                    Status = "no timestamp from provider, using arrival time";
                }
                else
                {
                    Status = "depth frame has neither timestamp nor pose";
                }
            }
            finally
            {
                frame.Dispose();
            }
        }

        static XROcclusionSubsystem FindRunningSubsystem()
        {
            SubsystemManager.GetSubsystems(s_Subsystems);
            foreach (var subsystem in s_Subsystems)
            {
                if (subsystem.running)
                    return subsystem;
            }

            return null;
        }
    }
}
