using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Framework.FrameworkCore.Attributes.Logic;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.Amanecidas;
using Gameplay.GameControllers.Bosses.PontiffSword;
using Gameplay.GameControllers.Bosses.EcclesiaBros.Perpetua;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Enemies.Framework.Damage;
using HarmonyLib;

namespace Blasphemous.Multiplayer.Client.BossSync;

internal static class BossChoreographyDamagePatch
{
    private static Enemy _replayingHit;

    internal static void Replay(Enemy boss, IDamageable damageable, Hit hit)
    {
        var previous = _replayingHit;
        try
        {
            _replayingHit = boss;
            damageable.Damage(hit);
        }
        finally
        {
            _replayingHit = previous;
        }
    }

    [HarmonyPatch(typeof(Enemy), nameof(Enemy.IsHitGuarded))]
    private static class Guard
    {
        private static bool Prefix(Enemy __instance, ref bool __result)
        {
            if (_replayingHit != __instance)
                return true;
            __result = false;
            return false;
        }
    }

    [HarmonyPatch(typeof(AmanecidasBehaviour), "DodgeHit")]
    private static class AmanecidaDodge
    {
        private static bool Prefix(AmanecidasBehaviour __instance, ref bool __result)
        {
            if (_replayingHit == null || _replayingHit != __instance.Amanecidas)
                return true;
            __result = false;
            return false;
        }
    }

    [HarmonyPatch(typeof(EnemyDamageArea), "TakeDamageAmount")]
    private static class AcceptedDamage
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var unattacable = AccessTools.PropertyGetter(typeof(Framework.FrameworkCore.EntityStatus), "Unattacable");
            var check = AccessTools.DeclaredMethod(typeof(AcceptedDamage), nameof(IsUntouchable));
            foreach (var instruction in instructions)
            {
                yield return instruction;
                if (instruction.Calls(unattacable))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Call, check);
                }
            }
        }

        private static bool IsUntouchable(bool nativeValue, EnemyDamageArea area) =>
            nativeValue && (_replayingHit == null || _replayingHit != area.OwnerEntity);
    }

    [HarmonyPatch]
    private static class PenitentLifeInBossDamage
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var type in BossChoreographySync.MainBossTypes)
            {
                var method = AccessTools.DeclaredMethod(type, "Damage", new[] { typeof(Hit) });
                if (method != null)
                    yield return method;
            }
            yield return AccessTools.DeclaredMethod(typeof(PontiffSword), "Damage", new[] { typeof(Hit) });
            yield return AccessTools.DeclaredMethod(typeof(Perpetua), "Damage", new[] { typeof(Hit) });
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var instructions = new List<CodeInstruction>(code);
            var penitent = AccessTools.PropertyGetter(typeof(LogicManager), "Penitent");
            var life = AccessTools.PropertyGetter(typeof(EntityStats), "Life");
            var current = AccessTools.PropertyGetter(typeof(VariableAttribute), "Current");
            var partyLife = AccessTools.DeclaredMethod(typeof(PenitentLifeInBossDamage), nameof(CountLivingParty));

            for (int i = 0; i < instructions.Count; i++)
            {
                var instruction = instructions[i];
                yield return instruction;
                if (i >= 3 && instruction.Calls(current) && instructions[i - 1].Calls(life) &&
                    instructions[i - 3].Calls(penitent))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Call, partyLife);
                }
            }
        }

        private static float CountLivingParty(float life, Enemy boss)
        {
            if (life > 0f || Main.Multiplayer?.NetworkManager.IsConnected != true)
                return life;
            if (_replayingHit == boss)
                return 1f;
            if (!Main.Multiplayer.SteamSessionManager.IsHost ||
                !Main.Multiplayer.BossSyncManager.IsCurrentBoss(BossChoreographySync.DamageOwner(boss, null)))
                return life;
            foreach (var player in Main.Multiplayer.OtherPlayerManager.AllActivePlayers)
                if (player != null && !player.IsDead && player.Team == Main.Multiplayer.PlayerTeam)
                    return 1f;
            return life;
        }
    }
}
