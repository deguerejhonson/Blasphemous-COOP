using Blasphemous.Multiplayer.Common;
using System.IO;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players;

internal static class PenitentHudIcon
{
    // Matches the palette order in PlayerNameColors.
    private static readonly string[] ImageNames =
    {
        "yellow", "red", "green", "purple", "pink", "black", "white",
    };

    private static readonly Texture2D[] textures = new Texture2D[ImageNames.Length];
    private static readonly Texture2D[] mapTextures = new Texture2D[ImageNames.Length];
    private static Texture2D supremeAtlas;
    private static bool supremeAtlasLoaded;
    private static Texture2D mapSupremeAtlas;
    private static bool mapSupremeAtlasLoaded;

    internal static void Draw(Rect rect, byte color)
    {
        if (color == Protocol.SupremeColorIndex && TryGetSupremeFrame(out var atlas, out var uv))
        {
            float height = Mathf.Min(rect.height, rect.width * 217f / 198f);
            float width = height * 198f / 217f;
            var fit = new Rect(rect.center.x - width * 0.5f, rect.center.y - height * 0.5f, width, height);
            GUI.DrawTextureWithTexCoords(fit, atlas, uv, true);
            return;
        }

        var texture = GetTexture(GetColorIndex(color));
        if (texture == null)
            return;

        Color previous = GUI.color;
        if (color == Protocol.SupremeColorIndex)
            GUI.color = previous * PlayerNameColors.Get(color);
        GUI.DrawTexture(rect, texture, ScaleMode.ScaleToFit, true);
        GUI.color = previous;
    }

    internal static Texture2D GetPortrait(byte color) => GetTexture(GetColorIndex(color));

    internal static Texture2D GetMapPortrait(byte color)
    {
        int index = GetColorIndex(color);
        if (mapTextures[index] == null)
            mapTextures[index] = Load(ImageNames[index], mapSampling: true);
        return mapTextures[index];
    }

    internal static bool TryGetSupremeFrame(out Texture2D atlas, out Rect uv)
    {
        if (!supremeAtlasLoaded)
        {
            supremeAtlasLoaded = true;
            supremeAtlas = Load("supreme-wipe");
        }

        const int columns = 10;
        const int rows = 9;
        int frame = Mathf.FloorToInt(SupremeRgbEffect.Phase * (columns * rows));
        atlas = supremeAtlas;
        return GetSupremeUv(atlas, frame, columns, rows, out uv);
    }

    internal static bool TryGetMapSupremeFrame(out Texture2D atlas, out Rect uv)
    {
        if (!mapSupremeAtlasLoaded)
        {
            mapSupremeAtlasLoaded = true;
            mapSupremeAtlas = Load("supreme-wipe", mapSampling: true);
        }

        const int columns = 10;
        const int rows = 9;
        int frame = Mathf.FloorToInt(SupremeRgbEffect.Phase * (columns * rows));
        atlas = mapSupremeAtlas;
        return GetSupremeUv(atlas, frame, columns, rows, out uv);
    }

    private static bool GetSupremeUv(Texture2D atlas, int frame, int columns, int rows, out Rect uv)
    {
        uv = new Rect(frame % columns / (float)columns, (rows - 1 - frame / columns) / (float)rows,
            1f / columns, 1f / rows);
        return atlas != null;
    }

    private static int GetColorIndex(byte color) => color == Protocol.SupremeColorIndex
        ? ImageNames.Length - 1 : color < ImageNames.Length ? color : 0;

    private static Texture2D GetTexture(int index)
    {
        if (textures[index] == null)
            textures[index] = Load(ImageNames[index]);
        return textures[index];
    }

    private static Texture2D Load(string imageName, bool mapSampling = false)
    {
        var assembly = typeof(PenitentHudIcon).Assembly;
        using (Stream resource = assembly.GetManifestResourceStream("PlayerIndicators." + imageName + ".png"))
        {
            if (resource == null)
                return null;

            using (var bytes = new MemoryStream())
            {
                var buffer = new byte[4096];
                int count;
                while ((count = resource.Read(buffer, 0, buffer.Length)) > 0)
                    bytes.Write(buffer, 0, count);
                var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (!texture.LoadImage(bytes.ToArray(), !mapSampling))
                {
                    Object.Destroy(texture);
                    return null;
                }
                texture.filterMode = mapSampling ? FilterMode.Bilinear : FilterMode.Point;
                texture.wrapMode = TextureWrapMode.Clamp;
                if (mapSampling)
                    texture.Apply(updateMipmaps: false, makeNoLongerReadable: true);
                return texture;
            }
        }
    }

    internal static void Dispose()
    {
        if (supremeAtlas != null)
            Object.Destroy(supremeAtlas);
        supremeAtlas = null;
        supremeAtlasLoaded = false;
        if (mapSupremeAtlas != null)
            Object.Destroy(mapSupremeAtlas);
        mapSupremeAtlas = null;
        mapSupremeAtlasLoaded = false;
        for (int i = 0; i < textures.Length; i++)
        {
            if (textures[i] != null)
                Object.Destroy(textures[i]);
            textures[i] = null;
            if (mapTextures[i] != null)
                Object.Destroy(mapTextures[i]);
            mapTextures[i] = null;
        }
    }
}

