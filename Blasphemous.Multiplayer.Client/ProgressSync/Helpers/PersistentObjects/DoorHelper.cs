using Blasphemous.ModdingAPI;
using HarmonyLib;
using Tools.Level.Interactables;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects
{
    [HarmonyPatch(typeof(Door), "EnterDoor")]
    class DoorUse_Patch
    {
        public static bool Prefix(Door __instance) => WorldMovementSync.PrepareElevatorDoor(__instance);

        public static void Postfix(Door __instance, bool ___passingThrougDoor, bool __runOriginal)
        {
            if (!__runOriginal || !___passingThrougDoor) return;
            WorldMovementSync.OnElevatorDoorEntered(__instance);
            if (Main.Multiplayer.ProgressManager.CurrentlyUpdatingProgress) return;

            string persistentId = __instance.GetPersistenID();
            ModLog.Info("Door opened: " + persistentId);
            Main.Multiplayer.ProgressManager.UsePersistentObject(persistentId);
        }
    }

    [HarmonyPatch(typeof(Door), "GetCurrentPersistentState")]
    class DoorReceive_Patch
    {
        public static bool Prefix(string dataPath, Door __instance, ref bool ___objectUsed)
        {
            if (dataPath != "use") return true;

            ___objectUsed = true;
            __instance.Closed = false; // Play anim ?
            return false;
        }
    }
}
