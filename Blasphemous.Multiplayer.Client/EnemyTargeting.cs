using System.Collections.Generic;
using Blasphemous.Multiplayer.Client.Players;
using Framework.Managers;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Enemies.JarThrower.AI;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

[HarmonyPatch(typeof(Enemy), "set_Target")]
internal static class EnemyTargeting
{
    private const float CloseRange = 2.25f;
    private const float SwitchMargin = 0.5f;
    private const float AggroDuration = 3f;

    private sealed class Focus
    {
        internal GameObject Original;
        internal GameObject Target;
        internal GameObject Attacker;
        internal float AggroUntil;
    }

    private static readonly Dictionary<Enemy, Focus> FocusByEnemy = new();

    internal static void UpdateTarget(Enemy enemy)
    {
        var native = enemy.Target;
        bool known = FocusByEnemy.TryGetValue(enemy, out var focus);
        bool provoked = known && Time.unscaledTime < focus.AggroUntil && IsAvailable(focus.Attacker);
        if (!IsPlayer(native) && (native != null || !known))
            return;
        if (!known)
            FocusByEnemy.Add(enemy, focus = new Focus { Original = native, Target = native });
        if (enemy.IsAttacking && IsAvailable(focus.Target))
        {
            if (native != focus.Target)
                enemy.Target = focus.Target;
            return;
        }

        Vector2 point = enemy.transform.position;
        var local = Core.Logic?.Penitent;
        GameObject nearest = null;
        float nearestDistance = float.PositiveInfinity;
        if (local != null && !local.Dead)
        {
            nearest = local.gameObject;
            nearestDistance = Vector2.Distance(point, local.transform.position);
        }
        foreach (var player in Main.Multiplayer.OtherPlayerManager.AllActivePlayers)
        {
            if (!IsAvailable(player))
                continue;
            float distance = Vector2.Distance(point, player.transform.position);
            if (distance < nearestDistance)
            {
                nearest = player.gameObject;
                nearestDistance = distance;
            }
        }
        if (nearest == null)
            return;

        float currentDistance = IsAvailable(focus.Target)
            ? Vector2.Distance(point, focus.Target.transform.position) : float.PositiveInfinity;
        if (nearestDistance <= CloseRange || currentDistance <= CloseRange + SwitchMargin)
        {
            // Keep the current nearby target on small movements or ties.
            if (currentDistance > nearestDistance + SwitchMargin || currentDistance > CloseRange + SwitchMargin)
                focus.Target = nearest;
        }
        else if (provoked)
            focus.Target = focus.Attacker;
        else if (currentDistance > nearestDistance + SwitchMargin)
            focus.Target = nearest;

        if (native != focus.Target)
            enemy.Target = focus.Target;
    }

    internal static void RecordHit(Enemy enemy, GameObject source)
    {
        var local = Core.Logic?.Penitent;
        if (!EnemySync.IsAuthoritativeEnemy(enemy) || source == null || local == null)
            return;
        var attacker = source.GetComponentInParent<OtherPlayerScript>();
        bool localAttack = attacker == null &&
            (source.GetComponentInParent<Gameplay.GameControllers.Penitent.Penitent>() == local ||
             PenitentSkillVisualSync.IsLocalAttackEffect(source));
        if (!localAttack && !IsAvailable(attacker))
            return;

        if (!FocusByEnemy.TryGetValue(enemy, out var focus))
            FocusByEnemy.Add(enemy, focus = new Focus { Original = enemy.Target, Target = enemy.Target });
        focus.Attacker = localAttack ? local.gameObject : attacker.gameObject;
        focus.AggroUntil = Time.unscaledTime + AggroDuration;
    }

    private static void Prefix(Enemy __instance, ref GameObject __0)
    {
        // Several native enemy updates assign the local Penitent every frame.
        if (EnemySync.IsAuthoritativeEnemy(__instance) && IsPlayer(__0) &&
            FocusByEnemy.TryGetValue(__instance, out var focus) && IsAvailable(focus.Target))
            __0 = focus.Target;
    }

    private static bool IsPlayer(GameObject target) =>
        target != null && (target == Core.Logic?.Penitent?.gameObject || target.GetComponent<OtherPlayerScript>() != null);

    private static bool IsAvailable(GameObject target)
    {
        if (target == null || !target.activeInHierarchy)
            return false;
        var local = Core.Logic?.Penitent;
        return local != null && target == local.gameObject
            ? !local.Dead
            : IsAvailable(target.GetComponent<OtherPlayerScript>());
    }

    private static bool IsAvailable(OtherPlayerScript player) =>
        player != null && player.isActiveAndEnabled && !player.IsDead && player.Team == Main.Multiplayer.PlayerTeam;

    [HarmonyPatch(typeof(JarThrowerBehaviour), nameof(JarThrowerBehaviour.TargetIsDead), MethodType.Getter)]
    private static class JarThrowerTargetLife
    {
        private static void Postfix(JarThrowerBehaviour __instance, ref bool __result)
        {
            // The native flag is latched by the local Penitent's death event.
            var enemy = __instance.JarThrower;
            if (enemy != null && EnemySync.IsAuthoritativeEnemy(enemy) && IsPlayer(enemy.Target))
                __result = !IsAvailable(enemy.Target);
        }
    }

    internal static void Clear()
    {
        var previous = new List<KeyValuePair<Enemy, Focus>>(FocusByEnemy);
        FocusByEnemy.Clear();
        foreach (var entry in previous)
            if (entry.Key != null && !entry.Key.Dead)
                entry.Key.Target = entry.Value.Original;
    }
}
