using System;
using System.Collections.Generic;
using Blasphemous.ModdingAPI;
using UnityEngine;
using LayoutItem = Blasphemous.Multiplayer.Client.Network.MultiplayerMenuLayout.Item;

namespace Blasphemous.Multiplayer.Client.Network;

internal sealed class MultiplayerMenuArt
{
    internal const float Width = 620f;
    internal const float Height = 548f;
    internal const float TopInset = 39f;
    internal const float TopBorderCenterY = 5f;
    private const float BaseScale = 0.70f;
    // The first opaque pixel of the base is 14 pixels above its center.
    private const float BaseFirstVisibleHeight = 14f * BaseScale;
    internal static readonly Rect NameFrame = new Rect(219f, 313f, 240f, 42f);
    internal static readonly Rect PasswordFrame = new Rect(219f, 357f, 240f, 42f);
    internal static readonly Rect LeftBorder = new(0f, 8f, 110f, 510f);
    internal static readonly Rect RightBorder = new(510f, 8f, 110f, 510f);
    private const float TopBorderWidth = 510f;
    private const float TopBorderHeight = TopBorderWidth * 30f / 346f;
    private static readonly Rect TopBorder = new((Width - TopBorderWidth) * 0.5f,
        TopBorderCenterY - TopBorderHeight * 0.5f, TopBorderWidth, TopBorderHeight);
    internal static readonly Color32 ShadowColor = new(0, 0, 0, 190);
    internal const float ShadowOffset = 3f;
    internal MultiplayerMenuLayout Layout { get; set; }

    private static readonly string[] TextureNames =
    {
        "BordaSuperior", "BordaInferior0", "BordaEsquerda0", "BordaDireita0",
        "BordaEsquerda1", "BordaDireita1", "BordaInferior2Animated", "CaixaCaracteres", "PressAnybutton", "bird_spritesheet", "AnimatedBackdrop",
        "platformRoots_core_0", "platformRoots_core_1", "CloseMenu"
    };
    private const int RootFrameCount = 11;
    private readonly Texture2D[] growingRoots = new Texture2D[RootFrameCount];
    private readonly Dictionary<string, Texture2D> textures = new();
    private readonly Rect[] firstCut = new Rect[4];
    private readonly Rect[] backdropPieces = new Rect[16];

    internal static bool PreviewEnabled { get; set; }
    internal static bool PreviewFamiliar { get; set; }

    private readonly Sprite[] alliedFrames = new Sprite[11];
    private readonly Sprite[] familiarFrames = new Sprite[9];
    private bool lastPreviewFamiliar;
    private float nextCherubSearch;

    internal void PreloadTextures()
    {
        foreach (string name in TextureNames)
            textures[name] = LoadTexture(name);

        for (int frame = 0; frame < RootFrameCount; frame++)
            growingRoots[frame] = LoadTexture("platformRoots_growingLoop_" + frame);
    }

    internal void DrawFrame(Action<Rect, Texture, Color> draw, Action<Rect, Texture, Color, Rect> drawUv,
        Action<LayoutItem, Rect, int, Action> asset, bool showFields)
    {
        if (Event.current.type != EventType.Repaint)
            return;

        var panel = new Rect(55f, 8f, 510f, 510f);
        asset(LayoutItem.Background, panel, 2, () => DrawBackground(draw, drawUv, panel, showFields));
        asset(LayoutItem.TopBorder, TopBorder, 3, () => DrawTexture(draw, "BordaSuperior", TopBorder));
        var bottom = new Rect(55f, 516f, 510f, 14f);
        asset(LayoutItem.BottomBorder, bottom, 4, () => DrawTexture(draw, "BordaInferior0", bottom));
        asset(LayoutItem.LeftBorder, LeftBorder, 4, () => DrawTexture(draw, "BordaEsquerda0", new Rect(48f, 8f, 8f, 510f)));
        asset(LayoutItem.RightBorder, RightBorder, 4, () => DrawTexture(draw, "BordaDireita0", new Rect(564f, 8f, 8f, 510f)));
        var emblem = new Rect(210f, 486f, 200f, 62f);
        asset(LayoutItem.Emblem, emblem, 4, () => DrawEmblem(drawUv, emblem));
    }

