using Framework.Managers;
using Gameplay.GameControllers.Bosses.BossFight;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync
{
    // Treat the host's natural BossBlock enable as the encounter sync signal.
    [HarmonyPatch(typeof(InputManager), nameof(InputManager.SetBlocker))]
    [HarmonyPriority(Priority.First)]
    internal static class BossInputBlockerPatch
    {
        private static bool Prefix(string __0, bool __1)
        {
            if (__0 != "BossBlock")
                return true;
            if (!__1)
                return !BurntFaceSync.IntroRunning;

            return Main.Multiplayer?.BossSyncManager?.OnBossBlockEnabling() ?? true;
        }
    }
}
