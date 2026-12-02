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
    /// The difference is computed in one of two ways:
    /// - If the passthrough timestamp is on the XrTime clock, both timestamps are subtracted directly.
    /// - Otherwise both images' ages are measured at the same instant, each against its own clock
    ///   (XrTime for depth, wall clock for the camera), and difference = depth age - camera age.
    /// The ages are shown too: they should be small and positive. If one is hours or negative, its clock was
    /// misread, and the difference is not meaningful.
    /// </summary>
    [DefaultExecutionOrder(100)] // after the timestamp sources' LateUpdate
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

        readonly Queue<(float time, double value)> m_DifferenceWindow = new Queue<(float, double)>();
        double m_DifferenceSum;

        float m_RateWindowStart;
        int m_PassthroughFramesAtWindowStart;
        int m_DepthFramesAtWindowStart;
        float m_PassthroughRate;
        float m_DepthRate;

        static readonly CultureInfo k_Culture = CultureInfo.InvariantCulture;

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

        void LateUpdate()
        {
            var haveNow = XrClock.TryGetNowSeconds(out var xrNow);

            // (2) depth
            double? depthAgeMs = null;
            if (m_Depth != null && m_Depth.HasValue && haveNow)
                depthAgeMs = (xrNow - m_Depth.TimestampSeconds) * 1000.0;

            // (1) passthrough
            double? passthroughXrSeconds = null;
            double? passthroughAgeMs = null;
            var passthroughClock = "-";
            if (m_Passthrough != null && m_Passthrough.HasValue)
            {
                var ts = m_Passthrough.Timestamp;
                if (m_Passthrough.LooksLikeXrTime)
                {
                    passthroughXrSeconds = ts.Ticks / (double)TimeSpan.TicksPerSecond;
                    passthroughClock = "XrTime";
                    if (haveNow)
                        passthroughAgeMs = (xrNow - passthroughXrSeconds.Value) * 1000.0;
                }
                else
                {
                    passthroughAgeMs = WallClockAgeMs(ts, out passthroughClock);
                }
            }

            // (3) difference, passthrough - depth
            double? differenceMs = null;
            var method = "";
            if (passthroughXrSeconds.HasValue && m_Depth != null && m_Depth.HasValue)
            {
                differenceMs = (passthroughXrSeconds.Value - m_Depth.TimestampSeconds) * 1000.0;
                method = "direct subtraction";
            }
            else if (passthroughAgeMs.HasValue && depthAgeMs.HasValue)
            {
                differenceMs = depthAgeMs.Value - passthroughAgeMs.Value;
                method = "from ages";
            }

            var meanMs = UpdateMean(differenceMs);
            UpdateRates();

            if (m_PassthroughText != null)
            {
                m_PassthroughText.text = m_Passthrough != null && m_Passthrough.HasValue
                    ? $"1) Passthrough camera image (left)\n" +
                      $"    timestamp: {FormatPassthrough(m_Passthrough.Timestamp, passthroughXrSeconds)}  [{passthroughClock}]\n" +
                      $"    age: {FormatMs(passthroughAgeMs)}"
                    : $"1) Passthrough camera image\n    {m_Passthrough?.Status ?? "no source"}";
            }

            if (m_DepthText != null)
            {
                m_DepthText.text = m_Depth != null && m_Depth.HasValue
                    ? $"2) Depth image (occlusion)\n" +
                      $"    timestamp: {m_Depth.TimestampSeconds.ToString("F6", k_Culture)} s  [XrTime, {KindLabel(m_Depth.Kind)}]\n" +
                      $"    age: {FormatMs(depthAgeMs)}"
                    : $"2) Depth image (occlusion)\n    {m_Depth?.Status ?? "no source"}";
            }

            if (m_DifferenceText != null)
            {
                m_DifferenceText.text = differenceMs.HasValue
                    ? $"3) Passthrough - depth: {FormatSignedMs(differenceMs.Value)}\n" +
                      $"    mean over {m_MeanWindowSeconds.ToString("0.#", k_Culture)} s: {FormatSignedMs(meanMs)}   ({method})"
                    : "3) Passthrough - depth: n/a\n    (needs both timestamps" + (haveNow ? ")" : " and the XrTime clock)");
            }

            if (m_StatusText != null)
            {
                m_StatusText.text =
                    $"camera {m_PassthroughRate.ToString("0", k_Culture)} Hz, depth {m_DepthRate.ToString("0", k_Culture)} Hz | " +
                    $"depth ext rev {(m_Depth != null ? m_Depth.ExtensionVersion.ToString(k_Culture) : "-")} | " +
                    $"perm cam {PermissionLabel(k_HeadsetCameraPermission)}, scene {PermissionLabel(k_ScenePermission)}";
            }
        }

        double? UpdateMean(double? sample)
        {
            var now = Time.unscaledTime;
            if (sample.HasValue)
            {
                m_DifferenceWindow.Enqueue((now, sample.Value));
                m_DifferenceSum += sample.Value;
            }

            while (m_DifferenceWindow.Count > 0 && now - m_DifferenceWindow.Peek().time > m_MeanWindowSeconds)
                m_DifferenceSum -= m_DifferenceWindow.Dequeue().value;

            return m_DifferenceWindow.Count > 0 ? m_DifferenceSum / m_DifferenceWindow.Count : (double?)null;
        }

        void UpdateRates()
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

            if (m_LogOncePerSecond && m_DifferenceWindow.Count > 0)
            {
                Debug.Log($"[QuestDepthColourSync] mean(passthrough - depth) = {(m_DifferenceSum / m_DifferenceWindow.Count).ToString("F2", k_Culture)} ms, " +
                          $"camera {m_PassthroughRate.ToString("F1", k_Culture)} Hz, depth {m_DepthRate.ToString("F1", k_Culture)} Hz");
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

        static string FormatPassthrough(DateTime timestamp, double? xrSeconds)
        {
            return xrSeconds.HasValue
                ? $"{xrSeconds.Value.ToString("F6", k_Culture)} s"
                : timestamp.ToString("HH:mm:ss.ffffff", k_Culture);
        }

        static string KindLabel(DepthTimestampSource.TimestampKind kind)
        {
            switch (kind)
            {
                case DepthTimestampSource.TimestampKind.CaptureTime: return "capture time";
                case DepthTimestampSource.TimestampKind.PredictedDisplayTime: return "predicted display time, not capture";
                case DepthTimestampSource.TimestampKind.ArrivalTime: return "arrival in app, not capture";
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
