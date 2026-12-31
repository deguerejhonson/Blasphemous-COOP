using Blasphemous.ModdingAPI;
using Framework.Managers;
using Gameplay.GameControllers.Enemies.Framework.IA;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Tools.Level.Interactables;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects
{
    [HarmonyPatch(typeof(PrieDieu), "OnUse")]
    class PrieDieuUse_Patch
    {
        public static void Postfix(PrieDieu __instance)
        {
            if (Main.Multiplayer.ProgressManager.CurrentlyUpdatingProgress) return;

            string persistentId = __instance.GetPersistenID();
            ModLog.Info($"Used PrieDieu: {persistentId}");
            Main.Multiplayer.ProgressManager.UsePersistentObject(persistentId);
        }
    }

    [HarmonyPatch]
    internal static class PrieDieuRestSyncPatch
    {
        // ReActivationLogic can stay in the kneeling menu indefinitely. UsePrieDieu
        // runs only after that menu closes. Both paths respawn enemies before then.
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.EnumeratorMoveNext(AccessTools.DeclaredMethod(typeof(PrieDieu), "ActivationLogic"));
            yield return AccessTools.EnumeratorMoveNext(AccessTools.DeclaredMethod(typeof(PrieDieu), "ReActivationLogic"));
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var respawn = AccessTools.DeclaredMethod(typeof(EnemySpawner), nameof(EnemySpawner.RespawnDeadEnemies));
            var notify = AccessTools.DeclaredMethod(typeof(PrieDieuRestSyncPatch), nameof(AfterRest));
            foreach (var instruction in instructions)
            {
                yield return instruction;
                if (instruction.Calls(respawn))
                    yield return new CodeInstruction(OpCodes.Call, notify);
            }
        }

        // Only calls originating inside a local Prie Dieu can publish a reset.
        // Respawning from a received room snapshot cannot echo back to the server.
        private static void AfterRest() => Main.Multiplayer?.WorldResetManager?.OnLocalPrieDieuUsed();
    }

    [HarmonyPatch(typeof(PrieDieu), "GetCurrentPersistentState")]
    class PrieDieuReceive_Patch
    {
        public static bool Prefix(string dataPath, PrieDieu __instance)
        {
            if (dataPath != "use") return true;

            // Maybe play activation animation
            __instance.Ligthed = true;
            return false;
        }
    }

    [HarmonyPatch(typeof(PrieDieu), "SetCurrentPersistentState")]
    class PrieDieuLoad_Patch
    {
        public static bool Prefix(PersistentManager.PersistentData data, PrieDieu __instance)
        {
            if (data != null)
            {
                // This method is being called normally - only execute if object hasn't been interacted with
                return !Main.Multiplayer.ProgressManager.IsObjectInteracted(__instance.GetPersistenID());
            }

            __instance.Ligthed = true;
            return false;
        }
    }
}
