using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace IOSPort
{
    // The key bar of the touch controls (mod builds): keyboard keys (F1-F12 and ESC to start with; the layout editor adds,
    // removes and reorders them) and a close key, opened and closed by the FN button. Its width is set in the layout
    // editor by dragging its left or right edge; the keys wrap onto more rows when it's narrow. The close key always
    // takes the top-right spot. TouchControls owns it and feeds it touches.
    public class FKeyBar
    {
        public readonly RectTransform Rect;
        readonly Font font;
        readonly Sprite panelSprite;
        readonly Color textColor;
        readonly Image background;
        // The bar's keys, then the close key last.
        readonly List<Image> keys = new List<Image>();
        readonly List<Rect> keyRects = new List<Rect>(); // in screen pixels, for hit tests
        readonly Image[] grips = new Image[2];
        Rect barRect;
        float keyPixels;

        // Index of the close key (the one after the bar's keys).
        public int Close => keys.Count - 1;

        public FKeyBar(RectTransform parent, Font font, Sprite panelSprite, Color textColor)
        {
            this.font = font;
            this.panelSprite = panelSprite;
            this.textColor = textColor;
            Rect = new GameObject("F-key bar", typeof(RectTransform)).GetComponent<RectTransform>();
            Rect.SetParent(parent, false);
            Rect.anchorMin = Rect.anchorMax = Vector2.zero;
            Rect.pivot = new Vector2(0.5f, 1f); // its spot is the middle of its top edge, so rows add downwards
            // Not faded with the buttons: it's only up while being used.
            Rect.gameObject.AddComponent<CanvasGroup>().ignoreParentGroups = true;
            background = Rect.gameObject.AddComponent<Image>();
            background.sprite = panelSprite;
            background.type = Image.Type.Sliced;
            background.raycastTarget = false;
            // Edge handles, shown in the layout editor.
            for (int i = 0; i < 2; i++)
            {
                var grip = new GameObject(i == 0 ? "left edge" : "right edge", typeof(RectTransform)).GetComponent<RectTransform>();
                grip.SetParent(Rect, false);
                grip.anchorMin = grip.anchorMax = new Vector2(i, 0.5f);
                grips[i] = grip.gameObject.AddComponent<Image>();
                grips[i].sprite = panelSprite;
                grips[i].type = Image.Type.Sliced;
                grips[i].raycastTarget = false;
            }
            SetKeys(new KeyCode[0]);
        }

        // Rebuilds the keys; Place puts them where they go.
        public void SetKeys(IList<KeyCode> codes)
        {
            foreach (var k in keys)
                UnityEngine.Object.Destroy(k.gameObject);
            keys.Clear();
            keyRects.Clear();
            for (int i = 0; i <= codes.Count; i++)
            {
                bool close = i == codes.Count;
                var key = new GameObject(close ? "close" : codes[i].ToString(), typeof(RectTransform)).GetComponent<RectTransform>();
                key.SetParent(Rect, false);
                key.anchorMin = key.anchorMax = key.pivot = Vector2.zero;
                var image = key.gameObject.AddComponent<Image>();
                image.sprite = panelSprite;
                image.type = Image.Type.Sliced;
                image.raycastTarget = false;
                var text = new GameObject("label", typeof(RectTransform)).AddComponent<Text>();
                text.rectTransform.SetParent(key, false);
                text.rectTransform.anchorMin = Vector2.zero;
                text.rectTransform.anchorMax = Vector2.one;
                text.rectTransform.offsetMin = text.rectTransform.offsetMax = Vector2.zero;
                text.font = font;
                text.text = close ? "X" : VirtualKeys.Label(codes[i]);
                text.alignment = TextAnchor.MiddleCenter;
                text.resizeTextForBestFit = true;
                text.resizeTextMinSize = 8;
                text.resizeTextMaxSize = 40;
                text.color = textColor;
                text.raycastTarget = false;
                keys.Add(image);
                keyRects.Add(default);
            }
            foreach (var grip in grips)
                grip.rectTransform.SetAsLastSibling();
        }

        // Smallest width that still fits one key, as a fraction of `areaWidth` pixels.
        public static float MinWidth(float keySize, Rect safeArea) => (keySize * safeArea.height * 1.6f) / safeArea.width;

        // top: middle of the top edge, in canvas units; width and key size in screen pixels.
        public void Place(Vector2 top, float width, float key, float scale)
        {
            keyPixels = key;
            int count = keys.Count;
            float gap = key * 0.14f, pad = key * 0.22f;
            int cols = Mathf.Clamp(Mathf.FloorToInt((width - 2f * pad + gap) / (key + gap)), 1, count);
            int rows = (count + cols - 1) / cols;
            float height = rows * key + (rows - 1) * gap + 2f * pad;
            Rect.sizeDelta = new Vector2(width, height) / scale;
            Rect.anchoredPosition = top;
            barRect = new Rect(top.x * scale - width * 0.5f, top.y * scale - height, width, height);

            // Keys centred in the bar; the close key in the top-right cell, the others in reading order.
            float gridWidth = cols * key + (cols - 1) * gap;
            float left = (width - gridWidth) * 0.5f;
            int f = 0;
            for (int row = 0; row < rows; row++)
            {
                for (int col = 0; col < cols; col++)
                {
                    int index = row == 0 && col == cols - 1 ? Close : f < Close ? f++ : -1;
                    if (index < 0)
                        continue;
                    var at = new Vector2(left + col * (key + gap), height - pad - key - row * (key + gap));
                    var r = keys[index].rectTransform;
                    r.anchoredPosition = at / scale;
                    r.sizeDelta = new Vector2(key, key) / scale;
                    keyRects[index] = new Rect(barRect.position + at, new Vector2(key, key));
                }
            }
            foreach (var grip in grips)
                grip.rectTransform.sizeDelta = new Vector2(key * 0.16f, Mathf.Min(height * 0.7f, key * 1.2f)) / scale;
        }

        public Rect ScreenRect => barRect;

        // Key under this point (with a little slack, as the keys sit close together), or -1.
        public int KeyAt(Vector2 point)
        {
            float slack = keyPixels * 0.07f;
            for (int i = 0; i < keyRects.Count; i++)
            {
                var r = keyRects[i];
                if (point.x >= r.xMin - slack && point.x <= r.xMax + slack && point.y >= r.yMin - slack && point.y <= r.yMax + slack)
                    return i;
            }
            return -1;
        }

        public bool Contains(Vector2 point, float slack = 0f) =>
            point.x >= barRect.xMin - slack && point.x <= barRect.xMax + slack && point.y >= barRect.yMin - slack && point.y <= barRect.yMax + slack;

        // -1 on the left edge, 1 on the right one, 0 elsewhere.
        public int EdgeAt(Vector2 point)
        {
            float reach = keyPixels * 0.45f;
            if (point.y < barRect.yMin - reach * 0.5f || point.y > barRect.yMax + reach * 0.5f)
                return 0;
            if (Mathf.Abs(point.x - barRect.xMin) <= reach)
                return -1;
            if (Mathf.Abs(point.x - barRect.xMax) <= reach)
                return 1;
            return 0;
        }

        // selectedKey: the key picked in the layout editor, lit like a selected button (-1 for none).
        public void Style(bool editing, bool selected, int selectedKey, Func<int, bool> pressed)
        {
            background.color = selected ? new Color(1f, 0.82f, 0.4f, 0.35f) : new Color(0f, 0f, 0f, 0.55f);
            for (int i = 0; i < keys.Count; i++)
            {
                bool down = !editing && pressed(i);
                keys[i].color = editing && i == selectedKey ? new Color(1f, 0.82f, 0.4f, 0.7f)
                    : down ? new Color(1f, 1f, 1f, 0.55f) : new Color(1f, 1f, 1f, i == Close ? 0.24f : 0.16f);
                keys[i].rectTransform.localScale = Vector3.one * (down ? 0.92f : 1f);
            }
            foreach (var grip in grips)
            {
                grip.gameObject.SetActive(editing);
                grip.color = selected ? new Color(1f, 0.82f, 0.4f, 0.9f) : new Color(1f, 1f, 1f, 0.6f);
            }
        }
    }
}