    private void DrawBackground(Action<Rect, Texture, Color> draw, Action<Rect, Texture, Color, Rect> drawUv,
        Rect panel, bool showFields)
    {
        textures.TryGetValue("AnimatedBackdrop", out Texture2D background);
        const int columns = 3;
        const int rows = 4;
        const int frameCount = 11;
        int frame = Mathf.FloorToInt(Time.unscaledTime * 9f) % frameCount;
        var frameUv = new Rect(frame % columns / (float)columns, (rows - 1 - frame / columns) / (float)rows,
            1f / columns, 1f / rows);
        if (showFields)
        {
            Rect name = FieldCut(LayoutItem.Name, NameFrame, panel);
            Rect password = FieldCut(LayoutItem.Password, PasswordFrame, panel);
            int sectionCount = Outside(panel, name, firstCut, 0);
            int pieceCount = 0;
            for (int i = 0; i < sectionCount; i++)
                pieceCount = Outside(firstCut[i], password, backdropPieces, pieceCount);
            for (int i = 0; i < pieceCount; i++)
                DrawBackdrop(draw, drawUv, panel, backdropPieces[i], background, frameUv);
        }
        else
        {
            DrawBackdrop(draw, drawUv, panel, panel, background, frameUv);
        }

    }

    private Rect FieldCut(LayoutItem item, Rect frame, Rect panel)
    {
        if (Layout.Depth(item, 4) < Layout.Depth(LayoutItem.Background, 2) ||
            Layout.Effects(item).Angle != 0f || Layout.Effects(LayoutItem.Background).Angle != 0f ||
            Layout.Effects(item).Opacity < 1f)
            return default;
        Matrix4x4 matrix = Layout.AssetMatrix(LayoutItem.Background, panel.center).inverse *
            Layout.AssetMatrix(item, FieldGroup(frame).center);
        Rect rect = FieldInput(frame);
        Vector2 min = matrix.MultiplyPoint3x4(rect.min);
        Vector2 max = matrix.MultiplyPoint3x4(rect.max);
        return Rect.MinMaxRect(min.x, min.y, max.x, max.y);
    }

    private void DrawEmblem(Action<Rect, Texture, Color, Rect> drawUv, Rect rect)
    {
        if (!textures.TryGetValue("BordaInferior2Animated", out Texture2D atlas) || atlas == null)
            return;

        const int columns = 4;
        const int rows = 3;
        const float frameTime = 0.09f;
        int frame = Mathf.FloorToInt((Time.unscaledTime % (frameTime * columns * rows)) / frameTime);
        var uv = new Rect(frame % columns / (float)columns, (rows - 1 - frame / columns) / (float)rows,
            1f / columns, 1f / rows);
        drawUv(rect, atlas, Color.white, uv);
    }

    private static int Outside(Rect section, Rect cut, Rect[] output, int count)
    {
        float x0 = Mathf.Max(section.xMin, cut.xMin);
        float x1 = Mathf.Min(section.xMax, cut.xMax);
        float y0 = Mathf.Max(section.yMin, cut.yMin);
        float y1 = Mathf.Min(section.yMax, cut.yMax);
        if (x0 >= x1 || y0 >= y1)
        {
            output[count++] = section;
            return count;
        }
        if (section.xMin < x0)
            output[count++] = Rect.MinMaxRect(section.xMin, section.yMin, x0, section.yMax);
        if (x1 < section.xMax)
            output[count++] = Rect.MinMaxRect(x1, section.yMin, section.xMax, section.yMax);
        if (section.yMin < y0)
            output[count++] = Rect.MinMaxRect(x0, section.yMin, x1, y0);
        if (y1 < section.yMax)
            output[count++] = Rect.MinMaxRect(x0, y1, x1, section.yMax);
        return count;
    }

    internal static bool RootIsVisible(float panelTop, Vector2 anchor) =>
        panelTop + anchor.y >= BaseFirstVisibleHeight;

    internal void DrawRoots(Action<Rect, Texture, Color> draw, Action<Rect, Texture, Rect> drawRoot,
        Action<LayoutItem, Rect, int, Action> asset, MultiplayerMenuRoots settings, MultiplayerMenuRoots.RootLayer layer,
        float panelTop, float openPanelTop, int depth)
    {
        var size = new Vector2(38f, 24f);
        if (settings.LeftLayer == layer)
            asset(LayoutItem.LeftRoot, new Rect(settings.Left - size * 0.5f, size), depth,
                () => DrawRoot(draw, drawRoot, settings.Left, panelTop, openPanelTop, settings.Scale, false));
        if (settings.RightLayer == layer)
            asset(LayoutItem.RightRoot, new Rect(settings.Right - size * 0.5f, size), depth,
                () => DrawRoot(draw, drawRoot, settings.Right, panelTop, openPanelTop, settings.Scale, true));
    }

