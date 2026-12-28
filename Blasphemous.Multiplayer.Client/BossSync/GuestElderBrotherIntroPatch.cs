using HarmonyLib;

namespace Blasphemous.Multiplayer.Client.BossSync
{
    // The Elder Brother's arena presentation is started by a scene dummy,
    // independently of BossPlayerAwareness and BossFightManager. Gate the
    // dummy's entry point on the host's presentation signal.
    [HarmonyPatch(typeof(global::ElderBrotherIntroDummy), "TriggerIntro")]
    internal static class GuestElderBrotherIntroPatch
    {
        private static bool Prefix(global::ElderBrotherIntroDummy __instance)
        {
            return Main.Multiplayer?.BossSyncManager?.InterceptBossIntro(
                __instance, "ElderBrotherIntroDummy|TriggerIntro") ?? true;
        }
    }
}
