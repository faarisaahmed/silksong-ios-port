using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace IOSPort
{
    // FaarisPorts loading screen. iOS shows the same picture as the launch screen while the app starts (IOSBuild);
    // from Unity's first frame this carries on from it, zooms it in slowly while the game loads, and fades it out
    // once the game is ready (the Team Cherry intro starting, the first-run language select, or the title menu).
    public class StartupSplash : MonoBehaviour
    {
        const float FadeOutSeconds = 0.6f;
        const float MinSeconds = 1.5f;        // shown at least this long
        const float ZoomPerSecond = 0.02f;    // slow push-in: about 10% bigger after 5 seconds
        const float MaxZoomStep = 0.05f;
        const float TimeoutSeconds = 60f;

        Texture2D texture;
        CanvasGroup group;
        RectTransform frame;
        float shownAt = -1f;
        float zoomed;
        float fadeStart = -1f;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Bootstrap()
        {
            if (!Application.isMobilePlatform)
                return;
            var texture = Resources.Load<Texture2D>("IOSPortSplash/Splash");
            if (texture == null)
                return;
            var go = new GameObject("IOSPort Startup Splash");
            DontDestroyOnLoad(go);
            var splash = go.AddComponent<StartupSplash>();
            splash.texture = texture;

            var canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = short.MaxValue;
            splash.group = go.AddComponent<CanvasGroup>();
            splash.group.blocksRaycasts = false;
            splash.group.interactable = false;

            var black = new GameObject("Background", typeof(RectTransform)).AddComponent<RawImage>();
            black.transform.SetParent(go.transform, false);
            black.color = Color.black;
            Stretch(black.rectTransform);

            // Placed like the launch screen (IOSBuild): the screen's size raised 5% (the picture's bottom edge is black,
            // like the background), the picture filling it from the centre. The frame is what zooms, around the label
            // rather than the centre, so "FaarisPorts" stays clear of the screen's rounded bottom edge.
            var frame = new GameObject("Frame", typeof(RectTransform)).GetComponent<RectTransform>();
            frame.SetParent(go.transform, false);
            frame.anchorMin = new Vector2(0f, 0.05f);
            frame.anchorMax = new Vector2(1f, 1.05f);
            frame.offsetMin = frame.offsetMax = Vector2.zero;
            frame.pivot = new Vector2(0.5f, 0.12f);
            splash.frame = frame;

            var image = new GameObject("Image", typeof(RectTransform)).AddComponent<RawImage>();
            image.transform.SetParent(frame, false);
            image.texture = texture;
            Stretch(image.rectTransform);
            var fitter = image.gameObject.AddComponent<AspectRatioFitter>();
            fitter.aspectMode = AspectRatioFitter.AspectMode.EnvelopeParent;
            fitter.aspectRatio = (float)texture.width / texture.height;
        }

        static void Stretch(RectTransform rt)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = rt.offsetMax = Vector2.zero;
        }

        void Update()
        {
            if (shownAt < 0f)
                shownAt = Time.unscaledTime;
            float shown = Time.unscaledTime - shownAt;
            // Mods starting up hold some frames for seconds; counting only a short step for those keeps the zoom from
            // jumping ahead after each one.
            zoomed += Mathf.Min(Time.unscaledDeltaTime, MaxZoomStep);
            frame.localScale = Vector3.one * (1f + ZoomPerSecond * zoomed);

            if (fadeStart < 0f)
            {
                if (shown >= MinSeconds && (GameReady() || Time.realtimeSinceStartup > TimeoutSeconds))
                {
                    fadeStart = Time.unscaledTime;
                    Debug.Log($"[IOSPort] loading screen fading out at {Time.realtimeSinceStartup:F1}s");
                }
                return;
            }
            float t = (Time.unscaledTime - fadeStart) / FadeOutSeconds;
            group.alpha = 1f - Mathf.SmoothStep(0f, 1f, t);
            if (t >= 1f)
            {
                Destroy(gameObject);
                Resources.UnloadAsset(texture);
            }
        }

        static bool GameReady()
        {
            var start = FindAnyObjectByType<StartManager>();
            if (start != null && start.startManagerAnimator != null && start.startManagerAnimator.GetBool("WillShowQuote"))
                return true;
            if (FindAnyObjectByType<LanguageSelector>() != null)
                return true;
            return SceneManager.GetActiveScene().name == "Menu_Title";
        }
    }
}
