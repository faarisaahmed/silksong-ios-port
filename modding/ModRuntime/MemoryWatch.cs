using System;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace IOSPort.Mods
{
    // iOS closes the game without a word when it uses more memory than the phone can spare, which with mods looks like
    // a random crash. This logs what the game uses and how much it has left at each scene change and every 30 s, so
    // the log shows how close it got, and frees what it can when iOS warns that memory is running out.
    public class MemoryWatch : MonoBehaviour
    {
        const float Interval = 30f;

        [DllImport("__Internal")] static extern long IOSPortMemoryUsed();
        [DllImport("__Internal")] static extern long IOSPortMemoryLeft();

        static ManualLogSource log;
        static bool native = true;
        static long lowest = long.MaxValue;
        float next, nextSweep;

        internal static void Start(ManualLogSource source)
        {
            log = source;
            var go = new GameObject("IOSPort Memory");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<MemoryWatch>();
            SceneManager.activeSceneChanged += (from, to) => Report("entered " + to.name);
            Application.lowMemory += OnLowMemory;
            Report("mods loaded");
        }

        void Update()
        {
            if (Time.unscaledTime < nextSweep)
                return;
            nextSweep = Time.unscaledTime + 5f;
            SkinMemory.Sweep();
            if (Time.unscaledTime < next)
                return;
            next = Time.unscaledTime + Interval;
            Report(null);
        }

        static void OnLowMemory()
        {
            Report("iOS says memory is low");
            int freed = SkinMemory.Sweep();
            GC.Collect();
            Resources.UnloadUnusedAssets();
            log?.LogWarning("Freed unused assets" + (freed > 0 ? " and " + freed + " skin sheet copies" : ""));
        }

        // "Memory (entered Bone_04): 1712 MB used, 486 MB left (least so far 301 MB); managed heap 280 MB; skin sheets 96 MB"
        internal static void Report(string when)
        {
            if (log == null || !native)
                return;
            long used, left;
            try
            {
                used = IOSPortMemoryUsed();
                left = IOSPortMemoryLeft();
            }
            catch (Exception e) when (e is EntryPointNotFoundException || e is DllNotFoundException)
            {
                native = false; // not on a phone (the editor)
                return;
            }
            if (left > 0 && left < lowest)
                lowest = left;
            long skins = SkinMemory.SheetBytes();
            string line = "Memory" + (when != null ? " (" + when + ")" : "") + ": " + Mb(used) + " used, " + Mb(left) + " left"
                + (lowest < long.MaxValue ? " (least so far " + Mb(lowest) + ")" : "")
                + "; managed heap " + Mb(GC.GetTotalMemory(false))
                + (skins > 0 ? "; skin sheets " + Mb(skins) : "");
            if (left > 0 && left < 200L << 20)
                log.LogWarning(line);
            else
                log.LogInfo(line);
        }

        static string Mb(long bytes) => (bytes >> 20) + " MB";
    }
}
