using Gameplay.GameControllers.Bosses.BossFight;
using Gameplay.GameControllers.Bosses.ElderBrother;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Penitent;
using HarmonyLib;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync
{
    [HarmonyPatch(typeof(Entity), nameof(Entity.Damage))]
    internal static class BossDamagePatch
    {
        private static bool Prefix(Entity __instance, out float __state)
        {
            __state = __instance != null ? __instance.CurrentLife : 0;
            return Main.Multiplayer?.BossSyncManager?.IgnoreGuestBossLifeChange(__instance) != true;
        }

        private static void Postfix(Entity __instance, float amount, string __1, float __state)
        {
            if (__instance == null || Main.Multiplayer.BossSyncManager.IsApplyingRemoteDamage ||
                __instance.CurrentLife >= __state)
                return;

            Main.Multiplayer.BossSyncManager.SendBossDamage(__instance, amount,
                PenitentSkillVisualSync.InNativeSkillImpact || SwordImpactSync.AudioPoint.HasValue ? null : __1);
        }
    }

    [HarmonyPatch]
    internal static class GuestBossNativeAttackPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            var methods = AccessTools.GetTypesFromAssembly(typeof(Enemy).Assembly)
                .Where(type => typeof(Enemy).IsAssignableFrom(type) &&
                    type.Namespace?.StartsWith("Gameplay.GameControllers.Bosses.", System.StringComparison.Ordinal) == true)
                .Select(type => AccessTools.DeclaredMethod(type, "Damage", new[] { typeof(Hit) }));
            foreach (var method in methods)
                if (method != null && !method.IsAbstract && !method.ContainsGenericParameters)
                    yield return method;
        }

        [HarmonyPriority(Priority.First)]
        private static bool Prefix(Enemy __instance, Hit __0) =>
            Main.Multiplayer?.BossSyncManager?.RelayGuestBossAttack(__instance, __0) != true;
    }

    [HarmonyPatch(typeof(Gameplay.GameControllers.Enemies.Framework.Damage.EnemyDamageArea), "TakeDamage")]
    internal static class GuestBossDamageAreaPatch
    {
        [HarmonyPriority(Priority.First)]
        private static bool Prefix(Gameplay.GameControllers.Enemies.Framework.Damage.EnemyDamageArea __instance, Hit __0) =>
            Main.Multiplayer?.BossSyncManager?.RelayGuestBossAttack(__instance.OwnerEntity as Enemy, __0, __instance) != true;
    }

    // The guest's local boss copy is visual. Ignore its local hit callbacks so
    // the guest receives each boss hit only from the host-authoritative packet.
    [HarmonyPatch(typeof(Penitent), nameof(Penitent.Damage))]
    internal static class GuestLocalBossDamagePatch
    {
        private static bool Prefix(Hit __0)
        {
            return !ProgressSync.Helpers.PersistentObjects.WorldMovementSync.ProtectsLocalPassenger &&
                Main.Multiplayer?.BossSyncManager?.ShouldIgnoreLocalBossDamage(__0) != true &&
                !EnemySync.ShouldIgnoreLocalHit(__0);
        }
    }

    [HarmonyPatch(typeof(ElderBrotherBehaviour), "LaunchAction")]
    internal static class ElderActionSyncPatch
    {
        private static bool Prefix(ElderBrotherBehaviour __instance, ElderBrotherBehaviour.ELDER_BROTHER_ATTACKS __0, bool __1)
            => Main.Multiplayer?.BossSyncManager?.AllowElderAction(__instance, __0, __1) ?? true;
    }

    // Elder Brother's jump attack predicts a landing point from the local
    // Penitent directly, bypassing Enemy.Target. When the host has selected a
    // remote co-op player, aim the leap at that player's replicated position.
    [HarmonyPatch(typeof(ElderBrotherBehaviour), "GetTargetPredictedPos")]
    internal static class ElderBrotherRemoteTargetPatch
    {
        private static bool Prefix(ElderBrotherBehaviour __instance, ref Vector3 __result)
        {
            if (Main.Multiplayer?.NetworkManager?.IsConnected != true ||
                __instance?.ElderBrother == null ||
                (!Main.Multiplayer.BossSyncManager.IsCurrentBoss(__instance.ElderBrother) &&
                 !EnemySync.IsAuthoritativeEnemy(__instance.ElderBrother)))
                return true;

            if (WardenJumpSync.TryTakeOff(__instance, out var aim))
            {
                __result = aim;
                return false;
            }

            GameObject target = __instance.ElderBrother.Target;
            if (target == null)
                return true;

            foreach (Players.OtherPlayerScript player in Main.Multiplayer.OtherPlayerManager.AllActivePlayers)
            {
                if (player != null && !player.IsDead && player.gameObject == target)
                {
                    __result = player.GetPosition();
                    return false;
                }
            }

            return true;
        }
    }

    // Guests request the host to start the fight and only start after the host's
    // authoritative start message.
    [HarmonyPatch]
    internal static class GuestBossFightStartPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            return AccessTools.GetDeclaredMethods(typeof(BossFightManager))
                .Where(method => method.Name == nameof(BossFightManager.StartBossFight))
                .Cast<MethodBase>();
        }

        private static bool Prefix(BossFightManager __instance, object[] __args)
        {
            if (Main.Multiplayer?.BossSyncManager == null)
                return true;

            return Main.Multiplayer.BossSyncManager.InterceptGuestFightStart(__instance,
                showLifeBar: __args.Length == 0 || (bool)__args[0]);
        }

        private static void Postfix(BossFightManager __instance, MethodBase __originalMethod, bool __runOriginal)
        {
            if (TenPiedadSync.IsEncounter(__instance) && (!__runOriginal || __originalMethod.GetParameters().Length == 0))
                return;
            Main.Multiplayer?.BossSyncManager?.ClearHostBossBlockAfterFightStart(__instance);
        }
    }
}
