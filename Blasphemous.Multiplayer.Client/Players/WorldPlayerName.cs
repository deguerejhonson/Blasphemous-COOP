using Blasphemous.Multiplayer.Common;
using UnityEngine;
using UnityEngine.UI;

namespace Blasphemous.Multiplayer.Client.Players;

internal sealed class WorldPlayerName
{
    private const float Height = 2.30f;
    private const float WorldScale = 0.026f;
    private Canvas canvas;
    private Text text;
    private Text nameTemplate;
    private Outline outline;

    internal void Update(Camera camera, Transform owner, SpriteRenderer body, string playerName, byte colorIndex, bool visible)
    {
        if (!visible || owner == null || body == null)
        {
            if (text != null)
                text.enabled = false;
            return;
        }

        if (canvas == null || canvas.transform.parent != owner)
        {
            Clear();
            var template = UnityReferences.TextObject?.GetComponent<Text>();
            if (template == null)
                return;
            var holder = new GameObject("Player name in world", typeof(RectTransform), typeof(Canvas));
            holder.transform.SetParent(owner, false);
            holder.transform.localScale = Vector3.one * WorldScale;
            canvas = holder.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.overrideSorting = true;

            nameTemplate = template;
            text = Object.Instantiate(template, holder.transform, false);
            text.gameObject.SetActive(true);
            text.rectTransform.sizeDelta = new Vector2(180f, 32f);
            text.rectTransform.anchorMin = text.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
            text.rectTransform.anchoredPosition = Vector2.zero;
            text.resizeTextForBestFit = false;
            text.alignment = TextAnchor.MiddleCenter;
            text.raycastTarget = false;
            outline = text.GetComponent<Outline>() ?? text.gameObject.AddComponent<Outline>();
            outline.effectDistance = new Vector2(1f, -1f);
        }

        Vector3 anchor = owner.position + Vector3.up * Height;
        float scale = WorldScale;
        if (camera != null && camera.orthographic && camera.pixelHeight > 0)
        {
            float unitsPerPixel = 2f * camera.orthographicSize / camera.pixelHeight;
            Vector3 pixel = camera.WorldToScreenPoint(anchor);
            pixel.x = Mathf.Round(pixel.x);
            pixel.y = Mathf.Round(pixel.y);
            anchor = camera.ScreenToWorldPoint(pixel);
            scale = Mathf.Max(1f, Mathf.Round(WorldScale / unitsPerPixel)) * unitsPerPixel;
        }
        canvas.transform.position = anchor;
        Vector3 parentScale = owner.lossyScale;
        canvas.transform.localScale = new Vector3(
            scale / Mathf.Max(0.001f, Mathf.Abs(parentScale.x)),
            scale / Mathf.Max(0.001f, Mathf.Abs(parentScale.y)), scale);
        canvas.sortingLayerID = body.sortingLayerID;
        canvas.sortingOrder = body.sortingOrder - 1;
        text.enabled = true;
        if (text.text != playerName)
        {
            text.font = PlayerNameFont.ForText(nameTemplate, playerName);
            text.material = nameTemplate != null && text.font == nameTemplate.font ? nameTemplate.material : null;
            text.text = playerName;
        }
        bool rgb = colorIndex == Protocol.SupremeColorIndex;
        var color = rgb ? Color.white : PlayerNameColors.Get(colorIndex);
        text.color = color;
        SupremeRgbEffect.Apply(text, rgb);
        outline.effectColor = PlayerNameColors.Outline(color);
    }

    internal void Clear()
    {
        if (canvas != null)
            Object.Destroy(canvas.gameObject);
        canvas = null;
    }
}

