using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.UI;

namespace QuestDepthColourSync
{
    /// <summary>
    /// Shows (1) the passthrough camera image timestamp, (2) the depth image timestamp and
    /// (3) their difference, passthrough minus depth, in milliseconds.
    ///
    /// Pairing: each time Meta's depth manager acquires the depth image it will render occlusion with, the latest
    /// camera image timestamp is read at that same moment. One pair per rendered frame.
    ///
    /// The difference is computed in one of two ways:
    /// - If the passthrough timestamp is on the XrTime clock, both timestamps are subtracted directly.
    /// - Otherwise both images' ages are measured at the same instant, each against its own clock
    ///   (XrTime for depth, wall clock for the camera), and difference = depth age - camera age.
    /// The ages are shown too: they should be small and positive. If one is hours or negative, its clock was
    /// misread, and the difference is not meaningful.
    /// </summary>
    [DefaultExecutionOrder(100)] // after the timestamp sources
    public class TimestampPanel : MonoBehaviour
    {
        [SerializeField] PassthroughTimestampSource m_Passthrough;
        [SerializeField] DepthTimestampSource m_Depth;
        [SerializeField] Text m_PassthroughText;
        [SerializeField] Text m_DepthText;
        [SerializeField] Text m_DifferenceText;
        [SerializeField] Text m_StatusText;
        [SerializeField] float m_MeanWindowSeconds = 1f;
        [SerializeField] bool m_LogOncePerSecond = true;

        const string k_HeadsetCameraPermission = "horizonos.permission.HEADSET_CAMERA";
        const string k_ScenePermission = "com.oculus.permission.USE_SCENE";
        static readonly CultureInfo k_Culture = CultureInfo.InvariantCulture;

        struct Pair
        {
            public bool Valid;
            public bool HasPassthrough;
            public DateTime PassthroughTimestamp;
            public double? PassthroughXrSeconds;
            public double? PassthroughAgeMs;
            public double? PassthroughAgeAtDisplayMs;
            public string PassthroughClock;
            public double DepthSeconds;
            public DepthTimestampSource.TimestampKind DepthKind;
            public double? DepthAgeMs;
            public double? DepthAgeAtDisplayMs;
            public double? DifferenceMs;
            public string Method;
        }

        Pair m_Latest;
        readonly Queue<(float time, double value)> m_DifferenceWindow = new Queue<(float, double)>();
        double m_DifferenceSum;

        float m_RateWindowStart;
        int m_PassthroughFramesAtWindowStart;
        int m_DepthFramesAtWindowStart;
        float m_PassthroughRate;
        float m_DepthRate;

        public void Configure(PassthroughTimestampSource passthrough, DepthTimestampSource depth,
            Text passthroughText, Text depthText, Text differenceText, Text statusText)
        {
            m_Passthrough = passthrough;
            m_Depth = depth;
            m_PassthroughText = passthroughText;
            m_DepthText = depthText;
            m_DifferenceText = differenceText;
            m_StatusText = statusText;
        }

        void OnEnable()
        {
            if (m_Depth != null)
                m_Depth.Updated += OnDepthUpdated;
        }

        void OnDisable()
        {
            if (m_Depth != null)
                m_Depth.Updated -= OnDepthUpdated;
        }

