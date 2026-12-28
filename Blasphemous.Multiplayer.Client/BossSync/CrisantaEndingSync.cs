using System.Collections.Generic;
using System.Reflection.Emit;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.Crisanta;
using HarmonyLib;
using Tools.Level;
using Tools.Level.Interactables;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

internal static class CrisantaEndingSync
{
    private static string CurrentRoom => Core.LevelManager?.currentLevel?.LevelName;
    private static bool? _hostHeartEquipped;
    private static bool _hostExecution;
    private static bool _sentExecution;
    private static bool _replayingExecution;

    internal static void ClearRoom()
    {
        _hostHeartEquipped = null;
        _hostExecution = false;
        _sentExecution = false;
        _replayingExecution = false;
    }

    internal static void SendRoute(string scene, string bossId)
    {
        if (CrisantaSync.IsRoom(scene))
            Main.Multiplayer.NetworkManager.SendBossChoreography(scene, bossId, Protocol.BossCrisantaEndingActor,
                0, Core.InventoryManager.IsTrueSwordHeartEquiped());
    }

    internal static void Receive(int command, bool option)
    {
        if (!CrisantaSync.IsRoom(CurrentRoom))
            return;
        if (command == 0)
            _hostHeartEquipped = option;
        else if (command == 1)
            _hostExecution = true;
    }

    internal static void Update()
    {
        if (!_hostExecution || Core.Input.InputBlocked || Core.Logic?.Penitent == null || Core.Logic.Penitent.Dead)
            return;
        foreach (var execution in UnityEngine.Object.FindObjectsOfType<FakeExecution>())
        {
            if (!IsCrisantaExecution(execution) || execution.Locked || execution.Consumed || execution.BeingUsed)
                continue;
            _hostExecution = false;
            try
            {
                _replayingExecution = true;
                Core.Logic.Penitent.IsOnExecution = true;
                execution.Use();
            }
            finally
            {
                _replayingExecution = false;
            }
            return;
        }
    }

    private static bool IsCrisantaExecution(FakeExecution execution) =>
        execution != null && execution.IsCrisanta && CrisantaSync.IsRoom(CurrentRoom) &&
        BreakableSyncManager.IsRoomLayer(CurrentRoom, execution.gameObject.scene.name);

    private static bool UseHeartFromHost(InventoryManager inventory) =>
        (Main.Multiplayer?.NetworkManager.IsConnected == true &&
         CrisantaSync.IsRoom(CurrentRoom) && !Main.Multiplayer.SteamSessionManager.IsHost
            ? _hostHeartEquipped
            : null) ?? inventory.IsTrueSwordHeartEquiped();

    [HarmonyPatch]
    private static class EndingRoute
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(CrisantaBehaviour), "SubstituteForExecution");
            yield return AccessTools.DeclaredMethod(typeof(FakeExecution), "InteractionEnd");
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var native = AccessTools.Method(typeof(InventoryManager), nameof(InventoryManager.IsTrueSwordHeartEquiped));
            var coOp = AccessTools.Method(typeof(CrisantaEndingSync), nameof(UseHeartFromHost));
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(native))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = coOp;
                }
                yield return instruction;
            }
        }
    }

    [HarmonyPatch(typeof(Tools.Playmaker2.Action.IsItemEquipped), "executeAction")]
    private static class EndingCheck
    {
        private static bool Prefix(Tools.Playmaker2.Action.IsItemEquipped __instance, string __0, ref bool __result)
        {
            if (__0 != "HE201" || !_hostHeartEquipped.HasValue || !CrisantaSync.IsRoom(CurrentRoom) ||
                Main.Multiplayer?.NetworkManager.IsConnected != true || Main.Multiplayer.SteamSessionManager.IsHost ||
                __instance.Fsm?.Owner is not PlayMakerFSM machine || machine.FsmName != "INITIAL" ||
                machine.gameObject.name != "BossFight" ||
                !BreakableSyncManager.IsRoomLayer(CurrentRoom, machine.gameObject.scene.name))
                return true;

            __result = _hostHeartEquipped.Value;
            return false;
        }
    }

    [HarmonyPatch(typeof(Interactable), nameof(Interactable.Use))]
    private static class ExecutionInput
    {
        private static bool Prefix(Interactable __instance)
        {
            var multiplayer = Main.Multiplayer;
            if (multiplayer?.NetworkManager.IsConnected != true || _replayingExecution ||
                __instance is not FakeExecution execution || !IsCrisantaExecution(execution))
                return true;

            if (!multiplayer.SteamSessionManager.IsHost)
            {
                if (!execution.BeingUsed && Core.Logic?.Penitent != null)
                    Core.Logic.Penitent.IsOnExecution = false;
                return false;
            }

            if (!_sentExecution && !execution.Locked && !execution.Consumed && !Core.Input.InputBlocked)
            {
                _sentExecution = true;
                multiplayer.NetworkManager.SendBossChoreography(CurrentRoom, "crisanta", Protocol.BossCrisantaEndingActor,
                    1, false);
            }
            return true;
        }
    }
}