    private void DrawRoot(Action<Rect, Texture, Color> draw, Action<Rect, Texture, Rect> drawRoot,
        Vector2 anchor, float panelTop, float openPanelTop, float thicknessScale, bool right)
    {
        float ceilingGap = panelTop + anchor.y;
        if (RootIsVisible(panelTop, anchor))
        {
            float progress = Mathf.InverseLerp(BaseFirstVisibleHeight, openPanelTop + anchor.y, ceilingGap);
            int frame = Mathf.RoundToInt(progress * (RootFrameCount - 1));
            Texture2D root = growingRoots[frame];
            if (root != null)
            {
                float length = Mathf.Min(ceilingGap, Mathf.Lerp(root.width * 0.72f, ceilingGap, progress));
                float thickness = root.height * thicknessScale;
                // Rotate the horizontal sprite up from its base, keeping its tip inside the screen.
                var rect = new Rect(anchor.x - length * 0.5f, anchor.y - (length + thickness) * 0.5f, length, thickness);
                drawRoot(rect, root, right ? new Rect(0f, 1f, 1f, -1f) : new Rect(0f, 0f, 1f, 1f));
            }
        }

        const float baseWidth = 54f * BaseScale;
        const float baseHeight = 32f * BaseScale;
        DrawTexture(draw, right ? "platformRoots_core_1" : "platformRoots_core_0",
            new Rect(anchor.x - baseWidth * 0.5f, anchor.y - baseHeight * 0.5f, baseWidth, baseHeight));
    }

    internal void DrawSides(Action<Rect, Texture, Color> draw, Action<LayoutItem, Rect, int, Action> asset)
    {
        asset(LayoutItem.LeftBorder, LeftBorder, 6, () => DrawTexture(draw, "BordaEsquerda1", LeftBorder));
        asset(LayoutItem.RightBorder, RightBorder, 6, () => DrawTexture(draw, "BordaDireita1", RightBorder));
    }

    private void DrawBackdrop(Action<Rect, Texture, Color> draw, Action<Rect, Texture, Color, Rect> drawUv,
        Rect panel, Rect section, Texture2D background, Rect frameUv)
    {
        if (background == null)
        {
            draw(section, Texture2D.whiteTexture, new Color32(22, 22, 27, 255));
            return;
        }

        // Fill the square panel without distorting the 158 x 113 background frame.
        float crop = 113f / 158f;
        float x = (section.xMin - panel.xMin) / panel.width;
        float y = (panel.yMax - section.yMax) / panel.height;
        var uv = new Rect(frameUv.x + frameUv.width * ((1f - crop) * 0.5f + x * crop),
            frameUv.y + frameUv.height * y, frameUv.width * section.width / panel.width * crop,
            frameUv.height * section.height / panel.height);
        drawUv(section, background, new Color32(224, 220, 226, 255), uv);
    }

    internal void DrawBird(Vector2 position, bool flying, bool faceRight, float elapsed,
        Action<Rect, Texture, Color, Rect> draw)
    {
        if (!textures.TryGetValue("bird_spritesheet", out Texture2D atlas) || atlas == null)
            return;

        int frame = flying ? Mathf.FloorToInt(elapsed * 14f) % 4 : Mathf.FloorToInt(elapsed * 9f) % 21;
        int sourceX = (flying ? frame : frame % 10) * 12;
        int sourceY = flying ? 30 : frame / 10 * 8;
        int sourceHeight = flying ? 12 : 8;
        float width = 12f / atlas.width;
        var uv = new Rect((sourceX + (faceRight ? 12 : 0)) / (float)atlas.width,
            1f - (sourceY + sourceHeight) / (float)atlas.height, faceRight ? -width : width,
            sourceHeight / (float)atlas.height);
        var rect = new Rect(position.x - 18f, position.y - sourceHeight * 3f, 36f, sourceHeight * 3f);
        draw(rect, atlas, Color.white, uv);
    }

    internal void DrawGameTitle(Action<Rect, Texture, Color> draw, Action<LayoutItem, Rect, int, Action> asset)
    {
        if (Event.current.type != EventType.Repaint)
            return;

        var logo = new Rect(156f, 22f, 308f, 115.5f);
        asset(LayoutItem.GameLogo, logo, 4, () =>
        {
            var shadow = logo;
            shadow.position += new Vector2(ShadowOffset, ShadowOffset);
            DrawTexture(draw, "PressAnybutton", shadow, ShadowColor);
            DrawTexture(draw, "PressAnybutton", logo);
        });
    }

    internal static Rect FieldInput(Rect frame) =>
        new Rect(frame.x + 4f, frame.y + 4f, frame.width - 8f, frame.height - 8f);

