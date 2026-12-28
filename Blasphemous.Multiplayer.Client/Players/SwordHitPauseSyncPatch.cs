using Framework.Managers;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Penitent.Animator;
using HarmonyLib;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection.Emit;

namespace Blasphemous.Multiplayer.Client.Players
{
    [HarmonyPatch(typeof(PenitentMoveAnimations), "FreezeEntity")]
    internal static class SwordHitPauseSyncPatch
    {
        internal const string EventPrefix = "coop/hit-pause/";

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var freeze = AccessTools.Method(typeof(Entity), "FreezeAnimator", new[] { typeof(float) });
            var relay = AccessTools.Method(typeof(SwordHitPauseSyncPatch), nameof(FreezeAndRelay));
            foreach (var instruction in instructions)
            {
                if (instruction.opcode == OpCodes.Callvirt && object.Equals(instruction.operand, freeze))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = relay;
                }
                yield return instruction;
            }
        }

        private static IEnumerator FreezeAndRelay(Entity entity, float duration)
        {
            var multiplayer = Main.Multiplayer;
            if (entity != null && entity == Core.Logic?.Penitent && duration > 0f && duration <= 1f &&
                multiplayer?.NetworkManager.IsConnected == true)
                multiplayer.PlayerAudioSyncManager.Send(EventPrefix + duration.ToString("R", CultureInfo.InvariantCulture));

            return entity.FreezeAnimator(duration);
        }
    }
}
