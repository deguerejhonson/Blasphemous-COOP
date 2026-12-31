using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using HarmonyLib;
using Tools.Level.Actionables;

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
        private static bool Prefix(Gate __instance) =>
            !WorldShortcutSync.SkipRepeatedOpen(__instance);

        public static void Postfix(Gate __instance, bool __runOriginal)
        {
            if (!__runOriginal || !__instance.IsOpenOrActivated() ||
                Main.Multiplayer.ProgressManager.CurrentlyUpdatingProgress) return;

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
}
