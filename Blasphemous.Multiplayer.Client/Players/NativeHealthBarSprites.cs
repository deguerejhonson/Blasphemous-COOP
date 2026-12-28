using Gameplay.GameControllers.Entities;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players;

internal sealed class NativeHealthBarSprites
{
    private static readonly System.Reflection.FieldInfo Root =
        AccessTools.Field(typeof(EnemyHealthBar), "barRoot");
    private static readonly System.Reflection.FieldInfo Fill =
        AccessTools.Field(typeof(EnemyHealthBar), "instantBar");
    private Sprite background;
    private Sprite life;
    private Color backgroundColor;
    private Color lifeColor;
    private float nextSearch;

    internal void Update()
    {
        if ((background != null && life != null) || Time.realtimeSinceStartup < nextSearch)
            return;

        nextSearch = Time.realtimeSinceStartup + 2f;
        foreach (EnemyHealthBar bar in Resources.FindObjectsOfTypeAll<EnemyHealthBar>())
        {
            var back = (Root?.GetValue(bar) as GameObject)?.GetComponent<SpriteRenderer>();
            var front = (Fill?.GetValue(bar) as Transform)?.GetComponent<SpriteRenderer>();
            if (back == null || front == null || back.sprite == null || front.sprite == null)
                continue;

            background = back.sprite;
            life = front.sprite;
            backgroundColor = back.color;
            lifeColor = front.color;
            backgroundColor.a = lifeColor.a = 1f;
            return;
        }
    }

    internal void Draw(Rect bounds, float health)
    {
        if (background == null || life == null)
            return;

        DrawSprite(background, bounds, backgroundColor);
        if (health <= 0f)
            return;

        float left = bounds.width * 0.04f;
        float top = bounds.height * 0.22f;
        DrawSprite(life, new Rect(bounds.x + left, bounds.y + top,
            (bounds.width - left * 2f) * health, bounds.height - top * 2f), lifeColor);
    }

    private static void DrawSprite(Sprite sprite, Rect area, Color tint)
    {
        Rect textureRect;
        try
        {
            textureRect = sprite.textureRect;
        }
        catch (UnityException)
        {
            Vector2 low = Vector2.one;
            Vector2 high = Vector2.zero;
            foreach (Vector2 uv in sprite.uv)
            {
                low = Vector2.Min(low, uv);
                high = Vector2.Max(high, uv);
            }
            var size = new Vector2(sprite.texture.width, sprite.texture.height);
            textureRect = new Rect(Vector2.Scale(low, size), Vector2.Scale(high - low, size));
        }

        var texture = sprite.texture;
        var uvRect = new Rect(textureRect.x / texture.width, textureRect.y / texture.height,
            textureRect.width / texture.width, textureRect.height / texture.height);
        Color previous = GUI.color;
        GUI.color = tint;
        GUI.DrawTextureWithTexCoords(area, texture, uvRect);
        GUI.color = previous;
    }
}

