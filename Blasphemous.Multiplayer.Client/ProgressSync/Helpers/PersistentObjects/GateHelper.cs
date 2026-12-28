using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using HarmonyLib;
using Tools.Level.Actionables;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects
{
    [HarmonyPatch(typeof(Gate), "Open", new[] { typeof(bool), typeof(bool), typeof(bool) })]
    class ElevatorGateState_Patch
    {
        private static void Prefix(bool ___open, out bool __state) => __state = ___open;

        private static void Postfix(Gate __instance, bool __state) =>
            WorldMovementSync.ObserveGateChange(__instance, __state);
    }

    [HarmonyPatch(typeof(Gate), "Use")]
    class GateUse_Patch
    {
        private const string FirstGlassGate = "5add17e9-f2d9-416e-a0e9-925d32ac4798";

        // The break interaction and the saved gate update can arrive in either order.
        private static bool Prefix(Gate __instance, bool ___open) =>
            !___open || !Main.Multiplayer.ProgressManager.CurrentlyUpdatingProgress ||
            __instance.GetPersistenID() != FirstGlassGate;

        public static void Postfix(Gate __instance)
        {
            if (Main.Multiplayer.ProgressManager.CurrentlyUpdatingProgress) return;

            string persistentId = __instance.GetPersistenID();
            if (WorldMovementSync.UsesCabinSync(__instance, persistentId) &&
                ElevatorState.IsGate(ElevatorState.Find(Core.LevelManager?.currentLevel?.LevelName, persistentId)))
                return;
            ModLog.Info("Gate opened: " + persistentId);
            Main.Multiplayer.ProgressManager.UsePersistentObject(persistentId);
        }
    }
    [HarmonyPatch(typeof(Gate), "GetCurrentPersistentState")]
    class GateReceive_Patch
    {
        public static bool Prefix(string dataPath, Gate __instance, bool ___open)
        {
            if (dataPath != "use") return true;

            if (!___open)
                __instance.Use(); // Native live opening, including the gate's configured sound.
            return false;
        }
    }
    [HarmonyPatch(typeof(Gate), "SetCurrentPersistentState")]
    class GateLoad_Patch
    {
        public static bool Prefix(PersistentManager.PersistentData data, Gate __instance, ref bool ___open, Animator ___animator, Collider2D ___collision)
        {
            if (data != null)
            {
                // This method is being called normally - only execute if object hasn't been interacted with
                return !Main.Multiplayer.ProgressManager.IsObjectInteracted(__instance.GetPersistenID());
            }

            ___open = true;
            ___collision.enabled = false;
            ___animator.SetBool("INSTA_ACTION", true);
            ___animator.SetBool("OPEN", true);
            return false;
        }
    }
}
