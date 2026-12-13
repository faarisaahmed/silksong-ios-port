using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using GlobalEnums;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.UI;

namespace IOSPort
{
    // Mod loader builds: MODS on the title screen lists the mods in Documents/BepInEx/plugins with what happened to
    // each one when the game started (from IOSPort.Mods.UserMods, in the mod runtime), turns them off and on (moves
    // them to BepInEx/disabled and back), deletes them, and adds new ones from the Files picker: DLLs, or zips as
    // downloaded from Thunderstore or Nexus. Mods load when the game starts, so changes need a restart.
    // GET SKINS downloads Stitchwork (the skin mod) from Thunderstore and installs it like a picked zip; once it's
    // there the button is ADD SKINS, the same picker as ADD MODS (a skin's zip goes in like a mod's).
    public class ModsScreen : MonoBehaviour
    {
        const string ObjectName = "IOSPort Mods Screen";
        const int RowsPerPage = 5;
        const float ConfirmTime = 3f;
        static readonly Color TextColor = new Color(0.96f, 0.94f, 0.9f, 1f);
        static readonly Color ProblemColor = new Color(1f, 0.6f, 0.5f, 1f);
        static readonly string[] SkippedRootFiles = { "manifest.json", "icon.png", "readme.md", "changelog.md", "license", "license.txt", "license.md" };
        const string SsmpName = "SSMP";
        // The Stitchwork version the port's memory fixes for it (ModRewrites.FixStitchwork) were made and tested
        // against, so the button gets that one; a newer one added with ADD MODS still loads.
        const string SkinModPackage = "SilksongSkinCreators-Stitchwork-0.9.1";
        const string SkinModUrl = "https://thunderstore.io/package/download/SilksongSkinCreators/Stitchwork/0.9.1/";

        [DllImport("__Internal")]
        static extern void IOSPortPickFiles(string receiver);

        sealed class Entry
        {
            public string Name;  // file or folder name in plugins or disabled
            public bool On;
            public string Status;
            public bool Problem;
        }

        sealed class Row
        {
            public RectTransform Rect, Toggle, Delete;
            public Text Name, Status, ToggleLabel, DeleteLabel;
        }

        // Up on screen: the touch controls ignore touches meanwhile.
        public static bool Showing { get; private set; }

        Canvas canvas;
        RectTransform root, button, panel;
        Text message, pageLabel, quitLabel, skinsLabel;
        RectTransform prev, next, add, skins, quit, close;
        readonly List<Row> rows = new List<Row>();
        readonly List<Entry> entries = new List<Entry>();
        readonly HashSet<string> added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<int> fingers = new HashSet<int>();
        Font font, titleFont;
        Sprite panelSprite;
        bool open, changed, picking, downloading;
        int page;
        string deleteArmed;
        float deleteArmedUntil;

        static string Root => Path.Combine(Application.persistentDataPath, "BepInEx");
        static string Plugins => Path.Combine(Root, "plugins");
        static string Disabled => Path.Combine(Root, "disabled");

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Bootstrap()
        {
            if (!Application.isMobilePlatform || !VirtualKeys.ModLoader || GameObject.Find(ObjectName) != null)
                return;
            DontDestroyOnLoad(new GameObject(ObjectName, typeof(ModsScreen)));
        }

        void Awake()
        {
            font = Resources.Load<Font>("IOSPortFonts/TrajanPro-Regular") ?? Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            titleFont = Resources.Load<Font>("IOSPortFonts/TrajanPro-Bold") ?? font;
            panelSprite = MakeRoundedRect(64, 18);
            canvas = gameObject.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 32001; // over the touch controls
            gameObject.AddComponent<GraphicRaycaster>();
            Build();
        }

        // ---- layout ----

