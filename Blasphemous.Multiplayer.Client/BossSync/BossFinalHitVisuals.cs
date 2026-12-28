using Framework.Managers;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;

namespace Blasphemous.Multiplayer.Client.BossSync
{
    [HarmonyPatch]
    internal static class BossFinalHitVisuals
    {
        private const string ShortFlash = "coop/boss-finish/bw/short";
        private const string LongFlash = "coop/boss-finish/bw/long";

        // These native Damage(Hit) methods explicitly start the black-and-white
        // camera effect on death. Their other death effects stay local.
        private static readonly string[] BossTypes =
        {
            "Amanecidas.Amanecidas",
            "BejeweledSaint.BejeweledSaintHead",
            "BlindBaby.WickerWurm",
            "BurntFace.BurntFace",
            "Crisanta.Crisanta",
            "EcclesiaBros.Esdras.Esdras",
            "ElderBrother.ElderBrother",
            "Isidora.Isidora",
            "PietyMonster.PietyMonster",
            "PontiffGiant.PontiffGiant",
            "PontiffHusk.PontiffHuskBoss",
            "Quirce.Quirce",
            "TresAngustias.TresAngustiasMaster",
        };

        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (string name in BossTypes)
            {
                var type = typeof(Entity).Assembly.GetType("Gameplay.GameControllers.Bosses." + name);
                var method = type != null && typeof(Entity).IsAssignableFrom(type)
                    ? AccessTools.DeclaredMethod(type, "Damage", new[] { typeof(Hit) })
                    : null;
                if (method != null)
                    yield return method;
            }
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var native = AccessTools.Method(typeof(ScreenMaterialEffectsManager),
                nameof(ScreenMaterialEffectsManager.ScreenModeBW), new[] { typeof(float) });
            var relay = AccessTools.Method(typeof(BossFinalHitVisuals), nameof(PlayAndRelay));
            foreach (var instruction in instructions)
            {
                if (instruction.opcode == OpCodes.Callvirt && object.Equals(instruction.operand, native))
                {
                    // Keep any branch labels on the first instruction replacing the native call.
                    var loadBoss = new CodeInstruction(OpCodes.Ldarg_0);
                    loadBoss.labels.AddRange(instruction.labels);
                    loadBoss.blocks.AddRange(instruction.blocks);
                    instruction.labels.Clear();
                    instruction.blocks.Clear();
                    yield return loadBoss;
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = relay;
                }
                yield return instruction;
            }
        }

        private static void PlayAndRelay(ScreenMaterialEffectsManager screen, float duration, Entity boss)
        {
            var multiplayer = Main.Multiplayer;
            if (multiplayer?.BossSyncManager.IsApplyingRemoteDamage == true)
                return;
            screen.ScreenModeBW(duration);

            if (multiplayer?.NetworkManager.IsConnected != true ||
                boss == null || !boss.Dead || !multiplayer.BossSyncManager.IsCurrentBoss(boss))
                return;

            string message = duration == 1.5f ? LongFlash : duration == 0.5f ? ShortFlash : null;
            if (message != null)
                multiplayer.PlayerAudioSyncManager.Send(message);
        }

        internal static bool TryPlay(string message)
        {
            float duration;
            if (message == LongFlash)
                duration = 1.5f;
            else if (message == ShortFlash)
                duration = 0.5f;
            else
                return false;

            if (Main.Multiplayer.CurrentlyInLevel)
                Core.Logic?.CameraManager?.ScreenEffectsManager?.ScreenModeBW(duration);
            return true;
        }
    }
}
