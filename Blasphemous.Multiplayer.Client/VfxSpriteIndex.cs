using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

// The three receivers used identical first-live-sprite selection. Share the
// expensive scan, keeping the existing miss intervals separate by receiver.
internal static class VfxSpriteIndex
{
    private static readonly Dictionary<string, Sprite> Loaded = new();
    private static readonly Dictionary<string, Sprite> Encoded = new();
    private static readonly Dictionary<string, float> ProjectileRetry = new();
    private static int _lastScanFrame = -1;

    internal static void Clear()
    {
        Loaded.Clear();
        Encoded.Clear();
        ProjectileRetry.Clear();
        _lastScanFrame = -1;
    }

    internal static Sprite Projectile(string name)
    {
        if (Loaded.TryGetValue(name, out var sprite) && sprite != null) return sprite;
        if (ProjectileRetry.TryGetValue(name, out float retry) && Time.unscaledTime < retry) return null;
        sprite = Scan(name);
        if (sprite == null) ProjectileRetry[name] = Time.unscaledTime + 0.75f;
        return sprite;
    }

    internal static Sprite ResolveEncoded(string encoded, ref float nextScan, float interval)
    {
        if (string.IsNullOrEmpty(encoded)) return null;
        if (Encoded.TryGetValue(encoded, out var sprite) && sprite != null) return sprite;
        string name;
        try { name = Encoding.UTF8.GetString(Convert.FromBase64String(encoded.Replace('_', '/'))); }
        catch (FormatException) { return null; }
        if (!Loaded.TryGetValue(name, out sprite) || sprite == null)
        {
            if (Time.unscaledTime < nextScan) return null;
            nextScan = Time.unscaledTime + interval;
            sprite = Scan(name);
        }
        if (sprite != null && Encoded.Count < 4096) Encoded[encoded] = sprite;
        return sprite;
    }

    private static Sprite Scan(string name)
    {
        if (_lastScanFrame == Time.frameCount) return null;
        _lastScanFrame = Time.frameCount;
#if COOP_DEBUG_TOOLS
        CoopVfxTiming.SpriteScans++;
#endif
        foreach (var item in Resources.FindObjectsOfTypeAll<Sprite>())
        {
            if (item == null) continue;
            string key = item.name;
            if (!Loaded.TryGetValue(key, out var previous) || previous == null)
                Loaded[key] = item;
        }
        return Loaded.TryGetValue(name, out var sprite) && sprite != null ? sprite : null;
    }
}
