using System;
using System.Reflection;
using UnityEngine;

namespace QuestDepthColourSync
{
    /// <summary>
    /// Current time on the OpenXR runtime clock (XrTime), in seconds.
    /// Uses OVRPlugin.GetTimeInSeconds(), looked up by reflection so the project still compiles
    /// if a future Meta XR Core SDK renames it. Depth timestamps from the occlusion subsystem are on this clock.
    /// </summary>
    public static class XrClock
    {
        static Func<double> s_Getter;
        static bool s_Resolved;

        public static bool IsAvailable
        {
            get
            {
                Resolve();
                return s_Getter != null;
            }
        }

        public static bool TryGetNowSeconds(out double seconds)
        {
            Resolve();
            if (s_Getter == null)
            {
                seconds = 0;
                return false;
            }

            seconds = s_Getter();
            return seconds > 0;
        }

        static void Resolve()
        {
            if (s_Resolved)
                return;
            s_Resolved = true;

            var type = Type.GetType("OVRPlugin, Oculus.VR");
            var method = type?.GetMethod("GetTimeInSeconds", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            if (method != null && method.ReturnType == typeof(double))
            {
                s_Getter = (Func<double>)Delegate.CreateDelegate(typeof(Func<double>), method);
            }
            else
            {
                Debug.LogWarning("[QuestDepthColourSync] OVRPlugin.GetTimeInSeconds() not found. " +
                                 "Image ages are unavailable, and the time difference can only be computed if the " +
                                 "passthrough timestamp is itself on the XrTime clock.");
            }
        }
    }
}
