using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace QuestDepthColourSync
{
    /// <summary>
    /// Reads the geometric calibration the headset reports for each camera through Android's Camera2
    /// CameraCharacteristics. MRUK's CameraIntrinsics only exposes focal length, principal point, sensor resolution
    /// and lens offset; this shows what else is (or is not) reported:
    /// - LENS_DISTORTION (k1, k2, k3, p1, p2) and the deprecated LENS_RADIAL_DISTORTION;
    /// - LENS_INTRINSIC_CALIBRATION (fx, fy, cx, cy, skew; in pre-correction array pixels);
    /// - the pre-correction vs. active pixel arrays: if they differ, the camera pipeline corrects geometric
    ///   distortion before delivering images;
    /// - DISTORTION_CORRECTION_AVAILABLE_MODES (0 off, 1 fast, 2 high quality);
    /// - the lens pose and its reference, and Meta's vendor tags for source and position (0 left, 1 right).
    /// Call on the main thread, after camera permission is granted (some fields need it). Device only.
    /// </summary>
    public static class CameraCharacteristicsReader
    {
        public class CameraInfo
        {
            public string Id;
            public int Source = -1;   // com.meta.extra_metadata.camera_source (0: passthrough camera)
            public int Position = -1; // com.meta.extra_metadata.position (0: left, 1: right)
            public float[] Distortion;           // LENS_DISTORTION: k1, k2, k3, p1, p2; null if not reported
            public float[] RadialDistortion;     // LENS_RADIAL_DISTORTION (deprecated)
            public float[] IntrinsicCalibration; // fx, fy, cx, cy, s
            public float[] PoseTranslation;
            public float[] PoseRotation;         // x, y, z, w
            public int PoseReference = -1;
            public RectInt? PreCorrectionArray;
            public RectInt? ActiveArray;
            public Vector2Int? PixelArray;
            public int[] DistortionCorrectionModes;
            public readonly List<string> Errors = new List<string>();

            /// <summary>True if LENS_DISTORTION is reported with at least one non-zero coefficient.</summary>
            public bool HasDistortion
            {
                get
                {
                    if (Distortion == null)
                        return false;
                    foreach (var value in Distortion)
                        if (Mathf.Abs(value) > 1e-9f)
                            return true;
                    return false;
                }
            }
        }

        const string k_CharacteristicsClass = "android.hardware.camera2.CameraCharacteristics";
        const string k_PositionTag = "com.meta.extra_metadata.position";
        const string k_SourceTag = "com.meta.extra_metadata.camera_source";
        static readonly CultureInfo k_Culture = CultureInfo.InvariantCulture;

        /// <summary>Reads all cameras Camera2 lists. Returns an empty list (and an error) outside Android.</summary>
        public static List<CameraInfo> Read(out string error)
        {
            var cameras = new List<CameraInfo>();
            error = null;
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using (var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                using (var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity"))
                using (var manager = activity.Call<AndroidJavaObject>("getSystemService", "camera"))
                using (var characteristicsClass = new AndroidJavaClass(k_CharacteristicsClass))
                {
                    var ids = manager.Call<string[]>("getCameraIdList");
                    foreach (var id in ids)
                    {
                        var info = new CameraInfo { Id = id };
                        try
                        {
                            using (var characteristics = manager.Call<AndroidJavaObject>("getCameraCharacteristics", id))
                                ReadCamera(characteristics, characteristicsClass, info);
                        }
                        catch (Exception e)
                        {
                            info.Errors.Add("characteristics: " + e.Message);
                        }
                        cameras.Add(info);
                    }
                }
            }
            catch (Exception e)
            {
                error = e.Message;
            }
#else
            error = "Camera2 metadata is only available on the device.";
#endif
            return cameras;
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        static void ReadCamera(AndroidJavaObject characteristics, AndroidJavaClass characteristicsClass, CameraInfo info)
        {
            info.Distortion = GetFloatArray(characteristics, characteristicsClass, "LENS_DISTORTION", info);
            info.RadialDistortion = GetFloatArray(characteristics, characteristicsClass, "LENS_RADIAL_DISTORTION", info);
            info.IntrinsicCalibration = GetFloatArray(characteristics, characteristicsClass, "LENS_INTRINSIC_CALIBRATION", info);
            info.PoseTranslation = GetFloatArray(characteristics, characteristicsClass, "LENS_POSE_TRANSLATION", info);
            info.PoseRotation = GetFloatArray(characteristics, characteristicsClass, "LENS_POSE_ROTATION", info);
            info.PoseReference = GetInt(characteristics, characteristicsClass, "LENS_POSE_REFERENCE", info);
            info.PreCorrectionArray = GetRect(characteristics, characteristicsClass, "SENSOR_INFO_PRE_CORRECTION_ACTIVE_ARRAY_SIZE", info);
            info.ActiveArray = GetRect(characteristics, characteristicsClass, "SENSOR_INFO_ACTIVE_ARRAY_SIZE", info);
            info.PixelArray = GetSize(characteristics, characteristicsClass, "SENSOR_INFO_PIXEL_ARRAY_SIZE", info);
            info.DistortionCorrectionModes = GetIntArray(characteristics, characteristicsClass, "DISTORTION_CORRECTION_AVAILABLE_MODES", info);
            ReadVendorTags(characteristics, info);
        }

        /// <summary>Calls CameraCharacteristics.get(key); null if the field is not reported.</summary>
        static AndroidJavaObject GetValue(AndroidJavaObject characteristics, AndroidJavaClass characteristicsClass, string keyName, CameraInfo info)
        {
            try
            {
                using (var key = characteristicsClass.GetStatic<AndroidJavaObject>(keyName))
                    return characteristics.Call<AndroidJavaObject>("get", key);
            }
            catch (Exception e)
            {
                info.Errors.Add(keyName + ": " + e.Message);
                return null;
            }
        }

        static float[] GetFloatArray(AndroidJavaObject characteristics, AndroidJavaClass characteristicsClass, string keyName, CameraInfo info)
        {
            using (var value = GetValue(characteristics, characteristicsClass, keyName, info))
                return value == null ? null : AndroidJNIHelper.ConvertFromJNIArray<float[]>(value.GetRawObject());
        }

        static int[] GetIntArray(AndroidJavaObject characteristics, AndroidJavaClass characteristicsClass, string keyName, CameraInfo info)
        {
            using (var value = GetValue(characteristics, characteristicsClass, keyName, info))
                return value == null ? null : AndroidJNIHelper.ConvertFromJNIArray<int[]>(value.GetRawObject());
        }

        static int GetInt(AndroidJavaObject characteristics, AndroidJavaClass characteristicsClass, string keyName, CameraInfo info)
        {
            using (var value = GetValue(characteristics, characteristicsClass, keyName, info))
                return value == null ? -1 : value.Call<int>("intValue");
        }

        static RectInt? GetRect(AndroidJavaObject characteristics, AndroidJavaClass characteristicsClass, string keyName, CameraInfo info)
        {
            using (var value = GetValue(characteristics, characteristicsClass, keyName, info))
            {
                if (value == null)
                    return null;
                int left = value.Get<int>("left"), top = value.Get<int>("top");
                return new RectInt(left, top, value.Get<int>("right") - left, value.Get<int>("bottom") - top);
            }
        }

        static Vector2Int? GetSize(AndroidJavaObject characteristics, AndroidJavaClass characteristicsClass, string keyName, CameraInfo info)
        {
            using (var value = GetValue(characteristics, characteristicsClass, keyName, info))
                return value == null ? (Vector2Int?)null : new Vector2Int(value.Call<int>("getWidth"), value.Call<int>("getHeight"));
        }

        /// <summary>Meta's vendor tags, found by name in getKeys() (avoids constructing vendor keys via JNI).</summary>
        static void ReadVendorTags(AndroidJavaObject characteristics, CameraInfo info)
        {
            try
            {
                using (var keys = characteristics.Call<AndroidJavaObject>("getKeys"))
                {
                    int count = keys.Call<int>("size");
                    for (int i = 0; i < count; i++)
                    {
                        using (var key = keys.Call<AndroidJavaObject>("get", i))
                        {
                            var name = key.Call<string>("getName");
                            if (name != k_PositionTag && name != k_SourceTag)
                                continue;
                            using (var value = characteristics.Call<AndroidJavaObject>("get", key))
                            {
                                int number = value == null ? -1 : value.Call<int>("intValue"); // Integer or Byte
                                if (name == k_PositionTag)
                                    info.Position = number;
                                else
                                    info.Source = number;
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                info.Errors.Add("vendor tags: " + e.Message);
            }
        }
#endif

        /// <summary>Multi-line summary for the status panel and the log.</summary>
        public static string Format(List<CameraInfo> cameras, string error)
        {
            var text = new StringBuilder();
            if (error != null)
                text.Append("Camera2 error: ").Append(error).Append('\n');
            if (cameras == null || cameras.Count == 0)
            {
                text.Append("No Camera2 cameras listed.\n");
                return text.ToString();
            }

            foreach (var camera in cameras)
            {
                text.Append("id ").Append(camera.Id).Append(" (").Append(PositionLabel(camera.Position))
                    .Append(", source ").Append(camera.Source).Append(")\n");
                text.Append("  LENS_DISTORTION: ").Append(Floats(camera.Distortion, "0.0000"))
                    .Append("   RADIAL (old): ").Append(Floats(camera.RadialDistortion, "0.0000")).Append('\n');
                text.Append("  intrinsic calibration fx fy cx cy s: ").Append(Floats(camera.IntrinsicCalibration, "0.00")).Append('\n');
                text.Append("  pre-correction array: ").Append(Rect(camera.PreCorrectionArray))
                    .Append("   active array: ").Append(Rect(camera.ActiveArray))
                    .Append("   pixel array: ").Append(camera.PixelArray.HasValue ? $"{camera.PixelArray.Value.x}x{camera.PixelArray.Value.y}" : "none")
                    .Append('\n');
                text.Append("  distortion correction modes: ").Append(Ints(camera.DistortionCorrectionModes))
                    .Append("   lens pose t: ").Append(Floats(camera.PoseTranslation, "0.0000"))
                    .Append(" q: ").Append(Floats(camera.PoseRotation, "0.0000"))
                    .Append(" ref ").Append(camera.PoseReference).Append('\n');
                if (camera.Errors.Count > 0)
                    text.Append("  errors: ").Append(string.Join("; ", camera.Errors)).Append('\n');
            }
            return text.ToString();
        }

        static string PositionLabel(int position)
        {
            switch (position)
            {
                case 0: return "left";
                case 1: return "right";
                case -1: return "position unknown";
                default: return "position " + position;
            }
        }

        static string Floats(float[] values, string format)
        {
            if (values == null)
                return "none";
            var parts = new string[values.Length];
            for (int i = 0; i < values.Length; i++)
                parts[i] = values[i].ToString(format, k_Culture);
            return "[" + string.Join(", ", parts) + "]";
        }

        static string Ints(int[] values) => values == null ? "none" : "[" + string.Join(", ", values) + "]";

        static string Rect(RectInt? rect) =>
            rect.HasValue ? $"{rect.Value.x},{rect.Value.y} {rect.Value.width}x{rect.Value.height}" : "none";
    }
}