        void Build()
        {
            root = NewRect("safe area", transform);
            button = Box(root, "mods button", 0.1f);
            Label(button, "MODS", 30);

            // The shade takes UI raycasts, so taps on the screen never reach the title menu underneath.
            panel = NewRect("panel", root);
            Anchor(panel, Vector2.zero, Vector2.one);
            var shade = NewRect("shade", panel); // past the safe area, to the screen's edges
            Anchor(shade, Vector2.zero, Vector2.one);
            shade.offsetMin = new Vector2(-4000f, -4000f);
            shade.offsetMax = new Vector2(4000f, 4000f);
            shade.gameObject.AddComponent<Image>().color = new Color(0f, 0f, 0f, 0.6f);
            var body = Box(panel, "box", 0.85f, black: true);
            Anchor(body, new Vector2(0.11f, 0.04f), new Vector2(0.89f, 0.96f));
            var title = Label(body, "MODS", 40);
            title.font = titleFont;
            Anchor(title.rectTransform, new Vector2(0.05f, 0.9f), new Vector2(0.95f, 0.99f));
            message = Label(body, "", 24);
            Anchor(message.rectTransform, new Vector2(0.03f, 0.8f), new Vector2(0.97f, 0.9f));

            for (int i = 0; i < RowsPerPage; i++)
            {
                float y1 = 0.79f - i * 0.123f;
                var row = new Row { Rect = Box(body, "row " + i, 0.06f) };
                Anchor(row.Rect, new Vector2(0.03f, y1 - 0.113f), new Vector2(0.97f, y1));
                row.Name = Label(row.Rect, "", 26, TextAnchor.MiddleLeft);
                Anchor(row.Name.rectTransform, new Vector2(0.02f, 0.5f), new Vector2(0.66f, 0.97f));
                row.Status = Label(row.Rect, "", 20, TextAnchor.MiddleLeft);
                Anchor(row.Status.rectTransform, new Vector2(0.02f, 0.04f), new Vector2(0.66f, 0.5f));
                row.Toggle = Box(row.Rect, "toggle", 0.2f);
                Anchor(row.Toggle, new Vector2(0.68f, 0.14f), new Vector2(0.82f, 0.86f));
                row.ToggleLabel = Label(row.Toggle, "", 24);
                row.Delete = Box(row.Rect, "delete", 0.12f);
                Anchor(row.Delete, new Vector2(0.84f, 0.14f), new Vector2(0.98f, 0.86f));
                row.DeleteLabel = Label(row.Delete, "DELETE", 22);
                rows.Add(row);
            }

            prev = Box(body, "prev", 0.16f);
            Anchor(prev, new Vector2(0.03f, 0.115f), new Vector2(0.13f, 0.17f));
            Label(prev, "<", 30);
            next = Box(body, "next", 0.16f);
            Anchor(next, new Vector2(0.87f, 0.115f), new Vector2(0.97f, 0.17f));
            Label(next, ">", 30);
            pageLabel = Label(body, "", 22);
            Anchor(pageLabel.rectTransform, new Vector2(0.15f, 0.115f), new Vector2(0.85f, 0.17f));

            add = Box(body, "add", 0.22f);
            Anchor(add, new Vector2(0.03f, 0.02f), new Vector2(0.27f, 0.1f));
            Label(add, "ADD MODS", 26);
            skins = Box(body, "skins", 0.22f);
            Anchor(skins, new Vector2(0.29f, 0.02f), new Vector2(0.57f, 0.1f));
            skinsLabel = Label(skins, "", 26);
            quit = Box(body, "quit", 0.22f);
            Anchor(quit, new Vector2(0.59f, 0.02f), new Vector2(0.81f, 0.1f));
            quitLabel = Label(quit, "QUIT GAME", 26);
            close = Box(body, "close", 0.16f);
            Anchor(close, new Vector2(0.83f, 0.02f), new Vector2(0.97f, 0.1f));
            Label(close, "CLOSE", 26);
            panel.gameObject.SetActive(false);
        }

        void LateUpdate()
        {
            var safe = Screen.safeArea;
            float scale = canvas.scaleFactor;
            root.anchorMin = root.anchorMax = Vector2.zero;
            root.pivot = Vector2.zero;
            root.anchoredPosition = safe.position / scale;
            root.sizeDelta = safe.size / scale;
            // Right of the settings gear (TouchControls), same height.
            float h = 0.1f * safe.height;
            Anchor(button, new Vector2(0.09f, 0.9f - 0.05f), new Vector2(0.09f + 2.4f * h / safe.width, 0.95f));

            bool onMainMenu = OnMainMenu();
            if (open && !onMainMenu)
                open = false;
            panel.gameObject.SetActive(open);
            Showing = open;
            button.gameObject.SetActive(onMainMenu && !open && !SettingsOpen());

            foreach (var point in NewTaps())
            {
                if (!open)
                {
                    if (button.gameObject.activeSelf && Hit(button, point))
                        Open();
                    continue;
                }
                Tap(point);
            }
            if (open && deleteArmed != null && Time.unscaledTime > deleteArmedUntil)
            {
                deleteArmed = null;
                Refresh();
            }
        }

