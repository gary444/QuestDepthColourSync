using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace QuestDepthColourSync
{
    /// <summary>
    /// Fallback runtime permission request. The setup script only adds this to a scene if it could not switch on
    /// OVRManager's own "request permission on startup" options (field names change between Meta SDK versions).
    /// </summary>
    public class PermissionRequester : MonoBehaviour
    {
        [SerializeField] string[] m_Permissions =
        {
            "horizonos.permission.HEADSET_CAMERA",
            "com.oculus.permission.USE_SCENE"
        };

        [SerializeField] float m_DelaySeconds = 1f;

        IEnumerator Start()
        {
            yield return new WaitForSeconds(m_DelaySeconds);
#if UNITY_ANDROID && !UNITY_EDITOR
            var missing = new List<string>();
            foreach (var permission in m_Permissions)
            {
                if (!UnityEngine.Android.Permission.HasUserAuthorizedPermission(permission))
                    missing.Add(permission);
            }

            if (missing.Count > 0)
            {
                Debug.Log($"[QuestDepthColourSync] Requesting permissions: {string.Join(", ", missing)}");
                UnityEngine.Android.Permission.RequestUserPermissions(missing.ToArray());
            }
#endif
        }
    }
}
