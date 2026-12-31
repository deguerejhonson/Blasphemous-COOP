using Blasphemous.ModdingAPI;
using HarmonyLib;
using Tools.Level.Actionables;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects
{
    [HarmonyPatch(typeof(TriggerReceiver), "Use")]
    class TriggerReceiverUse_Patch
    {
        public static void Postfix(TriggerReceiver __instance)
        {
            if (Main.Multiplayer.ProgressManager.CurrentlyUpdatingProgress) return;

            string persistentId = __instance.GetPersistenID();
            ModLog.Info("Trigger activated: " + persistentId);
            Main.Multiplayer.ProgressManager.UsePersistentObject(persistentId);
        }
    }
    [HarmonyPatch(typeof(TriggerReceiver), "GetCurrentPersistentState")]
    class TriggerReceiverReceive_Patch
    {
        public static bool Prefix(string dataPath, TriggerReceiver __instance, bool ___alreadyUsed)
        {
            if (dataPath != "use") return true;
            // The native callback also dispatches its linked devices and switches.
            if (!___alreadyUsed)
                __instance.Use();
            return false;
        }
    }
}
