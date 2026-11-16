using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace IOSPort
{
    // Keyboard keys pressed from the touch controls' F-key bar, for mods (most open their menus with F1-F12).
    // Mods' Input.GetKey/GetKeyDown/GetKeyUp calls are pointed here when they're loaded (ModRewrites.RedirectKeys),
    // and the keys also go to a virtual Input System keyboard for mods that read Keyboard.current.
    public static class VirtualKeys
    {
        static readonly HashSet<KeyCode> held = new HashSet<KeyCode>();
        static readonly Dictionary<KeyCode, int> downFrame = new Dictionary<KeyCode, int>();
        static readonly Dictionary<KeyCode, int> upFrame = new Dictionary<KeyCode, int>();
        static Keyboard keyboard;
        static bool keyboardDirty;
        static bool? modsPresent;

        // Mods can be in this build: the mod loader, or mods built in by ./build.
        public static bool ModsPresent
        {
            get
            {
                if (modsPresent == null)
                {
                    string dir = Path.Combine(Application.streamingAssetsPath, "BepInEx", "iosport");
                    try
                    {
                        modsPresent = File.Exists(Path.Combine(dir, "mod-loader.txt"))
                            || File.Exists(Path.Combine(dir, "plugins.txt")) && File.ReadAllText(Path.Combine(dir, "plugins.txt")).Trim().Length > 0;
                    }
                    catch (Exception)
                    {
                        modsPresent = false;
                    }
                }
                return modsPresent.Value;
            }
        }

        public static bool ModLoader => ModsPresent && File.Exists(Path.Combine(Application.streamingAssetsPath, "BepInEx", "iosport", "mod-loader.txt"));

        // Called by the touch controls each frame they change.
        public static void Set(KeyCode key, bool down)
        {
            if (down == held.Contains(key))
                return;
            if (down)
            {
                held.Add(key);
                downFrame[key] = Time.frameCount;
            }
            else
            {
                held.Remove(key);
                upFrame[key] = Time.frameCount;
            }
            keyboardDirty = true;
            SendToInputSystem();
        }

        public static bool GetKey(KeyCode key) => held.Contains(key) || Input.GetKey(key);
        public static bool GetKeyDown(KeyCode key) => downFrame.TryGetValue(key, out int f) && f == Time.frameCount || Input.GetKeyDown(key);
        public static bool GetKeyUp(KeyCode key) => upFrame.TryGetValue(key, out int f) && f == Time.frameCount || Input.GetKeyUp(key);

        public static bool GetKey(string name) => Parse(name, out var key) ? GetKey(key) : Input.GetKey(name);
        public static bool GetKeyDown(string name) => Parse(name, out var key) ? GetKeyDown(key) : Input.GetKeyDown(name);
        public static bool GetKeyUp(string name) => Parse(name, out var key) ? GetKeyUp(key) : Input.GetKeyUp(name);

        public static bool anyKey => held.Count > 0 || Input.anyKey;
        public static bool anyKeyDown
        {
            get
            {
                foreach (var f in downFrame.Values)
                    if (f == Time.frameCount)
                        return true;
                return Input.anyKeyDown;
            }
        }

        // Input.GetKey("f1") style names, for the keys the bar has.
        static bool Parse(string name, out KeyCode key)
        {
            key = KeyCode.None;
            if (string.IsNullOrEmpty(name) || name.Length < 2 || (name[0] != 'f' && name[0] != 'F'))
                return false;
            return int.TryParse(name.Substring(1), out int n) && n >= 1 && n <= 15 && (key = KeyCode.F1 + (n - 1)) != KeyCode.None;
        }

        // A keyboard device of our own, so Keyboard.current sees the bar's keys too.
        static void SendToInputSystem()
        {
            if (!keyboardDirty)
                return;
            keyboardDirty = false;
            try
            {
                if (keyboard == null)
                    keyboard = InputSystem.AddDevice<Keyboard>("IOSPort Touch Keys");
                var state = new KeyboardState();
                foreach (var k in held)
                    if (k >= KeyCode.F1 && k <= KeyCode.F12)
                        state.Set(Key.F1 + (k - KeyCode.F1), true);
                InputSystem.QueueStateEvent(keyboard, state);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[IOSPort] virtual keyboard: " + e.Message);
            }
        }
    }
}
