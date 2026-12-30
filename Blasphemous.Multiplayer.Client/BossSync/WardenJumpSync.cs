using System.Collections;
using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.ElderBrother;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

// Only the solo Warden. Other encounters also use ElderBrotherBehaviour.
// JUMP and its aim travel in order on the reliable ElderAction stream.
[HarmonyPatch]
internal static class WardenJumpSync
{
    private sealed class Jump
    {
        internal ElderBrotherBehaviour Owner;
        internal bool Host, HasAim, InFlight, Landed;
        internal Vector3 Origin, Aim;
        internal float Expires, LandedAt;
    }

    private static Jump _jump;

    internal static void Clear() => _jump = null;

    internal static void Begin(string scene, string id, ElderBrotherBehaviour owner,
        ElderBrotherBehaviour.ELDER_BROTHER_ATTACKS action, bool host)
    {
        if (scene != Protocol.WardenScene || id != Protocol.WardenBossId)
            return;
        _jump = action == ElderBrotherBehaviour.ELDER_BROTHER_ATTACKS.JUMP && owner.jumpAttack != null
            ? new Jump { Owner = owner, Host = host, Expires = Time.time + 1.5f }
            : null;
    }

    private static bool Active(Jump jump) =>
        jump != null && jump == _jump && jump.Owner != null && jump.Owner.ElderBrother != null &&
        !jump.Owner.ElderBrother.Dead && Core.LevelManager?.currentLevel?.LevelName == Protocol.WardenScene &&
        Main.Multiplayer?.NetworkManager?.IsConnected == true && Time.time <= jump.Expires;

    // Native prediction happens AFTER the wind-up. Capture the final result,
    // including the remote-player targeting patch, before the native jumpOffset.
    [HarmonyPostfix]
    [HarmonyPatch(typeof(ElderBrotherBehaviour), "GetTargetPredictedPos")]
    private static void Capture(ElderBrotherBehaviour __instance, Vector3 __result)
    {
        var jump = _jump;
        if (!Active(jump) || !jump.Host || jump.Owner != __instance || jump.HasAim)
            return;
        jump.HasAim = true;
        Main.Multiplayer.NetworkManager.SendWardenAim(__instance.transform.position, __result);
    }

    internal static void Receive(Vector3 origin, Vector3 aim)
    {
        var jump = _jump;
        if (!Active(jump) || jump.Host || jump.HasAim || jump.InFlight || jump.Landed)
            return;
        // Reject non-finite coordinates and points outside this encounter.
        if (!((origin - jump.Owner.transform.position).sqrMagnitude < 64f * 64f) ||
            !((aim - origin).sqrMagnitude < 64f * 64f))
            return;
        jump.Origin = origin;
        jump.Aim = aim;
        jump.HasAim = true;
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(ElderBrotherBehaviour), "JumpAttackCoroutine")]
    private static void Prepare(ElderBrotherBehaviour __instance, ref IEnumerator __result)
    {
        if (Active(_jump) && !_jump.Host && _jump.Owner == __instance && __result != null)
            __result = WaitForAim(__result, _jump);
    }

    private static IEnumerator WaitForAim(IEnumerator native, Jump jump)
    {
        // Keep the original preparation, curve, hit windows, landing and VFX.
        try
        {
            if (!native.MoveNext()) yield break;
            yield return native.Current;
            float until = Time.unscaledTime + 0.2f;
            while (Active(jump) && !jump.HasAim && Time.unscaledTime < until)
                yield return null;
            if (_jump != jump || jump.Owner == null || jump.Owner.ElderBrother == null ||
                jump.Owner.ElderBrother.Dead) yield break;
            if (!jump.HasAim || !Active(jump))
            {
                Clear();
#if COOP_DEBUG_TOOLS
                ModLog.Warn("[CoopWarden] Missing aim after wind-up, using normal pose recovery");
#endif
            }
            while (native.MoveNext()) yield return native.Current;
        }
        finally { (native as System.IDisposable)?.Dispose(); }
    }

    internal static bool TryTakeOff(ElderBrotherBehaviour owner, out Vector3 aim)
    {
        aim = default;
        var jump = _jump;
        if (!Active(jump) || jump.Host || jump.Owner != owner || !jump.HasAim ||
            jump.InFlight || jump.Landed || owner.jumpAttack == null)
            return false;
        owner.transform.position = jump.Origin;
        aim = jump.Aim;
        jump.InFlight = true;
        jump.Expires = Time.time + Mathf.Max(0f, owner.jumpAttack.moveSeconds) + 0.35f;
#if COOP_DEBUG_TOOLS
        ModLog.Info($"[CoopWarden] Native takeoff origin={jump.Origin} aim={aim}");
#endif
        return true;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(ElderBrotherBehaviour), "OnJumpLanded")]
    private static void Land(ElderBrotherBehaviour __instance)
    {
        var jump = _jump;
        if (!Active(jump) || jump.Host || jump.Owner != __instance || !jump.InFlight)
            return;
        jump.InFlight = false;
        jump.Landed = true;
        jump.LandedAt = Time.unscaledTime;
        jump.Expires = Time.time + 0.3f;
#if COOP_DEBUG_TOOLS
        ModLog.Info($"[CoopWarden] Native landing position={__instance.transform.position}");
#endif
    }

    internal static bool OwnsPose(ElderBrother boss, float receivedAt)
    {
        var jump = _jump;
        if (!Active(jump) || jump.Host || jump.Owner.ElderBrother != boss)
            return false;
        // During the wind-up the first airborne packet can overtake the aim.
        // After landing, never rewind to a cached airborne pose.
        if (!jump.Landed || receivedAt <= jump.LandedAt + BossSyncManager.StateSendInterval)
            return true;
        Clear();
        return false;
    }
}
