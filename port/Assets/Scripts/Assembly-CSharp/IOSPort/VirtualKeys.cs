using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace IOSPort
{
    // Keyboard keys pressed from the touch controls' key bar, for mods (most open their menus with F1-F12, some use
    // other keys). Mods' Input.GetKey/GetKeyDown/GetKeyUp calls are pointed here when they're loaded
    // (ModRewrites.RedirectKeys), and the keys also go to a virtual Input System keyboard for mods that read
    // Keyboard.current.
    public static class VirtualKeys
    {
        // The keys the layout editor offers for the bar, in the order its key picker shows them, with their labels,
        // their names for Input.GetKey("...") and the Input System's key.
        public static readonly (KeyCode key, string label, string name, Key inputKey)[] Choices = BuildChoices();

        static (KeyCode, string, string, Key)[] BuildChoices()
        {
            var list = new List<(KeyCode, string, string, Key)>();
            for (int i = 0; i < 12; i++)
                list.Add((KeyCode.F1 + i, "F" + (i + 1), "f" + (i + 1), Key.F1 + i));
            for (char c = 'A'; c <= 'Z'; c++)
                list.Add((KeyCode.A + (c - 'A'), c.ToString(), char.ToLowerInvariant(c).ToString(), Key.A + (c - 'A')));
            for (int i = 1; i <= 10; i++)
                list.Add((KeyCode.Alpha0 + i % 10, (i % 10).ToString(), (i % 10).ToString(), i == 10 ? Key.Digit0 : Key.Digit1 + (i - 1)));
            list.AddRange(new (KeyCode, string, string, Key)[]
            {
                (KeyCode.Escape, "ESC", "escape", Key.Escape), (KeyCode.Tab, "TAB", "tab", Key.Tab),
                (KeyCode.Backspace, "BKSP", "backspace", Key.Backspace), (KeyCode.Delete, "DEL", "delete", Key.Delete),
                (KeyCode.Return, "ENTER", "return", Key.Enter), (KeyCode.Space, "SPACE", "space", Key.Space),
                (KeyCode.LeftShift, "SHIFT", "left shift", Key.LeftShift), (KeyCode.LeftControl, "CTRL", "left ctrl", Key.LeftCtrl),
                (KeyCode.LeftAlt, "ALT", "left alt", Key.LeftAlt),
                (KeyCode.UpArrow, "UP", "up", Key.UpArrow), (KeyCode.DownArrow, "DOWN", "down", Key.DownArrow),
                (KeyCode.LeftArrow, "LEFT", "left", Key.LeftArrow), (KeyCode.RightArrow, "RIGHT", "right", Key.RightArrow),
                (KeyCode.Insert, "INS", "insert", Key.Insert), (KeyCode.Home, "HOME", "home", Key.Home), (KeyCode.End, "END", "end", Key.End),
                (KeyCode.PageUp, "PGUP", "page up", Key.PageUp), (KeyCode.PageDown, "PGDN", "page down", Key.PageDown),
                (KeyCode.BackQuote, "`", "`", Key.Backquote), (KeyCode.Minus, "-", "-", Key.Minus), (KeyCode.Equals, "=", "=", Key.Equals),
                (KeyCode.LeftBracket, "[", "[", Key.LeftBracket), (KeyCode.RightBracket, "]", "]", Key.RightBracket),
                (KeyCode.Semicolon, ";", ";", Key.Semicolon), (KeyCode.Quote, "'", "'", Key.Quote), (KeyCode.Comma, ",", ",", Key.Comma),
                (KeyCode.Period, ".", ".", Key.Period), (KeyCode.Slash, "/", "/", Key.Slash), (KeyCode.Backslash, "\\", "\\", Key.Backslash),
            });
            return list.ToArray();
        }

        public static string Label(KeyCode key)
        {
            foreach (var c in Choices)
                if (c.key == key)
                    return c.label;
            return key.ToString().ToUpperInvariant();
        }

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

        // Input.GetKey("f1") style names, for the keys the bar can have.
        static bool Parse(string name, out KeyCode key)
        {
            key = KeyCode.None;
            if (string.IsNullOrEmpty(name))
                return false;
            foreach (var c in Choices)
                if (string.Equals(c.name, name, StringComparison.OrdinalIgnoreCase))
                {
                    key = c.key;
                    return true;
                }
            return false;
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
                foreach (var c in Choices)
                    if (held.Contains(c.key))
                        state.Set(c.inputKey, true);
                InputSystem.QueueStateEvent(keyboard, state);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[IOSPort] virtual keyboard: " + e.Message);
            }
        }
    }
}
