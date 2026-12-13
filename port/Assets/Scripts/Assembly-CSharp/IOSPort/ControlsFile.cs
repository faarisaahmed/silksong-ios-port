using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using UnityEngine;

namespace IOSPort
{
    // EXPORT CONTROLS and IMPORT CONTROLS in the port settings panel: the touch button layout (positions, sizes,
    // shapes, opacity, the key bar's keys) as a JSON file, so a new copy of the app (or another phone) can have it
    // without arranging the buttons again. Export writes it to the app's cache folder and opens the share sheet
    // (Save to Files, AirDrop...); import opens the Files picker. Any copy of this port takes the file, including
    // ones built from another game version.
    public class ControlsFile : MonoBehaviour
    {
        internal const string Game = "Silksong";
        const string ObjectName = "IOSPort Controls File";

        [DllImport("__Internal")]
        static extern void IOSPortShareFile(string path);

        [DllImport("__Internal")]
        static extern void IOSPortPickFiles(string receiver);

        static string exportStatus = "", importStatus = "";

        public static string ExportLabel => "EXPORT CONTROLS" + (exportStatus.Length > 0 ? " (" + exportStatus + ")" : "");

        public static string ImportLabel => "IMPORT CONTROLS" + (importStatus.Length > 0 ? " (" + importStatus + ")" : "");

        public static void Export()
        {
            try
            {
                string json = TouchControls.LayoutJson();
                if (json == null)
                {
                    exportStatus = "THE CONTROLS AREN'T UP YET";
                    return;
                }
                string path = Path.Combine(Application.temporaryCachePath, Game + " controls.json");
                File.WriteAllText(path, json);
                exportStatus = "SHARED";
                if (Application.platform == RuntimePlatform.IPhonePlayer)
                    IOSPortShareFile(path);
            }
            catch (Exception e)
            {
                Debug.LogError("[IOSPort] controls export failed: " + e);
                exportStatus = "FAILED";
            }
        }

        public static void Import()
        {
            if (Application.platform != RuntimePlatform.IPhonePlayer)
                return;
            if (GameObject.Find(ObjectName) == null)
                DontDestroyOnLoad(new GameObject(ObjectName, typeof(ControlsFile)));
            importStatus = "PICKING";
            IOSPortPickFiles(ObjectName);
        }

        // From the picker: the picked files' paths, one per line (copies in the app's tmp folder).
        void OnFilesPicked(string paths)
        {
            var files = paths.Split('\n').Where(p => p.Length > 0).ToList();
            importStatus = "";
            if (files.Count == 0)
            {
                TouchControls.RefreshSettings();
                return;
            }
            try
            {
                string problem = TouchControls.ImportLayout(File.ReadAllText(files[0]));
                importStatus = problem ?? "DONE";
            }
            catch (Exception e)
            {
                Debug.LogError("[IOSPort] controls import failed: " + e);
                importStatus = "FAILED";
            }
            foreach (var f in files)
                try { File.Delete(f); } catch (Exception) { }
            TouchControls.RefreshSettings();
        }
    }
}
