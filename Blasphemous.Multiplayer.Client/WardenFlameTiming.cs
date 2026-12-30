#if COOP_DEBUG_TOOLS
using System;
using System.Collections.Generic;
using System.Diagnostics;
using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.ElderBrother;
using Gameplay.GameControllers.Bosses.Quirce.Attack;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

// SummonAreasCoroutine advances along the ground, reusing one attack object
// per segment. There need not be any network projectile for this effect.
[HarmonyPatch(typeof(BossAreaSummonAttack), "InstantiateArea")]
internal static class WardenFlameTiming
{
    private struct Frames
    {
        private int _count;
        private float _seconds, _worst;

        internal void Add(float dt)
        {
            _count++;
            _seconds += dt;
            _worst = Mathf.Max(_worst, dt);
        }

        internal string Summary() => _count == 0 ? "n/a" :
            $"{_count}/{1000f * _seconds / _count:F2}/{1000f * _worst:F2}";
    }

    private static readonly List<BossSpawnedAreaAttack> Areas = new();
    private static Frames _visible, _hidden;
    private static int _segments, _peakVisible, _reused, _missing;
    private static long _spawnTicks, _worstSpawn;
    private static int _lookups, _matches;

    internal static void OwnerLookup(bool known)
    {
        _lookups++;
        if (known) _matches++;
    }

    private static void Prefix(BossAreaSummonAttack __instance, out long __state)
    {
        __state = 0;
        if (EnemySync.IsRoomSyncActive && Core.LevelManager?.currentLevel?.LevelName == Protocol.WardenScene &&
            __instance.EntityOwner is ElderBrother boss && boss != null && boss.Behaviour != null &&
            boss.Behaviour.areaAttack == __instance)
            __state = Stopwatch.GetTimestamp();
    }

    private static void Postfix(GameObject __result, long __state)
    {
        if (__state == 0) return;
        long elapsed = Stopwatch.GetTimestamp() - __state;
        _spawnTicks += elapsed;
        _worstSpawn = Math.Max(_worstSpawn, elapsed);
        _segments++;
        var area = __result != null ? __result.GetComponent<BossSpawnedAreaAttack>() : null;
        if (area == null || area.SpriteRenderer == null) { _missing++; return; }
        if (Areas.Contains(area)) _reused++;
        else Areas.Add(area);
    }

    internal static void Sample(float dt)
    {
        // LateUpdate runs before this frame's render. isVisible describes
        // camera visibility, not the cost of the GPU or individual pixels.
        int visible = 0;
        for (int i = Areas.Count - 1; i >= 0; --i)
        {
            var area = Areas[i];
            if (area == null || !(area.WeaponOwner is ElderBrother))
            {
                Areas.RemoveAt(i);
                continue;
            }
            var sprite = area.SpriteRenderer;
            if (sprite != null && sprite.isVisible && sprite.enabled && sprite.gameObject.activeInHierarchy &&
                sprite.sprite != null && sprite.color.a > 0f)
                visible++;
        }
        _peakVisible = Math.Max(_peakVisible, visible);
        if (visible > 0) _visible.Add(dt);
        else _hidden.Add(dt);
    }

    internal static void Report()
    {
        if (_segments > 0 || _peakVisible > 0)
        {
            double ms = 1000d / Stopwatch.Frequency;
            ModLog.Info($"[CoopFlameTiming] segments={_segments} reused={_reused} missing={_missing} " +
                $"peakVisible={_peakVisible} spawnTotalMs={_spawnTicks * ms:F2} worstSpawnMs={_worstSpawn * ms:F2} " +
                $"owners={_matches}/{_lookups} visible={_visible.Summary()} hidden={_hidden.Summary()}");
        }
        // A flame can straddle two reporting intervals.
        ResetWindow();
    }

    private static void ResetWindow()
    {
        _segments = _peakVisible = _reused = _missing = 0;
        _spawnTicks = _worstSpawn = 0;
        _matches = _lookups = 0;
        _visible = _hidden = default;
    }

    internal static void Clear()
    {
        Areas.Clear();
        ResetWindow();
    }
}
#endif
