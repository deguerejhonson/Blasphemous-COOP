using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using HarmonyLib;
using Tools.Level.Interactables;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects
{
    [HarmonyPatch(typeof(Lever), "OnUpdate")]
    class LeverVisualSync_Patch
    {
        private static void Postfix(Lever __instance, Animator ___interactableAnimator)
        {
            byte index = ElevatorState.Find(Core.LevelManager?.currentLevel?.LevelName, __instance.GetPersistenID());
            if (ElevatorState.IsLever(index) && !ElevatorState.SyncLeverAvailability(index))
                WorldMovementSync.ObserveLeverVisual(__instance, ___interactableAnimator);
        }
    }

    [HarmonyPatch(typeof(Lever), "OnUse")]
    class LeverUse_Patch
    {
        private static bool Prefix(Lever __instance)
        {
            if (!MultiFloorElevatorSync.CanUseControl(__instance))
                return false;

            if (Main.Multiplayer.ProgressManager.CurrentlyUpdatingProgress ||
                !WorldMovementSync.UsesCabinSync(__instance, __instance.GetPersistenID()))
                return true;

            return WorldMovementSync.OnCabinLeverUsed(__instance);
        }

        public static void Postfix(Lever __instance, bool __runOriginal)
        {
            if (!__runOriginal || Main.Multiplayer.ProgressManager.CurrentlyUpdatingProgress) return;

            string persistentId = __instance.GetPersistenID();
            ModLog.Info($"Used Lever: {persistentId}");
            ElevatorDiagnostics.RecordControl("lever", persistentId);

        }
    }

    [HarmonyPatch(typeof(Lever), "GetCurrentPersistentState")]
    class LeverReceive_Patch
    {
        public static bool Prefix(string dataPath, Lever __instance, Animator ___interactableAnimator)
        {
            if (dataPath != "use") return true;
            if (WorldMovementSync.UsesCabinSync(__instance, __instance.GetPersistenID())) return false;

            __instance.Consumed = true;
            ___interactableAnimator.SetBool("ACTIVE", true); // Might still activate other objects
            return false;
        }
    }

    [HarmonyPatch(typeof(Lever), "SetCurrentPersistentState")]
    class LeverLoad_Patch
    {
        public static bool Prefix(PersistentManager.PersistentData data, Lever __instance)
        {
            if (data != null)
            {
                // This method is being called normally - only execute if object hasn't been interacted with
                return !Main.Multiplayer.ProgressManager.IsObjectInteracted(__instance.GetPersistenID());
            }

            if (WorldMovementSync.UsesCabinSync(__instance, __instance.GetPersistenID())) return false;
            __instance.Consumed = true;
            __instance.SetLeverDownInstantly();
            return false;
        }
    }
}
