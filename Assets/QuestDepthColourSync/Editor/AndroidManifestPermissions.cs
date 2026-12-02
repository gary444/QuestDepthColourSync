using System.Collections.Generic;
using System.IO;
using System.Xml;
using UnityEditor.Android;
using UnityEngine;

namespace QuestDepthColourSync.Editor
{
    /// <summary>
    /// Makes sure the generated Android manifest declares the permissions both scenes need, whatever
    /// Meta's own manifest tooling does. HEADSET_CAMERA: Passthrough Camera API. USE_SCENE: Depth API.
    /// </summary>
    class AndroidManifestPermissions : IPostGenerateGradleAndroidProject
    {
        const string k_AndroidNamespace = "http://schemas.android.com/apk/res/android";

        static readonly string[] k_Permissions =
        {
            "horizonos.permission.HEADSET_CAMERA",
            "com.oculus.permission.USE_SCENE"
        };

        public int callbackOrder => 10000;

        public void OnPostGenerateGradleAndroidProject(string path)
        {
            var manifestPath = Path.Combine(path, "src", "main", "AndroidManifest.xml");
            if (!File.Exists(manifestPath))
            {
                Debug.LogWarning($"[QuestDepthColourSync] No manifest at {manifestPath}; permissions not added.");
                return;
            }

            var doc = new XmlDocument();
            doc.Load(manifestPath);
            var manifest = doc.DocumentElement;
            if (manifest == null)
                return;

            var existing = new HashSet<string>();
            foreach (XmlElement element in manifest.GetElementsByTagName("uses-permission"))
                existing.Add(element.GetAttribute("name", k_AndroidNamespace));

            var added = new List<string>();
            foreach (var permission in k_Permissions)
            {
                if (existing.Contains(permission))
                    continue;

                var element = doc.CreateElement("uses-permission");
                var attribute = doc.CreateAttribute("android", "name", k_AndroidNamespace);
                attribute.Value = permission;
                element.Attributes.Append(attribute);
                manifest.AppendChild(element);
                added.Add(permission);
            }

            if (added.Count == 0)
                return;

            doc.Save(manifestPath);
            Debug.Log($"[QuestDepthColourSync] Added to Android manifest: {string.Join(", ", added)}");
        }
    }
}
