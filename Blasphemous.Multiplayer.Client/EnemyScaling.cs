using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.BossSync;
using Framework.FrameworkCore.Attributes;
using Framework.Managers;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Entities.Weapon;
using Gameplay.GameControllers.Penitent.Damage;
using HarmonyLib;
using System.Collections.Generic;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

[HarmonyPatch]
internal static class EnemyScaling
{
    // Track the native attribute itself. Some enemies replace Life after Awake
    // when the level imports its balance table, and boss parts can share stats.
    private sealed class Original
    {
        internal float Base, Cap;
        internal int Extras;
    }

    private static readonly Dictionary<Life, Original> Originals = new();
    private static readonly HashSet<EntityStats> EnemyStats = new();
    private static int _extras;
    private static float HealthFactor(int extras) => 1f + 0.75f * extras;
    private static float DamageFactor => 1f + 0.15f * _extras;

    internal static void Refresh(int extras)
    {
        if (extras == _extras)
            return;
        _extras = extras;
        // One pass on membership changes only, including already wounded bosses.
        foreach (var entity in Entity.LivingEntities)
            if (entity is Enemy enemy && enemy != null)
                Apply(enemy);
        if (_extras == 0)
        {
            Originals.Clear();
            EnemyStats.Clear();
        }
#if COOP_DEBUG_TOOLS
        ModLog.Info($"[CoopScale] players={extras + 1} life={HealthFactor(extras):F2} damage={DamageFactor:F2}");
#endif
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Entity), "Awake")]
    private static void Created(Entity __instance)
    {
        if (_extras > 0 && __instance is Enemy enemy)
            Apply(enemy);
    }

    // Native balance importers and phase transitions may replace Life entirely.
    // Only attributes owned by enemies already registered here are eligible.
    [HarmonyPostfix, HarmonyPatch(typeof(EntityStats), "set_Life")]
    private static void Imported(EntityStats __instance, Life __0)
    {
        if (_extras > 0 && EnemyStats.Contains(__instance))
            ApplyLife(__0);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Entity), "OnDestroy")]
    private static void Destroyed(Entity __instance)
    {
        if (__instance is Enemy enemy && EnemyStats.Remove(enemy.Stats) && enemy.Stats.Life != null)
            Originals.Remove(enemy.Stats.Life);
    }

    private static void Apply(Enemy enemy)
    {
        if (enemy.Stats == null)
            return;
        if (_extras > 0)
            EnemyStats.Add(enemy.Stats);
        ApplyLife(enemy.Stats.Life);
    }

    private static void ApplyLife(Life life)
    {
        if (life == null)
            return;
        if (!Originals.TryGetValue(life, out var original))
        {
            if (_extras == 0 || !(life.Base > 0f) || !(life.MaxValue > 0f))
                return;
            Originals.Add(life, original = new Original { Base = life.Base, Cap = life.MaxValue });
        }
        if (original.Extras == _extras)
            return;

        float current = life.Current;
        float max = life.CurrentMax;
        float factor = HealthFactor(_extras);
        original.Extras = _extras;
        // MaxValue also writes Base. Set the actual base afterwards, retaining
        // native bonuses and MaxFactor. Boss health bars use Current / Final.
        life.MaxValue = Mathf.Min(float.MaxValue, original.Cap * factor);
        life.ConsoleSet(original.Base * factor);
        if (current > 0f && max > 0f)
            life.Current = Mathf.Clamp01(current / max) * life.CurrentMax;
    }

    // Room snapshots may outlive the party size that produced them. Store
    // unscaled HP, including the guest's personal backup, and expand only on read.
    internal static float Capture(Enemy enemy)
    {
        float current = Mathf.Max(0f, enemy.CurrentLife);
        return _extras > 0 && Originals.TryGetValue(enemy.Stats.Life, out var original)
            ? current / HealthFactor(original.Extras) : current;
    }

    internal static void SetLife(Enemy enemy, float nativeLife)
    {
        if (_extras > 0)
            Apply(enemy);
        enemy.CurrentLife = _extras > 0 && Originals.TryGetValue(enemy.Stats.Life, out var original)
            ? nativeLife * HealthFactor(original.Extras) : nativeLife;
    }

    // Scale only at the recipient. Local and relayed attacks converge here,
    // after parry checks and before native reductions, rounding and health stocks.
    [HarmonyPrefix, HarmonyPatch(typeof(PenitentDamageArea), nameof(PenitentDamageArea.TakeDamage))]
    private static void Incoming(PenitentDamageArea __instance, ref Hit __0)
    {
        if (_extras == 0 || __instance != Core.Logic?.Penitent?.DamageArea ||
            !(__0.DamageAmount > 0f) || __0.AttackingEntity == null)
            return;
        var source = __0.AttackingEntity;
        var owner = BossSyncManager.ResolveAttackOwner(source) ?? UniversalProjectileSync.CurrentOwner ??
            UniversalProjectileSync.GetHitOwner(source) ?? source.GetComponentInParent<Weapon>()?.WeaponOwner;
        if (owner is Enemy || (owner == null && EnemyNativeEffects.FindOwner(source.transform) != null))
            __0.DamageAmount *= DamageFactor;
    }
}
