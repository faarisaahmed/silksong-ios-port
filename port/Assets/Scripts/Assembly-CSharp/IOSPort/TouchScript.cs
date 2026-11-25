using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace IOSPort
{
    // Testing aid: plays fake touches from Documents/iosport-touchscript.txt (deleted once read), for checking
    // the touch HUD in the Simulator. Lines: "<seconds after gameplay starts> down <finger> <x> <y>",
    // "<seconds> up <finger>" or "<seconds> shot <name>" (x/y are safe-area fractions, 0,0 = bottom left).
    // "sdown" takes whole-screen fractions instead; "press <InputControlType>" / "release" hold a virtual
    // controller button; "export" runs EXPORT SAVES and "import <files in Documents>" imports those files as IMPORT SAVES would; "pad <Input System layout>" plugs in a fake controller of that type (e.g. DualShock4GampadiOS) and "padpress"/"padrelease <control>" hold its buttons (e.g. select, leftShoulder); "noclip" and "warp" press the DebugTools buttons ("warp <scene> <gate>" goes elsewhere), "gates" logs the room's gates, "animcheck" logs animators with stale bindings, "menustyle <n>" shows a title screen style, "lever <name>" pulls that lever, "dial" logs the dial doors (animators and colliders); "cams" logs the cameras and blur planes, "disable <type>" turns that component off everywhere, "hide <name>" hides renderers by name, "front" logs what covers the middle of the screen; "rinfo <name>" logs those renderers' materials and shaders; "hud" logs the HUD blocks (HudLayout), "uistate" the menus' input state and selection, "deselect" clears the menu selection as a touch on nothing does, "rosaries <n>" picks some up; "fsmlog <object>" logs its FSMs state changes, "fsmstate <state> <object>" puts that object's PlayMaker FSM into a state (_ for spaces) "tp <x> <y>" moves Hornet and "pos <object>" logs where it is; "kill" deals Hornet lethal damage (to check the death effect); "god <InvincibilityStates>" sets the cheat invincibility, "silk" fills the silk spool, "setbool <PlayerData field> <true|false>" changes the save (hasDash...) and "hurt <damage> [object]" damages that enemy (or every active one). Mod menus (Unity UI, which fake touches don't reach): "uilist" logs the active buttons and text boxes with where they are, "uiclick <x> <y>" clicks what's there and "uitype <text>" types into the text box clicked last. A first line of "title"
    // starts the clock on the title screen instead of in gameplay.
    public class TouchScript : MonoBehaviour
    {
        string[] lines;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Bootstrap()
        {
            if (!Debug.isDebugBuild)
                return; // test aid only (Simulator builds are debug builds)
            string path = Path.Combine(Application.persistentDataPath, "iosport-touchscript.txt");
            if (!File.Exists(path))
                return;
            var go = new GameObject("IOSPort TouchScript");
            DontDestroyOnLoad(go);
            go.AddComponent<TouchScript>().lines = File.ReadAllLines(path);
            File.Delete(path);
        }

        IEnumerator Start()
        {
            var startState = lines.Length > 0 && lines[0].Trim() == "title" ? GlobalEnums.GameState.MAIN_MENU : GlobalEnums.GameState.PLAYING;
            while (GameManager.UnsafeInstance == null || GameManager.UnsafeInstance.GameState != startState)
                yield return null;
            float start = Time.unscaledTime;
            foreach (var line in lines)
            {
                var p = line.Split(' ');
                if (p.Length < 2 || !float.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float at))
                    continue;
                while (Time.unscaledTime - start < at)
                    yield return null;
                if (p[1] == "down" && p.Length >= 5)
                    TouchControls.TestTouches[int.Parse(p[2])] = new Vector2(float.Parse(p[3], CultureInfo.InvariantCulture), float.Parse(p[4], CultureInfo.InvariantCulture));
                else if (p[1] == "sdown" && p.Length >= 5)
                {
                    var sa = Screen.safeArea;
                    float x = float.Parse(p[3], CultureInfo.InvariantCulture) * Screen.width, y = float.Parse(p[4], CultureInfo.InvariantCulture) * Screen.height;
                    TouchControls.TestTouches[int.Parse(p[2])] = new Vector2((x - sa.x) / sa.width, (y - sa.y) / sa.height);
                }
                else if (p[1] == "press" && p.Length >= 3)
                    TouchGamepad.TestButton = (InControl.InputControlType)System.Enum.Parse(typeof(InControl.InputControlType), p[2]);
                else if (p[1] == "kill" && HeroController.instance != null)
                {
                    var hero = HeroController.instance;
                    hero.TakeDamage(hero.gameObject, GlobalEnums.CollisionSide.top, 999, GlobalEnums.HazardType.ENEMY);
                }
                else if (p[1] == "god" && p.Length >= 3)
                    CheatManager.Invincibility = (CheatManager.InvincibilityStates)System.Enum.Parse(typeof(CheatManager.InvincibilityStates), p[2]);
                else if (p[1] == "silk" && HeroController.instance != null)
                    HeroController.instance.AddSilk(PlayerData.instance.CurrentSilkMax, false);
                else if (p[1] == "uilist")
                    UIList();
                else if (p[1] == "uiclick" && p.Length >= 4)
                    UIClick(float.Parse(p[2], CultureInfo.InvariantCulture), float.Parse(p[3], CultureInfo.InvariantCulture));
                else if (p[1] == "uitype" && p.Length >= 3)
                    UIType(string.Join(" ", p, 2, p.Length - 2));
                else if (p[1] == "setbool" && p.Length >= 4)
                    PlayerData.instance.SetBool(p[2], p[3] == "true");
                else if (p[1] == "hurt" && p.Length >= 3)
                {
                    string name = p.Length >= 4 ? string.Join(" ", p, 3, p.Length - 3) : null;
                    foreach (var hm in Object.FindObjectsByType<HealthManager>(FindObjectsSortMode.None))
                        if (hm.isActiveAndEnabled && !hm.isDead && (name == null || hm.name == name))
                        {
                            Debug.Log("[IOSPort] hurt " + hm.name + " hp " + hm.hp);
                            hm.ApplyExtraDamage(int.Parse(p[2]));
                        }
                }
                else if (p[1] == "export")
                    SaveExport.Export();
                else if (p[1] == "import" && p.Length >= 3)
                    SaveImport.ImportFiles(System.Linq.Enumerable.ToList(System.Linq.Enumerable.Select(System.Linq.Enumerable.Skip(p, 2), f => Path.Combine(Application.persistentDataPath, f))));
                else if (p[1] == "pad" && p.Length >= 3)
                    TestPad.Add(p[2]);
                else if (p[1] == "padpress" && p.Length >= 3)
                    TestPad.Set(p[2], true);
                else if (p[1] == "padrelease" && p.Length >= 3)
                    TestPad.Set(p[2], false);
                else if (p[1] == "noclip")
                    DebugTools.ToggleNoclip();
                else if (p[1] == "warp" && p.Length >= 4)
                    DebugTools.WarpTo(p[2], p[3]);
                else if (p[1] == "warp")
                    DebugTools.WarpToVaultsDoor();
                else if (p[1] == "gates")
                    DebugTools.LogGates();
                else if (p[1] == "menustyle" && p.Length >= 3 && MenuStyles.Instance != null)
                {
                    var styles = MenuStyles.Instance.Styles;
                    int i = int.Parse(p[2]);
                    Debug.Log("[IOSPort] menu style " + i + " of " + styles.Length + ": " + (i < styles.Length ? styles[i].DisplayName : "?"));
                    if (i < styles.Length)
                        MenuStyles.Instance.SetStyle(i, false, false);
                }
                else if (p[1] == "lever" && p.Length >= 3)
                {
                    string name = string.Join(" ", p, 2, p.Length - 2);
                    foreach (var lever in Object.FindObjectsByType<Lever>(FindObjectsSortMode.None))
                        if (lever.name == name)
                            lever.OnHitDelayed.Invoke();
                }
                else if (p[1] == "dial")
                    foreach (var dial in Object.FindObjectsByType<DialDoorBridge>(FindObjectsSortMode.None))
                    {
                        string doors = "";
                        foreach (var a in dial.GetComponentsInChildren<Animator>(true))
                            doors += " " + a.name + (a.enabled ? "" : "(off)") + "=" + a.GetCurrentAnimatorStateInfo(0).shortNameHash + "@" + a.GetCurrentAnimatorStateInfo(0).normalizedTime.ToString("0.00");
                        string solid = "";
                        foreach (var c in dial.GetComponentsInChildren<Collider2D>())
                            if (c.enabled && !c.isTrigger)
                                solid += " " + c.name + "@" + c.bounds.center.ToString("0.0");
                        Debug.Log("[IOSPort] dial " + dial.name + " doors:" + doors + " solid:" + solid);
                    }
                else if (p[1] == "animcheck")
                    AnimatorRebind.Check();
                else if (p[1] == "probe" && p.Length >= 3)
                    DebugTools.ProbeGate(string.Join(" ", p, 2, p.Length - 2));
                else if (p[1] == "release")
                    TouchGamepad.TestButton = InControl.InputControlType.None;
                else if (p[1] == "up" && p.Length >= 3)
                    TouchControls.TestTouches.Remove(int.Parse(p[2]));
                else if (p[1] == "state")
                {
                    var gm = GameManager.UnsafeInstance;
                    var hero = HeroController.instance;
                    var handler = ManagerSingleton<InputHandler>.UnsafeInstance;
                    Debug.Log("[IOSPort] state: hero=" + (hero != null ? hero.transform.position.ToString() : "none")
                        + " device=" + InControl.InputManager.ActiveDevice?.Name
                        + " gameState=" + gm?.GameState + " paused=" + gm?.isPaused
                        + " inventory=" + (PlayerData.instance != null && PlayerData.instance.isInventoryOpen)
                        + " acceptingInput=" + (handler != null && handler.acceptingInput)
                        + " pauseBinding=" + (handler != null ? string.Join(",", System.Linq.Enumerable.Select(handler.inputActions.Pause.Bindings, b => b.ToString())) : "")
                        + " inventoryBinding=" + (handler != null ? string.Join(",", System.Linq.Enumerable.Select(handler.inputActions.OpenInventory.Bindings, b => b.ToString())) : "")
                        + " gamepadType=" + handler?.activeGamepadType + " style=" + InControl.InputManager.ActiveDevice?.DeviceStyle);
                }
                else if (p[1] == "cams")
                    LogCameras();
                else if (p[1] == "disable" && p.Length >= 3)
                {
                    foreach (var b in Object.FindObjectsByType<Behaviour>(FindObjectsSortMode.None))
                        if (b.GetType().Name == p[2])
                            b.enabled = false;
                }
                else if (p[1] == "hide" && p.Length >= 3)
                {
                    string name = string.Join(" ", p, 2, p.Length - 2);
                    foreach (var r in Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
                        if (r.name == name)
                            r.enabled = false;
                }
                else if (p[1] == "hidenearer" && p.Length >= 3)
                {
                    float z = float.Parse(p[2], CultureInfo.InvariantCulture);
                    foreach (var r in Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
                        if (r.bounds.center.z < z && r.gameObject.layer != 5)
                            r.enabled = false;
                }
                else if (p[1] == "fsmlog" && p.Length >= 3)
                    StartCoroutine(LogFsms(string.Join(" ", p, 2, p.Length - 2)));
                else if (p[1] == "fsmstate" && p.Length >= 4)
                {
                    string name = string.Join(" ", p, 3, p.Length - 3);
                    foreach (var fsm in Object.FindObjectsByType<PlayMakerFSM>(FindObjectsSortMode.None))
                        if (fsm.name == name)
                            fsm.SetState(p[2].Replace('_', ' '));
                }
                else if (p[1] == "tp" && p.Length >= 4 && HeroController.instance != null)
                {
                    var hero = HeroController.instance.transform;
                    hero.position = new Vector3(float.Parse(p[2], CultureInfo.InvariantCulture), float.Parse(p[3], CultureInfo.InvariantCulture), hero.position.z);
                }
                else if (p[1] == "pos" && p.Length >= 3)
                {
                    string name = string.Join(" ", p, 2, p.Length - 2);
                    foreach (var t in Object.FindObjectsByType<Transform>(FindObjectsSortMode.None))
                        if (t.name == name)
                        {
                            var anim = t.GetComponentInParent<Animator>();
                            Debug.Log($"[IOSPort] {t.name} (under {t.parent?.name}) at {t.position} local {t.localPosition}, animator " +
                                (anim == null ? "none" : (anim.enabled ? "on " : "off ") + anim.GetCurrentAnimatorStateInfo(0).normalizedTime.ToString("0.00")));
                        }
                }
                else if (p[1] == "front")
                    LogRenderersInView();
                else if (p[1] == "darkness")
                    SaveDarkness();
                else if (p[1] == "hud")
                {
                    for (int b = 0; b < HudLayout.BlockCount; b++)
                        Debug.Log("[IOSPort] hud " + (HudLayout.Block)b + ": shown=" + HudLayout.Shown[b] + " offset=" + HudLayout.Offsets[b]
                            + " base=" + (HudLayout.BaseRect((HudLayout.Block)b, out var r) ? r.ToString() : "not showing"));
                }
                else if (p[1] == "deselect" && UnityEngine.EventSystems.EventSystem.current != null)
                    UnityEngine.EventSystems.EventSystem.current.SetSelectedGameObject(null); // what a touch on nothing does to a menu
                else if (p[1] == "uistate")
                {
                    var ih = ManagerSingleton<InputHandler>.UnsafeInstance;
                    var es = UnityEngine.EventSystems.EventSystem.current;
                    var gm = GameManager.UnsafeInstance;
                    var ui = UIManager.instance;
                    Debug.Log("[IOSPort] uistate game=" + (gm != null ? gm.GameState.ToString() : "-") + " paused=" + (gm != null && gm.isPaused)
                        + " ui=" + (ui != null ? ui.uiState + "/" + ui.menuState : "-")
                        + " accepting=" + (ih != null && ih.acceptingInput) + " pauseAllowed=" + (ih != null && ih.PauseAllowed)
                        + " nav=" + (es != null && es.sendNavigationEvents)
                        + " selected=" + (es != null && es.currentSelectedGameObject != null ? es.currentSelectedGameObject.name + (es.currentSelectedGameObject.activeInHierarchy ? "" : "(inactive)") : "none")
                        + " module=" + (es != null && es.currentInputModule != null ? es.currentInputModule.GetType().Name : "none")
                        + " move=" + (ih != null ? ih.inputActions.MoveVector.Vector.ToString() : "-")
                        + " moduleMove=" + (ui != null && ui.inputModule.MoveAction != null ? ui.inputModule.MoveAction.Vector.ToString() : "null")
                        + " device=" + InControl.InputManager.ActiveDevice.Name + " last=" + (ih != null ? ih.inputActions.LastInputType.ToString() : "-")
                        + " fading=" + (ui != null && ui.IsFadingMenu));
                }
                else if (p[1] == "rosaries" && p.Length >= 3 && HeroController.instance != null)
                    HeroController.instance.AddGeo(int.Parse(p[2]));
                else if (p[1] == "rinfo" && p.Length >= 3)
                    LogRendererInfo(p[2]);
                else if (p[1] == "shot" && p.Length >= 3)
                    // On iOS the path is taken relative to the app's Documents folder.
                    ScreenCapture.CaptureScreenshot("touchtest_" + p[2] + ".png");
                Debug.Log("[IOSPort] touch script: " + line);
            }
        }

        // Fake Input System controller, to check how the game maps each controller type's buttons.
        static class TestPad
        {
            static UnityEngine.InputSystem.InputDevice pad;

            public static void Add(string layout)
            {
                if (pad != null)
                    UnityEngine.InputSystem.InputSystem.RemoveDevice(pad);
                pad = UnityEngine.InputSystem.InputSystem.AddDevice(layout);
                Debug.Log("[IOSPort] test pad: " + pad.layout + " \"" + pad.displayName + "\"");
            }

            public static void Set(string control, bool down)
            {
                var button = pad?[control] as UnityEngine.InputSystem.Controls.ButtonControl;
                if (button == null)
                    return;
                using (UnityEngine.InputSystem.LowLevel.StateEvent.From(pad, out var ptr))
                {
                    UnityEngine.InputSystem.InputControlExtensions.WriteValueIntoEvent(button, down ? 1f : 0f, ptr);
                    UnityEngine.InputSystem.InputSystem.QueueEvent(ptr);
                }
            }
        }

        // For tracking down shader problems: the named renderers' materials and whether their shaders can draw.
        static void LogRendererInfo(string name)
        {
            Debug.Log("[IOSPort] rinfo: globalMaximumLOD=" + Shader.globalMaximumLOD + " tier=" + Platform.Current.GraphicsTier);
            foreach (var r in Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
            {
                if (r.name != name)
                    continue;
                var m = r.sharedMaterial;
                var sh = m != null ? m.shader : null;
                Debug.Log("[IOSPort] rinfo: " + r.name + " parent=" + r.transform.parent?.name + " visible=" + (r.enabled && r.gameObject.activeInHierarchy)
                    + " layer=" + r.sortingLayerName + "/" + r.sortingOrder + " material=" + m?.name + " shader=" + sh?.name
                    + " supported=" + sh?.isSupported + " shaderLOD=" + sh?.maximumLOD + " passes=" + m?.passCount
                    + " color=" + (r is SpriteRenderer sr ? sr.color.ToString() : "-") + " keywords=" + (m != null ? string.Join(",", m.shaderKeywords) : ""));
            }
        }

        // For tracking down darkness problems: saves the darkness cutout texture (touchtest_darkness.png) and logs
        // what draws into it.
        static void SaveDarkness()
        {
            var rt = Shader.GetGlobalTexture("_DarknessCutout") as RenderTexture;
            Debug.Log("[IOSPort] darkness cutout: " + (rt != null ? rt.name + " " + rt.width + "x" + rt.height + " " + rt.format : "none"));
            if (rt != null)
            {
                var old = RenderTexture.active;
                RenderTexture.active = rt;
                var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false);
                tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
                RenderTexture.active = old;
                File.WriteAllBytes(Path.Combine(Application.persistentDataPath, "touchtest_darkness.png"), tex.EncodeToPNG());
                Object.Destroy(tex);
            }
            foreach (var r in Object.FindObjectsByType<SpriteRenderer>(FindObjectsSortMode.None))
                if (r.gameObject.layer == 1 || r.sharedMaterial != null && r.sharedMaterial.shader.name == "Sprites/Darkness Sprite")
                    Debug.Log("[IOSPort] darkness sprite: " + r.name + " parent=" + r.transform.parent?.name + " layer=" + r.gameObject.layer
                        + " enabled=" + (r.enabled && r.gameObject.activeInHierarchy) + " color=" + r.color + " z=" + r.bounds.center.z
                        + " shader=" + r.sharedMaterial?.shader.name + " keywords=" + string.Join(",", r.sharedMaterial != null ? r.sharedMaterial.shaderKeywords : new string[0]));
            foreach (var cam in Camera.allCameras)
                if (cam.name == "Darkness Camera")
                    Debug.Log("[IOSPort] darkness camera clear=" + cam.clearFlags + " bg=" + cam.backgroundColor + " mask=" + cam.cullingMask);
        }

        // For tracking down rendering problems: the visible renderers covering the middle of the screen, nearest first.
        // Logs every state change of the named object's FSMs (and its children's), with the animator states.
        static IEnumerator LogFsms(string name)
        {
            var last = new System.Collections.Generic.Dictionary<PlayMakerFSM, string>();
            while (true)
            {
                foreach (var fsm in Object.FindObjectsByType<PlayMakerFSM>(FindObjectsSortMode.None))
                {
                    var t = fsm.transform;
                    while (t != null && t.name != name)
                        t = t.parent;
                    if (t == null || (last.TryGetValue(fsm, out string was) && was == fsm.ActiveStateName))
                        continue;
                    last[fsm] = fsm.ActiveStateName;
                    string anims = "";
                    foreach (var a in t.GetComponentsInChildren<Animator>())
                        anims += " " + a.name + (a.isActiveAndEnabled ? "" : "(off)") + "=" + a.GetCurrentAnimatorStateInfo(0).shortNameHash + "@" + a.GetCurrentAnimatorStateInfo(0).normalizedTime.ToString("0.00");
                    Debug.Log("[IOSPort] fsm " + fsm.name + "/" + fsm.FsmName + " -> " + fsm.ActiveStateName + " t=" + Time.time.ToString("0.0") + anims);
                }
                yield return null;
            }
        }

        static void LogRenderersInView()
        {
            var cam = GameCameras.instance != null ? GameCameras.instance.tk2dCam.GetComponent<Camera>() : Camera.main;
            var ray = cam.transform.position;
            var hits = new System.Collections.Generic.List<Renderer>();
            var all = Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None);
            foreach (var r in all)
            {
                var b = r.bounds;
                if (r.enabled && r.gameObject.activeInHierarchy && b.min.x <= ray.x && b.max.x >= ray.x && b.min.y <= ray.y && b.max.y >= ray.y)
                    hits.Add(r);
            }
            Debug.Log("[IOSPort] renderers: " + all.Length + ", covering the middle: " + hits.Count + " (camera " + cam.name + " at " + ray + ")");
            hits.Sort((a, b) => a.bounds.center.z.CompareTo(b.bounds.center.z));
            foreach (var r in hits)
                Debug.Log("[IOSPort] in view: " + r.name + " z=" + r.bounds.center.z + " size=" + r.bounds.size
                    + " layer=" + r.sortingLayerName + "/" + r.sortingOrder + " shader=" + r.sharedMaterial?.shader.name
                    + " queue=" + r.sharedMaterial?.renderQueue + " parent=" + r.transform.parent?.name);
        }

        // For tracking down rendering problems: every camera, its effects, and the blur planes.
        static void LogCameras()
        {
            foreach (var cam in Camera.allCameras)
            {
                var effects = new System.Collections.Generic.List<string>();
                foreach (var b in cam.GetComponents<Behaviour>())
                    if (!(b is Camera))
                        effects.Add(b.GetType().Name + (b.enabled ? "" : "(off)"));
                Debug.Log("[IOSPort] camera " + cam.name + " depth=" + cam.depth + " pos=" + cam.transform.position
                    + " near=" + cam.nearClipPlane + " far=" + cam.farClipPlane + " ortho=" + cam.orthographic
                    + " target=" + (cam.targetTexture != null ? cam.targetTexture.name : "screen")
                    + " mask=" + cam.cullingMask + " effects=" + string.Join(",", effects));
            }
            for (int i = 0; i < BlurPlane.BlurPlaneCount; i++)
            {
                var plane = BlurPlane.GetBlurPlane(i);
                var r = plane.GetComponent<MeshRenderer>();
                Debug.Log("[IOSPort] blur plane " + plane.name + " z=" + plane.PlaneZ + " scene=" + plane.gameObject.scene.name
                    + " bounds=" + r.bounds + " material=" + r.sharedMaterial?.shader.name);
            }
            Debug.Log("[IOSPort] camera blur spacing=" + CameraBlurPlane.Spacing + " vibrancy=" + CameraBlurPlane.Vibrancy
                + " maskLerp=" + CameraBlurPlane.MaskLerp);
        }

        GameObject lastClicked;

        static Vector2 SafeToScreen(float x, float y)
        {
            var sa = Screen.safeArea;
            return new Vector2(sa.x + x * sa.width, sa.y + y * sa.height);
        }

        static Vector2 ScreenToSafe(Vector2 point)
        {
            var sa = Screen.safeArea;
            return new Vector2((point.x - sa.x) / sa.width, (point.y - sa.y) / sa.height);
        }

        static void UIList()
        {
            foreach (var selectable in Selectable.allSelectablesArray)
            {
                if (!selectable.isActiveAndEnabled || !(selectable.transform is RectTransform rect))
                    continue;
                var canvas = selectable.GetComponentInParent<Canvas>();
                var cam = canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay ? canvas.worldCamera : null;
                var corners = new Vector3[4];
                rect.GetWorldCorners(corners);
                var center = ScreenToSafe(RectTransformUtility.WorldToScreenPoint(cam, (corners[0] + corners[2]) / 2f));
                string label = selectable is InputField field ? "input '" + field.text + "'" : "'" + selectable.GetComponentInChildren<Text>(true)?.text + "'";
                Debug.Log("[IOSPort] ui " + selectable.GetType().Name + " " + selectable.name + " " + label
                    + " at " + center.x.ToString("0.000", CultureInfo.InvariantCulture) + " " + center.y.ToString("0.000", CultureInfo.InvariantCulture));
            }
        }

        void UIClick(float x, float y)
        {
            var es = EventSystem.current;
            if (es == null)
            {
                Debug.Log("[IOSPort] uiclick: no EventSystem");
                return;
            }
            var data = new PointerEventData(es) { position = SafeToScreen(x, y), button = PointerEventData.InputButton.Left };
            var hits = new List<RaycastResult>();
            es.RaycastAll(data, hits);
            if (hits.Count == 0)
            {
                Debug.Log("[IOSPort] uiclick: nothing at " + x + " " + y);
                return;
            }
            var go = hits[0].gameObject;
            data.pointerCurrentRaycast = data.pointerPressRaycast = hits[0];
            // A touch enters what it lands on first (some mod buttons only fire on release while hovered).
            ExecuteEvents.ExecuteHierarchy(go, data, ExecuteEvents.pointerEnterHandler);
            var pressed = ExecuteEvents.ExecuteHierarchy(go, data, ExecuteEvents.pointerDownHandler) ?? ExecuteEvents.GetEventHandler<IPointerClickHandler>(go);
            data.pointerPress = pressed;
            ExecuteEvents.Execute(pressed, data, ExecuteEvents.pointerUpHandler);
            ExecuteEvents.Execute(pressed, data, ExecuteEvents.pointerClickHandler);
            lastClicked = pressed ?? go;
            Debug.Log("[IOSPort] uiclick: " + go.name + " -> " + (pressed != null ? pressed.name : "no handler"));
        }

        void UIType(string text)
        {
            var field = lastClicked != null ? lastClicked.GetComponentInParent<InputField>() : null;
            if (field == null)
            {
                Debug.Log("[IOSPort] uitype: click a text box first");
                return;
            }
            field.text = text;
            field.onEndEdit.Invoke(text);
            Debug.Log("[IOSPort] uitype: " + field.name + " = " + text);
        }
    }
}