    internal static Rect FieldGroup(Rect frame) =>
        new Rect(frame.x - 120f, frame.y, frame.width + 120f, frame.height);

    internal void DrawField(Action<Rect, Texture, Color> draw, Rect rect)
    {
        if (Event.current.type == EventType.Repaint)
            DrawTexture(draw, "CaixaCaracteres", rect);
    }

    internal void DrawCloseIcon(Action<Rect, Texture, Color, float> draw, Rect hitArea, bool highlighted)
    {
        if (Event.current.type != EventType.Repaint)
            return;

        float size = hitArea.width * 26f / 42f;
        var dimensions = new Vector2(size, size);
        var icon = new Rect(hitArea.center - dimensions * 0.5f, dimensions);
        Texture2D texture = GetTexture("CloseMenu");
        if (texture != null)
            draw(icon, texture, highlighted ? new Color32(255, 224, 145, 255) : Color.white, 45f);
    }

    internal Sprite GetCherubFrame(float flyingTime)
    {
        Sprite[] cherubFrames = PreviewFamiliar ? familiarFrames : alliedFrames;
        if (lastPreviewFamiliar != PreviewFamiliar)
        {
            lastPreviewFamiliar = PreviewFamiliar;
            nextCherubSearch = 0f;
        }
        if (cherubFrames[0] == null && nextCherubSearch <= Time.realtimeSinceStartup)
        {
            nextCherubSearch = Time.realtimeSinceStartup + 2f;
            string prefix = PreviewFamiliar ? "cherubFamiliar_" : "alliedCherub_";
            foreach (var sprite in Resources.FindObjectsOfTypeAll<Sprite>())
            {
                if (sprite.name.StartsWith(prefix, StringComparison.Ordinal) &&
                    int.TryParse(sprite.name.Substring(prefix.Length), out int index) &&
                    index >= 0 && index < cherubFrames.Length)
                {
                    cherubFrames[index] = sprite;
                }
            }
        }

        int frame = Mathf.FloorToInt(Mathf.Max(0f, flyingTime) * 16f) % cherubFrames.Length;
        return cherubFrames[frame] ?? cherubFrames[0];
    }

    private void DrawTexture(Action<Rect, Texture, Color> draw, string name, Rect rect, Color? tint = null)
    {
        Texture2D texture = GetTexture(name);
        if (texture != null)
            draw(rect, texture, tint ?? Color.white);
    }

    private Texture2D GetTexture(string name)
    {
        if (!textures.TryGetValue(name, out Texture2D texture))
        {
            texture = LoadTexture(name);
            textures.Add(name, texture);
        }

        return texture;
    }

    private static Texture2D LoadTexture(string name)
    {
        using var resource = typeof(MultiplayerMenuArt).Assembly.GetManifestResourceStream("MultiplayerMenu." + name + ".png");
        if (resource == null)
        {
            ModLog.Warn("[CoopMenu] Missing menu sprite: " + name);
            return null;
        }

        var data = new byte[(int)resource.Length];
        int offset = 0;
        while (offset < data.Length)
        {
            int read = resource.Read(data, offset, data.Length - offset);
            if (read == 0)
                return null;
            offset += read;
        }

        var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        bool brightenField = name == "CaixaCaracteres";
        if (!ImageConversion.LoadImage(texture, data, !brightenField))
        {
            UnityEngine.Object.Destroy(texture);
            return null;
        }
        if (brightenField)
        {
            var pixels = texture.GetPixels32();
            for (int i = 0; i < pixels.Length; i++)
            {
                Color32 pixel = pixels[i];
                if (pixel.a == 0)
                    continue;
                pixels[i] = new Color32(
                    (byte)Mathf.Min(255, Mathf.RoundToInt(pixel.r * 1.37f + 17f)),
                    (byte)Mathf.Min(255, Mathf.RoundToInt(pixel.g * 1.37f + 14f)),
                    (byte)Mathf.Min(255, Mathf.RoundToInt(pixel.b * 1.37f + 10f)), pixel.a);
            }
            texture.SetPixels32(pixels);
            texture.Apply(false, true);
        }
        texture.filterMode = FilterMode.Point;
        texture.wrapMode = TextureWrapMode.Clamp;
        return texture;
    }

    internal void ReleaseTextures()
    {
        foreach (var texture in textures.Values)
            if (texture != null)
                UnityEngine.Object.Destroy(texture);
        textures.Clear();
        for (int frame = 0; frame < RootFrameCount; frame++)
            if (growingRoots[frame] != null)
                UnityEngine.Object.Destroy(growingRoots[frame]);
    }
}
