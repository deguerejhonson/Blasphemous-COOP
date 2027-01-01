
using Blasphemous.Multiplayer.Client.Players;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Enemies.BellCarrier;
using Gameplay.GameControllers.Enemies.HomingTurret;
using Gameplay.GameControllers.Bosses.PietyMonster.Animation;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

internal static class EnemyDeathVisuals
{
    private const float Duration = 5f;
    private static readonly System.Reflection.MethodInfo DisableTurretBarrier =
        AccessTools.DeclaredMethod(typeof(HomingTurret), "DisableEnemyBarrier");

    private sealed class Playback
    {
        internal float Deadline;
        internal Animator Animator;
        internal bool AnimatorWasEnabled;
        internal SpriteRenderer Renderer;
        internal Sprite OriginalSprite;
        internal bool RendererWasEnabled;
        internal EnemyBarrier DashBarrier;
        internal GameObject TurretBarrier;
        internal BossBodyBarrier CarrierBarrier;
    }

    private static readonly Dictionary<string, Enemy> DyingEnemies = new();
    private static readonly Dictionary<string, float> DeathDeadlines = new();
    private static readonly Dictionary<Enemy, Playback> ReplicaDeaths = new();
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
        if (ReplicaDeaths.ContainsKey(enemy))
            return;
        var playback = new Playback { Deadline = Time.unscaledTime + Duration + 0.5f };
        ReplicaDeaths.Add(enemy, playback);

        // Remote death frames do not raise the native OnDeath callbacks. Release
        // contact now, not at the last frame or the death playback timeout.
        if (enemy is BellCarrier carrier && carrier.BodyBarrier != null &&
            carrier.BodyBarrier.BossBodyBarrierCollider?.enabled == true)
        {
            playback.CarrierBarrier = carrier.BodyBarrier;
            playback.CarrierBarrier.DisableCollider();
        }

        var barrier = enemy.GetComponentInChildren<EnemyBarrier>();
        if (barrier == null || barrier.EntityOwner != enemy)
            return;
        if (enemy is HomingTurret && DisableTurretBarrier != null)
        {
            // Only the turret has a dedicated child. Other barriers share the
            // sprite and damage area, so disable just the dash behaviour there.
            playback.TurretBarrier = barrier.gameObject;
            DisableTurretBarrier.Invoke(enemy, null);
        }
        else if (barrier.enabled)
        {
            playback.DashBarrier = barrier;
            barrier.enabled = false;
        }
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
        if (playback.DashBarrier != null)
            playback.DashBarrier.enabled = true;
        if (playback.TurretBarrier != null)
            playback.TurretBarrier.SetActive(true);
        if (playback.CarrierBarrier != null && playback.CarrierBarrier.BossBodyBarrierCollider != null)
            playback.CarrierBarrier.EnableCollider();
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
        _nextSpriteScan = 0f;
    }

    internal static string EncodeSprite(Sprite sprite) => sprite == null ? string.Empty :
        Convert.ToBase64String(Encoding.UTF8.GetBytes(sprite.name)).Replace('/', '_');

    internal static Sprite ResolveSprite(string encoded) =>
        VfxSpriteIndex.ResolveEncoded(encoded, ref _nextSpriteScan, 0.5f);

    internal static void ClearDeaths()
    {
        DyingEnemies.Clear();
        DeathDeadlines.Clear();
    }
}
