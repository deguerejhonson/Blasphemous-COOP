using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Common;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Blasphemous.Multiplayer.Client.Map;

internal static class GuiltSpritePalette
{
    internal const string WorldPrefix = "guiltSystem_blinkFxs_";
    private const int WorldFrameCount = 33;
    private const float WorldPixelsPerUnit = 32f;
    internal const string IdlePrefix = "guiltySystem_idle";
    private static readonly Vector2 IdlePivot = new(0.619684f, 0.064145f);
    // The idle crop adds 4 px on the left relative to vanish0 and blink0.
    // Their midpoint in the idle sprite's coordinates includes the prefab renderer's 6 px drop.
    private static readonly Vector2 AppearanceIdlePivot = new(0.572518f, -0.034062f);
    private static readonly Vector2[] WorldPivots =
    {
        new(0.566281f, -0.009301f), new(0.574313f, -0.009301f), new(0.574313f, -0.009301f),
        new(0.589516f, -0.009301f), new(0.596718f, -0.009301f), new(0.603671f, 0.000498f),
        new(0.616882f, 0.000498f), new(0.623162f, 0.000498f), new(0.623162f, 0.000498f),
        new(0.629241f, 0.000498f), new(0.635126f, 0.000498f), new(0.635126f, 0.000498f),
        new(0.640827f, -0.009301f), new(0.640827f, -0.009301f), new(0.640827f, -0.009301f),
        new(0.566281f, -0.009301f), new(0.574313f, -0.009301f), new(0.574313f, -0.009301f),
        new(0.574313f, -0.009301f), new(0.589516f, -0.009301f), new(0.589516f, -0.009301f),
        new(0.596718f, -0.009301f), new(0.596718f, -0.009301f), new(0.603671f, 0.000498f),
        new(0.616882f, 0.000498f), new(0.623162f, 0.000498f), new(0.623162f, 0.000498f),
        new(0.629241f, 0.000498f), new(0.635126f, 0.000498f), new(0.635126f, 0.000498f),
        new(0.640827f, -0.009301f), new(0.640827f, -0.009301f), new(0.640827f, -0.009301f),
    };
    internal const string PickupPrefix = "penitent_pickUpGuiltFx_";
    internal const string VanishPrefix = "guiltDropVanish_";
    private const int MapFrameSize = 16;
    private const int MapRgbFrameCount = 56;
    private static readonly string[] Colors = { "yellow", "red", "green", "purple", "pink", "black", "white" };
    private static readonly Dictionary<string, Texture2D> Textures = new();
    private static readonly Dictionary<string, Sprite> Sprites = new();

