
using Blasphemous.Multiplayer.Client.Players;
using Gameplay.GameControllers.Entities;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

internal static class EnemyDeathVisuals
{
    private const float Duration = 5f;

    private sealed class Playback
    {
        internal float Deadline;
        internal Animator Animator;
        internal bool AnimatorWasEnabled;
        internal SpriteRenderer Renderer;
        internal Sprite OriginalSprite;
        internal bool RendererWasEnabled;
    }

    private static readonly Dictionary<string, Enemy> DyingEnemies = new();
    private static readonly Dictionary<string, float> DeathDeadlines = new();
    private static readonly Dictionary<Enemy, Playback> ReplicaDeaths = new();
    private static readonly Dictionary<string, Sprite> Sprites = new();
    private static readonly List<string> Finished = new();
    private static float _nextSpriteScan;

    internal static void TrackDeath(string key, Enemy enemy)
    {
        DyingEnemies[key] = enemy;
        DeathDeadlines[key] = Time.unscaledTime + Duration;
    }

    internal static bool IsPresenting(Enemy enemy) => ReplicaDeaths.ContainsKey(enemy);

    internal static void TrackReplica(Enemy enemy)
    {
        if (!ReplicaDeaths.ContainsKey(enemy))
            ReplicaDeaths.Add(enemy, new Playback { Deadline = Time.unscaledTime + Duration + 0.5f });
    }

    internal static void SendFrames()
    {
        if (DyingEnemies.Count == 0)
            return;
        foreach (var entry in DyingEnemies)
        {
            var enemy = entry.Value;
            if (enemy == null || !enemy.gameObject.activeInHierarchy || !enemy.Dead ||
                Time.unscaledTime >= DeathDeadlines[entry.Key])
            {
                EnemySync.SendRoomEvent("death-end/" + entry.Key);
                Finished.Add(entry.Key);
                continue;
            }

            var renderer = enemy.SpriteRenderer;
            if (renderer == null || !renderer.enabled || renderer.sprite == null)
                continue;

            Vector3 point = enemy.transform.position;
            string sprite = EncodeSprite(renderer.sprite);
            string sample = string.Format(CultureInfo.InvariantCulture, "{0:R}/{1:R}/{2:R}/{3:R}/{4}/{5}/{6}",
                point.x, point.y, point.z, enemy.transform.eulerAngles.z, renderer.flipX ? 1 : 0, renderer.flipY ? 1 : 0, sprite);
            EnemySync.SendRoomEvent("death-frame/" + entry.Key + "/" + sample);
        }

        foreach (string key in Finished)
        {
            DyingEnemies.Remove(key);
            DeathDeadlines.Remove(key);
        }
        Finished.Clear();
    }

    internal static void ApplyFrame(Enemy enemy, string[] parts)
    {
        if (enemy == null || !ReplicaDeaths.TryGetValue(enemy, out var playback) ||
            !InteractableSoundSync.TryNumber(parts[3], out float x) ||
            !InteractableSoundSync.TryNumber(parts[4], out float y) ||
            !InteractableSoundSync.TryNumber(parts[5], out float z) ||
            !InteractableSoundSync.TryNumber(parts[6], out float angle))
            return;

        var sprite = ResolveSprite(parts[9]);
        if (sprite == null || enemy.SpriteRenderer == null)
            return;

        // Present the frames from the room executor without running replica death callbacks.
        if (playback.Renderer == null)
        {
            playback.Renderer = enemy.SpriteRenderer;
            playback.OriginalSprite = playback.Renderer.sprite;
            playback.RendererWasEnabled = playback.Renderer.enabled;
            playback.Animator = enemy.Animator;
            playback.AnimatorWasEnabled = playback.Animator != null && playback.Animator.enabled;
            if (playback.AnimatorWasEnabled)
                playback.Animator.enabled = false;
        }
        playback.Renderer.sprite = sprite;
        playback.Renderer.enabled = true;
        playback.Renderer.flipX = parts[7] == "1";
        playback.Renderer.flipY = parts[8] == "1";
        enemy.transform.position = new Vector3(x, y, z);
        enemy.transform.rotation = Quaternion.Euler(0f, 0f, angle);
    }

    internal static void CompleteExpired(Action<Enemy> finish)
    {
        if (ReplicaDeaths.Count == 0)
            return;
        foreach (var entry in new List<KeyValuePair<Enemy, Playback>>(ReplicaDeaths))
            if (entry.Key == null || Time.unscaledTime >= entry.Value.Deadline)
                finish(entry.Key);
    }

    internal static void EndReplica(Enemy enemy)
    {
        if (ReplicaDeaths.TryGetValue(enemy, out var playback))
        {
            Restore(playback);
            ReplicaDeaths.Remove(enemy);
        }
    }

    private static void Restore(Playback playback)
    {
        if (playback.Renderer != null)
        {
            playback.Renderer.sprite = playback.OriginalSprite;
            playback.Renderer.enabled = playback.RendererWasEnabled;
        }
        if (playback.Animator != null && playback.AnimatorWasEnabled)
            playback.Animator.enabled = true;
    }

    internal static void ClearReplicas()
    {
        foreach (var playback in ReplicaDeaths.Values)
            Restore(playback);
        ReplicaDeaths.Clear();
        Sprites.Clear();
        _nextSpriteScan = 0f;
    }

    internal static string EncodeSprite(Sprite sprite) => sprite == null ? string.Empty :
        Convert.ToBase64String(Encoding.UTF8.GetBytes(sprite.name)).Replace('/', '_');

    internal static Sprite ResolveSprite(string encoded)
    {
        if (string.IsNullOrEmpty(encoded))
            return null;
        string name;
        try { name = Encoding.UTF8.GetString(Convert.FromBase64String(encoded.Replace('_', '/'))); }
        catch (FormatException) { return null; }
        if (Sprites.TryGetValue(name, out var sprite) && sprite != null)
            return sprite;
        if (Time.unscaledTime < _nextSpriteScan)
            return null;
        _nextSpriteScan = Time.unscaledTime + 0.5f;
        foreach (var loaded in Resources.FindObjectsOfTypeAll<Sprite>())
            if (loaded != null && (!Sprites.TryGetValue(loaded.name, out var cached) || cached == null))
                Sprites[loaded.name] = loaded;
        return Sprites.TryGetValue(name, out sprite) ? sprite : null;
    }

    internal static void ClearDeaths()
    {
        DyingEnemies.Clear();
        DeathDeadlines.Clear();
    }
}
