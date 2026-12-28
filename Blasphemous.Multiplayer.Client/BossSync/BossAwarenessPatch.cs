using Gameplay.GameControllers.Bosses;
using HarmonyLib;

namespace Blasphemous.Multiplayer.Client.BossSync
{
    // Let the game's normal awareness flow run. Guests request host authority
    // after the game detects proximity; the host is never held by guest readiness.
    [HarmonyPatch(typeof(BossPlayerAwareness), nameof(BossPlayerAwareness.UpdateArea))]
    internal static class CoopBossAwarenessPatch
    {
        private static void Postfix(BossPlayerAwareness __instance, BossAwarenessArea __0)
        {
            Main.Multiplayer?.BossSyncManager?.InterceptGuestAwareness(__instance, __0);
        }
    }
}
