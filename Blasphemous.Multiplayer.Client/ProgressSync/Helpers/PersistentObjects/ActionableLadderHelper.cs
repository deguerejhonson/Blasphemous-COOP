using Blasphemous.ModdingAPI;
using HarmonyLib;
using Tools.Level.Actionables;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects
{
    [HarmonyPatch(typeof(ActionableLadder), "Use")]
    class LadderUse_Patch
    {
        private static bool Prefix(ActionableLadder __instance) =>
            !WorldShortcutSync.SkipRepeatedOpen(__instance);

        public static void Postfix(ActionableLadder __instance, bool __runOriginal)
        {
            if (!__runOriginal || !__instance.IsOpenOrActivated() ||
                Main.Multiplayer.ProgressManager.CurrentlyUpdatingProgress) return;

            string persistentId = __instance.GetPersistenID();
            ModLog.Info("Ladder activated: " + persistentId);
            Main.Multiplayer.ProgressManager.UsePersistentObject(persistentId);
        }
    }

    [HarmonyPatch(typeof(ActionableLadder), "GetCurrentPersistentState")]
    class LadderReceive_Patch
    {
        public static bool Prefix(string dataPath, ActionableLadder __instance, ref bool ___open)
        {
            if (dataPath != "use") return true;

            if (!___open)
                __instance.Use();
            return false;
        }
    }
}