    internal static Sprite Get(Sprite source, byte color, bool bridgeFromVanish = false)
    {
        if (source == null)
            return source;

        bool isIdle = string.Equals(source.name, IdlePrefix, System.StringComparison.Ordinal);
        string prefix;
        int count;
        if (isIdle)
        {
            prefix = IdlePrefix;
            count = 1;
        }
        else if (source.name.StartsWith(WorldPrefix, System.StringComparison.Ordinal))
        {
            prefix = WorldPrefix;
            count = WorldFrameCount;
        }
        else if (source.name.StartsWith(PickupPrefix, System.StringComparison.Ordinal))
        {
            prefix = PickupPrefix;
            count = 23;
        }
        else if (source.name.StartsWith(VanishPrefix, System.StringComparison.Ordinal))
        {
            prefix = VanishPrefix;
            count = 8;
        }
        else
            return source;

        int frame = 0;
        if (!isIdle && (!int.TryParse(source.name.Substring(prefix.Length), out frame) || frame < 0 || frame >= count))
            return source;

        string name;
        if (color == Protocol.SupremeColorIndex)
            name = isIdle ? IdlePrefix + "_rgb" : prefix + "rgb_" + frame.ToString("D2", CultureInfo.InvariantCulture);
        else if (color < Colors.Length)
            name = Colors[color] + "_" + prefix + (isIdle ? string.Empty : frame.ToString(CultureInfo.InvariantCulture));
        else
            return source;

        bool useAppearancePivot = isIdle && bridgeFromVanish;
        string key = name + ":" + source.GetInstanceID().ToString(CultureInfo.InvariantCulture);
        if (useAppearancePivot)
            key += ":appearance";
        if (!Sprites.TryGetValue(key, out var sprite))
        {
            var texture = LoadTexture(name);
            if (texture == null)
                return source;
            float pixelsPerUnit = source.pixelsPerUnit;
            Vector2 pivot;
            if (prefix == WorldPrefix)
            {
                // Use the normalized pivot measured for this exact blink frame.
                // Negative Y values are intentional and must not be clamped.
                pivot = WorldPivots[frame];
                pixelsPerUnit = WorldPixelsPerUnit;
            }
            else if (isIdle)
            {
                pivot = useAppearancePivot ? AppearanceIdlePivot : IdlePivot;
                pixelsPerUnit = WorldPixelsPerUnit;
            }
            else
                pivot = new Vector2(source.pivot.x / source.rect.width, source.pivot.y / source.rect.height);

            sprite = Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), pivot,
                pixelsPerUnit, 0, SpriteMeshType.FullRect);
            Sprites.Add(key, sprite);
        }
        return sprite;
    }

    internal static Sprite GetEffectFrame(string prefix, int frame, byte color, Sprite template)
    {
        string index = frame.ToString(CultureInfo.InvariantCulture);
        string name;
        if (color == Protocol.SupremeColorIndex)
            name = prefix + "rgb_" + frame.ToString("D2", CultureInfo.InvariantCulture);
        else if (color < Colors.Length)
            name = Colors[color] + "_" + prefix + index;
        else
            return null;

        var texture = LoadTexture(name);
        if (texture == null)
            return null;
        string key = name + ":effect:" + (template != null ? template.GetInstanceID() : 0);
        if (!Sprites.TryGetValue(key, out var sprite))
        {
            float pixelsPerUnit = template != null ? template.pixelsPerUnit : 32f;
            sprite = Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height),
                new Vector2(0.5f, 0f), pixelsPerUnit, 0, SpriteMeshType.FullRect);
            Sprites.Add(key, sprite);
        }
        return sprite;
    }

    internal static Sprite GetMapMarker(byte color, Sprite fallback)
    {
        string key;
        if (color == Protocol.SupremeColorIndex)
        {
            int frame = Mathf.FloorToInt(SupremeRgbEffect.Phase * MapRgbFrameCount);
            key = "map-guilt-fragment_rgb_" + frame.ToString("D2", CultureInfo.InvariantCulture);
        }
        else if (color < Colors.Length)
            key = "map-guilt-fragment_" + Colors[color];
        else
            return fallback;

        var texture = LoadTexture(key);
        if (texture == null || texture.width != MapFrameSize || texture.height != MapFrameSize)
            return fallback;
        if (!Sprites.TryGetValue(key, out var sprite))
        {
            sprite = Sprite.Create(texture, new Rect(0, 0, MapFrameSize, MapFrameSize),
                new Vector2(0.5f, 0.5f), fallback.pixelsPerUnit, 0, SpriteMeshType.FullRect);
            Sprites.Add(key, sprite);
        }
        return sprite;
    }

    private static Texture2D LoadTexture(string name)
    {
        if (Textures.TryGetValue(name, out var texture))
            return texture;
        using var resource = typeof(GuiltSpritePalette).Assembly.GetManifestResourceStream("Guilt." + name + ".png");
        if (resource != null)
        {
            using var bytes = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = resource.Read(buffer, 0, buffer.Length)) > 0)
                bytes.Write(buffer, 0, count);
            texture = new Texture2D(2, 2, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
            };
            if (!texture.LoadImage(bytes.ToArray(), true))
            {
                Object.Destroy(texture);
                texture = null;
            }
        }
        Textures.Add(name, texture);
        return texture;
    }

    internal static void Clear()
    {
        foreach (var sprite in Sprites.Values)
            Object.Destroy(sprite);
        foreach (var texture in Textures.Values)
            if (texture != null)
                Object.Destroy(texture);
        Sprites.Clear();
        Textures.Clear();
    }
}
