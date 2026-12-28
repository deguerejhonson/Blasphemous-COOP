using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Common;
using HarmonyLib;
using HutongGames.PlayMaker;
using System.Reflection;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync
{
    // BossBlock is configured in PlayMaker scene data rather than as a C# string.
    // Trace the exact FSM owner/state/action so encounter and NPC presentations
    // can be synchronized at their real activation point.
    [HarmonyPatch(typeof(Tools.PlayMaker.Action.InputBlock), "OnEnter")]
    internal static class BossBlockActionTracePatch
    {
        private static readonly FieldInfo BlockNameField =
            AccessTools.Field(typeof(Tools.PlayMaker.Action.InputBlock), "inputBlockName");
        private static readonly FieldInfo ActiveField =
            AccessTools.Field(typeof(Tools.PlayMaker.Action.InputBlock), "active");

        private static void Prefix(Tools.PlayMaker.Action.InputBlock __instance, out bool __state)
        {
            __state = false;
            if (__instance == null || BlockNameField == null || ActiveField == null)
                return;

            FsmString blockName = BlockNameField.GetValue(__instance) as FsmString;
            if (blockName == null || blockName.Value != "BossBlock")
                return;

            FsmBool active = ActiveField.GetValue(__instance) as FsmBool;
            Fsm fsm = __instance.Fsm;
            FsmState state = __instance.State;
            GameObject owner = __instance.Owner;
            string scene = Framework.Managers.Core.LevelManager?.currentLevel?.LevelName ?? string.Empty;
            __state = active?.Value == false && scene == Protocol.WardenScene &&
                owner?.name == "BossFight" && state?.Name == "Start Combat";
            ModLog.Info($"[BossBlockTrace] enabled={active?.Value ?? false}; owner='{owner?.name ?? "<none>"}'; " +
                $"fsm='{fsm?.Name ?? "<none>"}'; state='{state?.Name ?? "<none>"}'; " +
                $"action='{__instance.Name ?? "<none>"}'; scene='{scene}'");
        }

        private static void Postfix(bool __state, bool __runOriginal)
        {
            if (__state && __runOriginal)
                Main.Multiplayer?.BossSyncManager?.OnGuestWardenIntroReleased();
        }
    }
}