        static bool OnMainMenu()
        {
            // gm.ui, not UIManager.instance: that one searches the scene (and logs an error) while there's none.
            var gm = GameManager.UnsafeInstance;
            return gm != null && gm.GameState == GameState.MAIN_MENU && gm.ui != null && gm.ui.menuState == MainMenuState.MAIN_MENU;
        }

        // The touch controls' settings panel covers the title screen while it's open.
        static bool SettingsOpen()
        {
            var settings = GameObject.Find("IOSPort Touch Controls/settings");
            return settings != null && settings.activeInHierarchy;
        }

        IEnumerable<Vector2> NewTaps()
        {
            var taps = new List<Vector2>();
            var now = new HashSet<int>();
            for (int i = 0; i < Input.touchCount; i++)
            {
                var t = Input.GetTouch(i);
                if (t.phase == TouchPhase.Ended || t.phase == TouchPhase.Canceled)
                    continue;
                now.Add(t.fingerId);
                if (!fingers.Contains(t.fingerId))
                    taps.Add(t.position);
            }
            var safe = Screen.safeArea;
            foreach (var t in TouchControls.TestTouches) // scripted touches (TouchScript), in safe-area fractions
            {
                now.Add(100 + t.Key);
                if (!fingers.Contains(100 + t.Key))
                    taps.Add(new Vector2(safe.x + t.Value.x * safe.width, safe.y + t.Value.y * safe.height));
            }
            fingers.Clear();
            fingers.UnionWith(now);
            return taps;
        }

        static bool Hit(RectTransform rect, Vector2 point) => rect.gameObject.activeInHierarchy && RectTransformUtility.RectangleContainsScreenPoint(rect, point);

        // ---- actions ----

        void Open()
        {
            open = true;
            page = 0;
            deleteArmed = null;
            message.text = "Mods load when the game starts. Add them here, or in the Files app: this app's folder > BepInEx > plugins.";
            Refresh();
        }

        void Tap(Vector2 point)
        {
            if (picking || downloading)
                return;
            if (Hit(close, point))
            {
                open = false;
                return;
            }
            if (Hit(quit, point))
            {
                Application.Quit();
                return;
            }
            if (Hit(add, point))
            {
                AddMods();
                return;
            }
            if (Hit(skins, point))
            {
                bool? on = SkinModOn();
                if (on == null)
                    StartCoroutine(GetSkinMod());
                else if (on == false)
                    message.text = "Stitchwork (the skin mod) is turned off. Turn it on in the list, then add skins here.";
                else
                {
                    AddMods();
                    message.text = "Pick a Stitchwork skin's .zip (its PC download).";
                }
                return;
            }
            int pages = Mathf.Max(1, (entries.Count + RowsPerPage - 1) / RowsPerPage);
            if (Hit(prev, point) && page > 0) { page--; Refresh(); return; }
            if (Hit(next, point) && page < pages - 1) { page++; Refresh(); return; }
            for (int i = 0; i < rows.Count; i++)
            {
                int index = page * RowsPerPage + i;
                if (index >= entries.Count)
                    break;
                var entry = entries[index];
                if (Hit(rows[i].Toggle, point))
                {
                    Toggle(entry);
                    return;
                }
                if (Hit(rows[i].Delete, point))
                {
                    if (deleteArmed == entry.Name && Time.unscaledTime <= deleteArmedUntil)
                        Delete(entry);
                    else
                    {
                        deleteArmed = entry.Name;
                        deleteArmedUntil = Time.unscaledTime + ConfirmTime;
                        message.text = "Tap DELETE again to delete " + entry.Name + ".";
                    }
                    Refresh();
                    return;
                }
            }
        }