        /// <summary>Called right after the depth manager acquired this frame's depth image.</summary>
        void OnDepthUpdated()
        {
            var haveNow = XrClock.TryGetNowSeconds(out var xrNow);
            var pair = new Pair
            {
                Valid = true,
                DepthSeconds = m_Depth.TimestampSeconds,
                DepthKind = m_Depth.Kind,
                PassthroughClock = "-",
                Method = ""
            };
            if (haveNow)
                pair.DepthAgeMs = (xrNow - pair.DepthSeconds) * 1000.0;

            if (m_Passthrough != null && m_Passthrough.TryGetCurrent(out var timestamp))
            {
                pair.HasPassthrough = true;
                pair.PassthroughTimestamp = timestamp;
                if (timestamp.Year < 2000) // not a calendar date: read as an offset on the XrTime clock
                {
                    pair.PassthroughXrSeconds = timestamp.Ticks / (double)TimeSpan.TicksPerSecond;
                    pair.PassthroughClock = "XrTime";
                    if (haveNow)
                        pair.PassthroughAgeMs = (xrNow - pair.PassthroughXrSeconds.Value) * 1000.0;
                }
                else
                {
                    pair.PassthroughAgeMs = WallClockAgeMs(timestamp, out var clock);
                    pair.PassthroughClock = clock;
                }
            }

            // Ages at display = age now + time until this frame's predicted display time.
            if (haveNow && m_Depth.DisplayTimeSeconds > 0)
            {
                var untilDisplayMs = (m_Depth.DisplayTimeSeconds - xrNow) * 1000.0;
                if (pair.DepthAgeMs.HasValue)
                    pair.DepthAgeAtDisplayMs = pair.DepthAgeMs.Value + untilDisplayMs;
                if (pair.PassthroughAgeMs.HasValue)
                    pair.PassthroughAgeAtDisplayMs = pair.PassthroughAgeMs.Value + untilDisplayMs;
            }

            if (pair.PassthroughXrSeconds.HasValue)
            {
                pair.DifferenceMs = (pair.PassthroughXrSeconds.Value - pair.DepthSeconds) * 1000.0;
                pair.Method = "direct subtraction";
            }
            else if (pair.PassthroughAgeMs.HasValue && pair.DepthAgeMs.HasValue)
            {
                pair.DifferenceMs = pair.DepthAgeMs.Value - pair.PassthroughAgeMs.Value;
                pair.Method = "from ages";
            }

            if (pair.DifferenceMs.HasValue)
            {
                m_DifferenceWindow.Enqueue((Time.unscaledTime, pair.DifferenceMs.Value));
                m_DifferenceSum += pair.DifferenceMs.Value;
            }

            m_Latest = pair;
        }

        void LateUpdate()
        {
            var meanMs = TrimMeanWindow();
            UpdateRates(meanMs);
            var pair = m_Latest;

            if (m_PassthroughText != null)
            {
                m_PassthroughText.text = pair.HasPassthrough
                    ? "1) Passthrough camera image (left)\n" +
                      $"    timestamp: {FormatPassthrough(pair)}  [{pair.PassthroughClock}]\n" +
                      $"    age now: {FormatMs(pair.PassthroughAgeMs)}, at display: {FormatMs(pair.PassthroughAgeAtDisplayMs)}"
                    : $"1) Passthrough camera image\n    {m_Passthrough?.Status ?? "no source"}";
            }

            if (m_DepthText != null)
            {
                m_DepthText.text = pair.Valid
                    ? "2) Depth image used for occlusion\n" +
                      $"    timestamp: {pair.DepthSeconds.ToString("F6", k_Culture)} s  [XrTime, {KindLabel(pair.DepthKind)}]\n" +
                      $"    age when used: {FormatMs(pair.DepthAgeMs)}, at display: {FormatMs(pair.DepthAgeAtDisplayMs)}"
                    : $"2) Depth image used for occlusion\n    {m_Depth?.Status ?? "no source"}";
            }

            if (m_DifferenceText != null)
            {
                m_DifferenceText.text = pair.DifferenceMs.HasValue
                    ? $"3) Passthrough - depth: {FormatSignedMs(pair.DifferenceMs)}\n" +
                      $"    mean over {m_MeanWindowSeconds.ToString("0.#", k_Culture)} s: {FormatSignedMs(meanMs)}   ({pair.Method})"
                    : "3) Passthrough - depth: n/a\n    (needs both timestamps)";
            }

            if (m_StatusText != null)
            {
                m_StatusText.text =
                    $"camera {m_PassthroughRate.ToString("0", k_Culture)} Hz, depth {m_DepthRate.ToString("0", k_Culture)} Hz | " +
                    $"depth ext rev {(m_Depth != null ? m_Depth.ExtensionVersion.ToString(k_Culture) : "-")} | " +
                    $"perm cam {PermissionLabel(k_HeadsetCameraPermission)}, scene {PermissionLabel(k_ScenePermission)}\n" +
                    $"depth: {m_Depth?.Status ?? "-"}";
            }
        }

