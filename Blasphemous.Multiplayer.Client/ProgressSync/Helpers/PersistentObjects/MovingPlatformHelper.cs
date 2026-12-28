using Blasphemous.Multiplayer.Client.Data;
using Framework.Managers;
using HarmonyLib;
using Gameplay.GameControllers.Environment.MovingPlatforms;
using Blasphemous.ModdingAPI;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects
{
    [HarmonyPatch(typeof(StraightMovingPlatform), "Use")]
    class MovingPlatformUse_Patch
    {
        public static bool Prefix(StraightMovingPlatform __instance) => !WorldMovementSync.ShouldSuppressNativeCabinUse(__instance);

        public static void Postfix(StraightMovingPlatform __instance, ref bool ____running, bool __runOriginal)
        {
            if (!__runOriginal) return;
            WorldMovementSync.OnLocalCabinUse(__instance);
            if (Main.Multiplayer.ProgressManager.CurrentlyUpdatingProgress) return;

            string persistentId = __instance.GetPersistenID();
            ModLog.Info("Activated platform: " + persistentId);
            ElevatorDiagnostics.RecordControl("straight-platform", persistentId);
            if (WorldMovementSync.UsesCabinSync(__instance, persistentId)) return;
            Main.Multiplayer.ProgressManager.UsePersistentObject(persistentId);

            // Make sure this platform is set to running when activated twice
            if (PersistentStates.getObjectSceneIndex(Core.LevelManager.currentLevel.LevelName, persistentId) >= 0)
            {
                ____running = true;
            }
        }
    }

    [HarmonyPatch(typeof(StraightMovingPlatform), "GetCurrentPersistentState")]
    class MovingPlatformReceive_Patch
    {
        public static bool Prefix(string dataPath, StraightMovingPlatform __instance)
        {
            if (dataPath != "use") return true;
            if (WorldMovementSync.UsesCabinSync(__instance, __instance.GetPersistenID())) return false;

            __instance.Reset();
            __instance.Use();
            return false;
        }
    }

    [HarmonyPatch(typeof(StraightMovingPlatform), "SetCurrentPersistentState")]
    class MovingPlatformLoad_Patch
    {
        public static bool Prefix(PersistentManager.PersistentData data, StraightMovingPlatform __instance)
        {
            if (data != null)
            {
                // This method is being called normally - only execute if object hasn't been interacted with
                return !Main.Multiplayer.ProgressManager.IsObjectInteracted(__instance.GetPersistenID());
            }

            if (WorldMovementSync.UsesCabinSync(__instance, __instance.GetPersistenID())) return false;
            __instance.Reset();
            __instance.Use();
            return false;
        }
    }
}