        void Toggle(Entry entry)
        {
            string from = Path.Combine(entry.On ? Plugins : Disabled, entry.Name);
            string to = Path.Combine(entry.On ? Disabled : Plugins, entry.Name);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                DeletePath(to);
                if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to);
                changed = true;
                message.text = entry.Name + (entry.On ? " turned off." : " turned on.") + " Quit and reopen the game for it to take effect.";
            }
            catch (Exception e)
            {
                message.text = "Couldn't move " + entry.Name + ": " + e.Message;
            }
            Refresh();
        }

        void Delete(Entry entry)
        {
            deleteArmed = null;
            try
            {
                DeletePath(Path.Combine(entry.On ? Plugins : Disabled, entry.Name));
                changed = true;
                message.text = entry.Name + " deleted. Quit and reopen the game for it to take effect.";
            }
            catch (Exception e)
            {
                message.text = "Couldn't delete " + entry.Name + ": " + e.Message;
            }
            Refresh();
        }

        static void DeletePath(string path)
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
            else if (File.Exists(path)) File.Delete(path);
        }

        void AddMods()
        {
            if (Application.platform != RuntimePlatform.IPhonePlayer)
                return;
            picking = true;
            message.text = "Pick mod DLLs or zips...";
            IOSPortPickFiles(ObjectName);
        }

        // From the picker: the picked files' paths, one per line.
        void OnFilesPicked(string paths)
        {
            picking = false;
            var files = paths.Split('\n').Where(p => p.Length > 0).ToList();
            if (files.Count == 0)
            {
                message.text = "Nothing added.";
                return;
            }
            var names = new List<string>();
            var problems = new List<string>();
            foreach (string file in files)
            {
                try
                {
                    string ext = Path.GetExtension(file).ToLowerInvariant();
                    if (ext == ".dll")
                    {
                        // SSMP only finds its addons next to SSMP.dll.
                        string ssmp = IsSsmpAddon(file) ? SsmpFolder() : null;
                        Directory.CreateDirectory(Plugins);
                        File.Copy(file, Path.Combine(ssmp ?? Plugins, Path.GetFileName(file)), true);
                        names.Add(Path.GetFileName(file) + (ssmp != null ? " (an SSMP addon, into SSMP's folder)" : ""));
                        added.Add(ssmp != null ? Path.GetFileName(ssmp) : Path.GetFileName(file));
                    }
                    else if (ext == ".zip")
                    {
                        string problem = InstallZip(file, out string name);
                        if (problem != null) problems.Add(problem);
                        else if (MoveSsmpAddon(name))
                        {
                            names.Add(name + " (an SSMP addon, into SSMP's folder)");
                            added.Add(SsmpName);
                        }
                        else { names.Add(name); added.Add(name); }
                    }
                    else
                        problems.Add(Path.GetFileName(file) + " isn't a mod (pick its .dll or .zip)");
                }
                catch (Exception e)
                {
                    problems.Add(Path.GetFileName(file) + ": " + e.Message);
                }
                finally
                {
                    try { File.Delete(file); } catch (Exception) { } // the picker's copy in tmp
                }
            }
            if (names.Count > 0)
                changed = true;
            message.text = (names.Count > 0 ? "Added " + string.Join(", ", names) + ". Quit and reopen the game to load " + (names.Count == 1 ? "it." : "them.") : "")
                + (problems.Count > 0 ? (names.Count > 0 ? " " : "") + string.Join(". ", problems) + "." : "");
            Refresh();
        }

        // The folder SSMP.dll is in, or null.
        static string SsmpFolder()
        {
            if (!Directory.Exists(Plugins))
                return null;
            string dll = Directory.GetFiles(Plugins, "SSMP.dll", SearchOption.AllDirectories).FirstOrDefault();
            return dll != null ? Path.GetDirectoryName(dll) : null;
        }

        // An SSMP addon refers to SSMP's addon API and isn't a BepInEx plugin of its own (SSMP loads it).
        static bool IsSsmpAddon(string dll)
        {
            if (Path.GetFileName(dll).Equals("SSMP.dll", StringComparison.OrdinalIgnoreCase))
                return false;
            string text = System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(dll));
            return text.Contains("SSMP.Api") && !text.Contains("BepInPlugin");
        }

        // A zip that turned out to be SSMP addons: its files move from plugins/<name> into SSMP's folder.
        static bool MoveSsmpAddon(string name)
        {
            string from = Path.Combine(Plugins, name), ssmp = SsmpFolder();
            if (ssmp == null || !Directory.Exists(from) || ssmp.StartsWith(from))
                return false;
            var dlls = Directory.GetFiles(from, "*.dll", SearchOption.AllDirectories);
            if (dlls.Length == 0 || !dlls.All(IsSsmpAddon))
                return false;
            foreach (string file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            {
                string to = Path.Combine(ssmp, file.Substring(from.Length + 1));
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                DeletePath(to);
                File.Move(file, to);
            }
            DeletePath(from);
            return true;
        }

        // Whether Stitchwork is in plugins (true) or turned off in disabled (false); null when it isn't there.
        static bool? SkinModOn()
        {
            if (Directory.Exists(Plugins) && Directory.EnumerateFiles(Plugins, "Stitchwork.dll", SearchOption.AllDirectories).Any())
                return true;
            if (Directory.Exists(Disabled) && Directory.EnumerateFiles(Disabled, "Stitchwork.dll", SearchOption.AllDirectories).Any())
                return false;
            return null;
        }

        IEnumerator GetSkinMod()
        {
            downloading = true;
            message.text = "Downloading Stitchwork (the skin mod)...";
            skinsLabel.text = "...";
            string file = Path.Combine(Application.temporaryCachePath, SkinModPackage + ".zip");
            using (var request = UnityWebRequest.Get(SkinModUrl))
            {
                request.downloadHandler = new DownloadHandlerFile(file) { removeFileOnAbort = true };
                yield return request.SendWebRequest();
                downloading = false;
                if (request.result != UnityWebRequest.Result.Success)
                {
                    message.text = "Couldn't download Stitchwork (" + request.error + "). Check the internet connection and try again.";
                    Refresh();
                    yield break;
                }
            }
            try
            {
                string problem = InstallZip(file, out string name);
                if (problem != null)
                    message.text = problem + ".";
                else
                {
                    changed = true;
                    added.Add(name);
                    message.text = "Stitchwork added. Tap ADD SKINS to add a skin's .zip, then quit and reopen the game.";
                }
            }
            catch (Exception e)
            {
                message.text = "Couldn't install Stitchwork: " + e.Message;
            }
            finally
            {
                try { File.Delete(file); } catch (Exception) { }
            }
            Refresh();
        }

        // A mod's zip: Thunderstore's (plugins/, config/, manifest.json...), a BepInEx folder, or just the files.
        // Its files go into plugins/<zip name>/, configs into config/. A Stitchwork skin pack has no DLLs, only a
        // Stitchwork (or Patchwork) folder, which Stitchwork finds anywhere under plugins.
        static string InstallZip(string file, out string name)
        {
            name = Path.GetFileNameWithoutExtension(file);
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            string target = Path.Combine(Plugins, name);
            string rootPath = Path.GetFullPath(Root) + Path.DirectorySeparatorChar;
            int dlls = 0, patchers = 0;
            bool skin;
            using (var zip = new ZipArchive(File.OpenRead(file), ZipArchiveMode.Read))
            {
                var items = zip.Entries.Where(e => e.Name.Length > 0).Select(e => (entry: e, path: e.FullName.Replace('\\', '/').TrimStart('/'))).ToList();
                skin = !items.Any(i => i.path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
                if (skin && !items.Any(i => IsSkinPath(i.path)))
                    return Path.GetFileName(file) + " has no mod DLLs or Stitchwork skins in it";
                DeletePath(target);
                foreach (var (entry, original) in items)
                {
                    string path = original.StartsWith("BepInEx/", StringComparison.OrdinalIgnoreCase) ? original.Substring(8) : original;
                    string top = path.Contains("/") ? path.Substring(0, path.IndexOf('/')).ToLowerInvariant() : "";
                    string rest = top.Length > 0 ? path.Substring(top.Length + 1) : path;
                    string dest;
                    if (top == "plugins") dest = Path.Combine(target, rest);
                    else if (top == "config") dest = Path.Combine(Root, "config", rest);
                    else if (top == "patchers") { patchers++; continue; }
                    else if (top.Length == 0 && SkippedRootFiles.Contains(path.ToLowerInvariant())) continue;
                    else dest = Path.Combine(target, path);
                    dest = Path.GetFullPath(dest);
                    if (!dest.StartsWith(rootPath))
                        continue; // "../" in the zip
                    if (dest.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                        dlls++;
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    using (var input = entry.Open())
                    using (var output = File.Create(dest))
                        input.CopyTo(output);
                }
            }
            if (dlls == 0 && !skin)
            {
                DeletePath(target);
                return Path.GetFileName(file) + (patchers > 0 ? " only has BepInEx patchers, which can't be added on the phone" : " has no mod DLLs in it");
            }
            return null;
        }

        static bool IsSkinPath(string path) =>
            ("/" + path).IndexOf("/Stitchwork/", StringComparison.OrdinalIgnoreCase) >= 0
            || ("/" + path).IndexOf("/Patchwork/", StringComparison.OrdinalIgnoreCase) >= 0;

        static bool HasSkin(string dir) =>
            Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories).Any(d => IsSkinPath(d.Replace('\\', '/') + "/"));

        // ---- list ----

        void Refresh()
        {
            Scan();
            int pages = Mathf.Max(1, (entries.Count + RowsPerPage - 1) / RowsPerPage);
            page = Mathf.Clamp(page, 0, pages - 1);
            for (int i = 0; i < rows.Count; i++)
            {
                int index = page * RowsPerPage + i;
                var row = rows[i];
                row.Rect.gameObject.SetActive(index < entries.Count);
                if (index >= entries.Count)
                    continue;
                var e = entries[index];
                row.Name.text = e.Name;
                row.Name.color = e.On ? TextColor : new Color(TextColor.r, TextColor.g, TextColor.b, 0.5f);
                row.Status.text = e.Status;
                row.Status.color = e.Problem ? ProblemColor : new Color(TextColor.r, TextColor.g, TextColor.b, 0.75f);
                row.ToggleLabel.text = e.On ? "ON" : "OFF";
                row.Toggle.GetComponent<Image>().color = new Color(1f, 1f, 1f, e.On ? 0.3f : 0.1f);
                row.DeleteLabel.text = deleteArmed == e.Name ? "SURE?" : "DELETE";
            }
            if (entries.Count == 0)
            {
                rows[0].Rect.gameObject.SetActive(true);
                rows[0].Name.text = "No mods yet";
                rows[0].Status.text = "ADD MODS, then pick a mod's .dll or .zip (its PC BepInEx 5 download)";
                rows[0].Status.color = TextColor;
                rows[0].Toggle.gameObject.SetActive(false);
                rows[0].Delete.gameObject.SetActive(false);
            }
            else
            {
                rows[0].Toggle.gameObject.SetActive(true);
                rows[0].Delete.gameObject.SetActive(true);
            }
            pageLabel.text = pages > 1 ? "Page " + (page + 1) + " of " + pages : "";
            prev.gameObject.SetActive(pages > 1);
            next.gameObject.SetActive(pages > 1);
            quitLabel.text = changed ? "QUIT TO APPLY" : "QUIT GAME";
            skinsLabel.text = SkinModOn() == null ? "GET SKINS" : "ADD SKINS";
            quit.GetComponent<Image>().color = new Color(1f, changed ? 0.82f : 1f, changed ? 0.4f : 1f, changed ? 0.45f : 0.22f);
        }

        // Each folder or loose DLL in plugins and disabled is one entry, in name order whether on or off (so a row
        // doesn't move away when it's turned off).
        void Scan()
        {
            entries.Clear();
            var loaded = LoadedMods();
            foreach (var (dir, on) in new[] { (Plugins, true), (Disabled, false) })
            {
                if (!Directory.Exists(dir))
                    continue;
                var names = Directory.GetDirectories(dir).Select(Path.GetFileName)
                    .Concat(Directory.GetFiles(dir, "*.dll").Select(Path.GetFileName))
                    .Where(n => !n.StartsWith("."))
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase);
                foreach (string name in names)
                {
                    var e = new Entry { Name = name, On = on };
                    Describe(e, Path.Combine(dir, name), loaded);
                    entries.Add(e);
                }
            }
            entries.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        }

        void Describe(Entry e, string path, List<(string file, string error, List<string> plugins)> loaded)
        {
            if (!e.On)
            {
                e.Status = "Off";
                return;
            }
            var mine = loaded.Where(m => m.file.Equals(e.Name, StringComparison.OrdinalIgnoreCase)
                || m.file.StartsWith(e.Name + "/", StringComparison.OrdinalIgnoreCase)).ToList();
            if (mine.Count == 0)
            {
                bool hasDll = File.Exists(path) || Directory.Exists(path) && Directory.GetFiles(path, "*.dll", SearchOption.AllDirectories).Length > 0;
                bool skin = !hasDll && Directory.Exists(path) && HasSkin(path);
                e.Status = skin ? "A Stitchwork skin" : !hasDll ? "No DLLs in here" : "Loads the next time the game starts";
                e.Problem = !hasDll && !skin;
                return;
            }
            var problem = mine.FirstOrDefault(m => m.error != null && !m.error.StartsWith("already"));
            if (problem.file != null)
            {
                e.Status = Path.GetFileName(problem.file) + ": " + problem.error;
                e.Problem = true;
                return;
            }
            var plugins = mine.SelectMany(m => m.plugins).ToList();
            bool builtIn = mine.All(m => m.error != null);
            e.Status = plugins.Count > 0 ? "Running: " + string.Join(", ", plugins)
                : builtIn ? "Built into the app already, so this copy isn't needed" : "Loaded (a library for other mods)";
        }

        // What IOSPort.Mods.UserMods found at startup: file (relative to plugins), error, plugin names.
        static List<(string file, string error, List<string> plugins)> LoadedMods()
        {
            var result = new List<(string, string, List<string>)>();
            var type = Type.GetType("IOSPort.Mods.UserMods, IOSPort.ModRuntime");
            if (!(type?.GetField("Mods", BindingFlags.Static | BindingFlags.Public)?.GetValue(null) is IList mods))
                return result;
            foreach (var mod in mods)
            {
                var t = mod.GetType();
                string file = ((string)t.GetField("File").GetValue(mod) ?? "").Replace('\\', '/');
                var plugins = ((IEnumerable)t.GetField("Plugins").GetValue(mod)).Cast<string>().ToList();
                result.Add((file, (string)t.GetField("Error").GetValue(mod), plugins));
            }
            return result;
        }

        // ---- UI helpers ----

        RectTransform Box(RectTransform parent, string name, float alpha, bool black = false)
        {
            var rect = NewRect(name, parent);
            var image = rect.gameObject.AddComponent<Image>();
            image.sprite = panelSprite;
            image.type = Image.Type.Sliced;
            image.color = black ? new Color(0f, 0f, 0f, alpha) : new Color(1f, 1f, 1f, alpha);
            return rect;
        }

        Text Label(RectTransform parent, string value, int maxSize, TextAnchor alignment = TextAnchor.MiddleCenter)
        {
            var text = NewRect("label", parent).gameObject.AddComponent<Text>();
            Anchor(text.rectTransform, Vector2.zero, Vector2.one);
            text.font = font;
            text.text = value;
            text.alignment = alignment;
            text.resizeTextForBestFit = true;
            text.resizeTextMinSize = 10;
            text.resizeTextMaxSize = maxSize;
            text.color = TextColor;
            text.raycastTarget = false;
            return text;
        }

        static RectTransform NewRect(string name, Transform parent)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            return (RectTransform)go.transform;
        }

        static void Anchor(RectTransform rect, Vector2 min, Vector2 max)
        {
            rect.anchorMin = min;
            rect.anchorMax = max;
            rect.offsetMin = rect.offsetMax = Vector2.zero;
        }

        static Sprite MakeRoundedRect(int size, float radius)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            float half = size * 0.5f;
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float qx = Mathf.Max(Mathf.Abs(x + 0.5f - half) - (half - radius), 0f);
                float qy = Mathf.Max(Mathf.Abs(y + 0.5f - half) - (half - radius), 0f);
                float dist = Mathf.Sqrt(qx * qx + qy * qy) - radius;
                tex.SetPixel(x, y, new Color(1f, 1f, 1f, Mathf.Clamp01(0.5f - dist)));
            }
            tex.Apply();
            float b = radius + 2f;
            return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(b, b, b, b));
        }
    }
}
