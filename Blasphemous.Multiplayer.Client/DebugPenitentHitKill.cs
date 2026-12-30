using Framework.Managers;
using Gameplay.GameControllers.Enemies.Framework.Damage;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Penitent;
using Gameplay.GameControllers.Penitent.Damage;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

[HarmonyPatch]
internal static class DebugPenitentHitKill
{
    internal static bool Enabled { get; set; }
    private const float DebugDamage = 100000f;
    internal static bool GodMode { get; set; }

    internal static void UpdateGodMode()
    {
        var penitent = Core.Logic?.Penitent;
        if (!GodMode || penitent == null || penitent.Dead ||
            !Main.Multiplayer.CurrentlyInLevel || Core.LevelManager?.InsideChangeLevel != false)
            return;

        var guilt = Core.GuiltManager;
        if (guilt != null && guilt.GetDropsCount() > 0)
            guilt.ResetGuilt(true);
        var life = penitent.Stats.Life;
        if (life.Current < life.CurrentMax)
            life.SetToCurrentMax();
        var fervour = penitent.Stats.Fervour;
        if (fervour.Current < fervour.CurrentMax)
            fervour.SetToCurrentMax();
    }

    [HarmonyPrefix]
    [HarmonyPriority(Priority.First)]
    [HarmonyPatch(typeof(PenitentDamageArea), nameof(PenitentDamageArea.TakeDamage))]
    private static bool ProtectLocalPenitent(PenitentDamageArea __instance) =>
        !GodMode || __instance != Core.Logic?.Penitent?.DamageArea;

    [HarmonyPrefix]
    [HarmonyPatch(typeof(Entity), nameof(Entity.Damage), typeof(float), typeof(string))]
    private static bool ProtectLocalLife(Entity __instance, float __0) =>
        !GodMode || __0 <= 0f || __instance != Core.Logic?.Penitent;


    // Run before the guest relay captures the hit so the host receives the
    // same damage through the usual enemy-damage message.
    [HarmonyPrefix]
    [HarmonyPriority(Priority.First)]
    [HarmonyPatch(typeof(EnemyDamageArea), nameof(EnemyDamageArea.TakeDamage))]
    private static void SetEnemyHitDamage(EnemyDamageArea __instance, ref Hit __0)
    {
        if (__instance.OwnerEntity is Enemy enemy && IsLocalEnemyHit(enemy, __0))
            __0.DamageAmount = Mathf.Max(__0.DamageAmount, DebugDamage);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(Entity), nameof(Entity.GetReducedDamage))]
    private static void SetReducedEnemyDamage(Entity __instance, Hit __0, ref float __result)
    {
        if (__instance is Enemy enemy && __result > 0f && IsLocalEnemyHit(enemy, __0))
            __result = Mathf.Max(__result, DebugDamage);
    }

    private static bool IsLocalEnemyHit(Enemy enemy, Hit hit)
    {
        var penitent = Core.Logic?.Penitent;
        return Enabled && !enemy.Dead && hit.DamageAmount > 0f && penitent != null &&
            hit.AttackingEntity != null && hit.AttackingEntity.GetComponentInParent<Penitent>() == penitent;
    }
}
