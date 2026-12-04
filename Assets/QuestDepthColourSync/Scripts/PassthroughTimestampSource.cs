using System;
using UnityEngine;

namespace QuestDepthColourSync
{
    /// <summary>
    /// Reads the timestamp of the latest passthrough camera image delivered to the app by MRUK's
    /// PassthroughCameraAccess component (Passthrough Camera API).
    /// </summary>
    public class PassthroughTimestampSource : MonoBehaviour
    {
        [SerializeField] Meta.XR.PassthroughCameraAccess m_CameraAccess;

        public Meta.XR.PassthroughCameraAccess CameraAccess
        {
            get => m_CameraAccess;
            set => m_CameraAccess = value;
        }

        /// <summary>True once at least one camera image timestamp has been read.</summary>
        public bool HasValue { get; private set; }

        /// <summary>Timestamp of the latest camera image, exactly as PassthroughCameraAccess reports it.</summary>
        public DateTime Timestamp { get; private set; }

        /// <summary>Number of distinct camera images seen.</summary>
        public int FrameCount { get; private set; }

        public string Status { get; private set; } = "waiting for camera";

        /// <summary>
        /// The SDK documents the timestamp only as a DateTime. A value before the year 2000 cannot be a calendar
        /// date, so it is read as an offset on the runtime clock (XrTime); otherwise it is read as wall-clock time.
        /// </summary>
        public bool LooksLikeXrTime => HasValue && Timestamp.Year < 2000;

        /// <summary>Reads the latest camera image timestamp right now (used to pair it with a depth image).</summary>
        public bool TryGetCurrent(out DateTime timestamp)
        {
            if (m_CameraAccess != null && m_CameraAccess.IsPlaying)
            {
                timestamp = m_CameraAccess.Timestamp;
                return true;
            }

            timestamp = default;
            return false;
        }

        void LateUpdate()
        {
            if (m_CameraAccess == null)
            {
                Status = "no PassthroughCameraAccess assigned";
                return;
            }

            if (!m_CameraAccess.IsPlaying)
            {
                Status = "camera not playing (HEADSET_CAMERA permission granted?)";
                return;
            }

            var timestamp = m_CameraAccess.Timestamp;
            if (!HasValue || timestamp != Timestamp)
                FrameCount++;

            Timestamp = timestamp;
            HasValue = true;
            Status = "ok";
        }
    }
}
