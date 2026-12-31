using Blasphemous.ModdingAPI;
using HarmonyLib;
using Tools.Level.Actionables;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects
{
    [HarmonyPatch(typeof(BreakableWall), "Damage")]
    class BreakableWallUse_Patch
    {
        private static void Prefix(BreakableWall __instance, out bool __state) => __state = __instance.Destroyed;

        public static void Postfix(BreakableWall __instance, bool __state)
        {
            if (__state || !__instance.Destroyed || Main.Multiplayer.ProgressManager.CurrentlyUpdatingProgress) return;

            string persistentId = __instance.GetPersistenID();
            ModLog.Info("Broke wall: " + persistentId);
            Main.Multiplayer.ProgressManager.UsePersistentObject(persistentId);
        }
    }

    [HarmonyPatch(typeof(BreakableWall), "GetCurrentPersistentState")]
    class BreakableWallReceive_Patch
    {
        public static bool Prefix(string dataPath, BreakableWall __instance)
        {
            if (dataPath != "use") return true;

            if (!__instance.Destroyed)
                __instance.Use();
            return false;
        }
    }
}