        double? TrimMeanWindow()
        {
            var now = Time.unscaledTime;
            while (m_DifferenceWindow.Count > 0 && now - m_DifferenceWindow.Peek().time > m_MeanWindowSeconds)
                m_DifferenceSum -= m_DifferenceWindow.Dequeue().value;

            return m_DifferenceWindow.Count > 0 ? m_DifferenceSum / m_DifferenceWindow.Count : (double?)null;
        }

        void UpdateRates(double? meanMs)
        {
            var now = Time.unscaledTime;
            var elapsed = now - m_RateWindowStart;
            if (elapsed < 1f)
                return;

            var passthroughFrames = m_Passthrough != null ? m_Passthrough.FrameCount : 0;
            var depthFrames = m_Depth != null ? m_Depth.FrameCount : 0;
            m_PassthroughRate = (passthroughFrames - m_PassthroughFramesAtWindowStart) / elapsed;
            m_DepthRate = (depthFrames - m_DepthFramesAtWindowStart) / elapsed;
            m_PassthroughFramesAtWindowStart = passthroughFrames;
            m_DepthFramesAtWindowStart = depthFrames;
            m_RateWindowStart = now;

            if (m_LogOncePerSecond && meanMs.HasValue)
            {
                Debug.Log($"[QuestDepthColourSync] mean(passthrough - depth) = {meanMs.Value.ToString("F2", k_Culture)} ms, " +
                          $"camera {m_PassthroughRate.ToString("F1", k_Culture)} Hz, depth {m_DepthRate.ToString("F1", k_Culture)} Hz, " +
                          $"age at display: depth {FormatMs(m_Latest.DepthAgeAtDisplayMs)}, camera {FormatMs(m_Latest.PassthroughAgeAtDisplayMs)}");
            }
        }

        static double WallClockAgeMs(DateTime timestamp, out string clock)
        {
            switch (timestamp.Kind)
            {
                case DateTimeKind.Utc:
                    clock = "UTC";
                    return (DateTime.UtcNow - timestamp).TotalMilliseconds;
                case DateTimeKind.Local:
                    clock = "local time";
                    return (DateTime.Now - timestamp).TotalMilliseconds;
                default:
                    // Unspecified: pick whichever reading gives the smaller age, and say which.
                    var asUtc = (DateTime.UtcNow - timestamp).TotalMilliseconds;
                    var asLocal = (DateTime.Now - timestamp).TotalMilliseconds;
                    if (Math.Abs(asUtc) <= Math.Abs(asLocal))
                    {
                        clock = "unspecified, read as UTC";
                        return asUtc;
                    }

                    clock = "unspecified, read as local time";
                    return asLocal;
            }
        }

        static string FormatPassthrough(Pair pair)
        {
            return pair.PassthroughXrSeconds.HasValue
                ? $"{pair.PassthroughXrSeconds.Value.ToString("F6", k_Culture)} s"
                : pair.PassthroughTimestamp.ToString("HH:mm:ss.ffffff", k_Culture);
        }

        static string KindLabel(DepthTimestampSource.TimestampKind kind)
        {
            switch (kind)
            {
                case DepthTimestampSource.TimestampKind.CaptureTime: return "capture time";
                case DepthTimestampSource.TimestampKind.PredictedDisplayTime: return "predicted display time, NOT capture";
                default: return "-";
            }
        }

        static string FormatMs(double? ms) => ms.HasValue ? $"{ms.Value.ToString("F1", k_Culture)} ms" : "n/a";

        static string FormatSignedMs(double? ms) => ms.HasValue ? $"{ms.Value.ToString("+0.0;-0.0;0.0", k_Culture)} ms" : "n/a";

        static string PermissionLabel(string permission)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            return UnityEngine.Android.Permission.HasUserAuthorizedPermission(permission) ? "yes" : "NO";
#else
            return "-";
#endif
        }
    }
}
