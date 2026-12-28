using Blasphemous.ModdingAPI;
using Gameplay.GameControllers.Penitent;
using HarmonyLib;

namespace Blasphemous.Multiplayer.Client.BossSync
{
    // During a live co-op boss fight, a player stays dead and spectates while
    // another party member is alive. Respawn is permitted after the boss dies
    // or when no remote party members remain alive.
    [HarmonyPatch(typeof(Penitent), nameof(Penitent.Respawn))]
    internal static class BossRespawnGatePatch
    {
        private static bool Prefix()
        {
            bool blocked = Main.Multiplayer?.BossSyncManager?.ShouldBlockBossRespawn() == true;
            if (!blocked)
                return true;

            ModLog.Info("Blocked boss-fight respawn while another party member is alive");
            return false;
        }

    }
}
