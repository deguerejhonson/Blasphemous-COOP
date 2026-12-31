using Blasphemous.ModdingAPI;
using Framework.Managers;
using Gameplay.GameControllers.AnimationBehaviours.Player.Hurt;
using Gameplay.GameControllers.Penitent.Abilities;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players;

[HarmonyPatch]
internal static class WallJumpRecovery
{
    private const string LogicLock = "PLAYER_LOGIC";
    private static readonly int StickFlag = Animator.StringToHash("STICK_ON_WALL");
    private static WallJump _wallLock;
    private static WallJump _disabledByHit;

    // The remote body uses the real Player controller. This behaviour otherwise
    // writes to Core.Input on both entry and exit, even on the other player's PC.
    [HarmonyPrefix]
    [HarmonyPatch(typeof(SheathedToIdleBehaviour), "OnStateEnter")]
    private static bool EnterSheathed(Animator animator) =>
        animator.GetComponent<RemotePenitentAnimationEvents>() == null;

    [HarmonyPrefix]
    [HarmonyPatch(typeof(SheathedToIdleBehaviour), "OnStateExit")]
    private static bool ExitSheathed(Animator animator) =>
        animator.GetComponent<RemotePenitentAnimationEvents>() == null;

    // Stick sets PLAYER_LOGIC every frame. Detach and UnHang clear it. Any later
    // writer of that same key supersedes the wall, including another local action.
    [HarmonyPostfix]
    [HarmonyPatch(typeof(WallJump), "Stick")]
    private static void OnStick(WallJump __instance)
    {
        if (Main.Multiplayer?.NetworkManager?.IsConnected == true && __instance.EntityOwner == Core.Logic?.Penitent)
            _wallLock = __instance;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(InputManager), nameof(InputManager.SetBlocker))]
    private static void BeforeBlockerChange(string __0)
    {
        if (__0 == LogicLock)
            _wallLock = null;
    }

    // AirHurt can disable WallJump until GroundingOver. Only track a transition
    // caused by this specific behaviour, never a trait disabled before the hit.
    [HarmonyPrefix]
    [HarmonyPatch(typeof(AirHurtBehaviour), "OnStateEnter")]
    private static void BeforeAirHurt(Animator animator, out WallJump __state)
    {
        __state = null;
        if (Main.Multiplayer?.NetworkManager?.IsConnected != true ||
            animator != Core.Logic?.Penitent?.Animator || !animator.GetBool(StickFlag))
            return;

        var wall = Core.Logic.Penitent.GetComponentInChildren<WallJump>();
        if (wall != null && wall.enabled)
            __state = wall;
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(AirHurtBehaviour), "OnStateEnter")]
    private static void AfterAirHurt(WallJump __state)
    {
        if (__state != null && !__state.enabled)
            _disabledByHit = __state;
    }

#if COOP_DEBUG_TOOLS
    internal static void LogRest(bool local)
    {
        var player = Core.Logic?.Penitent;
        if (player == null || player.Animator == null || Core.Input == null)
            return;
        var wall = player.GetComponentInChildren<WallJump>(true);
        var locks = AccessTools.Field(typeof(InputManager), "inputBlockers")?.GetValue(Core.Input)
            as System.Collections.Generic.List<string>;
        string names = locks == null ? "unknown" : string.Join(",", locks.ToArray());
        ModLog.Info($"[CoopWall] restLocal={local} room={Core.LevelManager?.currentLevel?.LevelName} " +
            $"enabled={wall?.enabled} distance={wall?.Distance} grounded={player.Status.IsGrounded} " +
            $"stick={player.Animator.GetBool(StickFlag)} wallLock={_wallLock != null} " +
            $"blocked={Core.Input.InputBlocked} locks=[{names}] menu={RemotePlayerHud.IsMenuOpen}");
    }
#endif

    internal static void Clear()
    {
        _wallLock = null;
        _disabledByHit = null;
    }

    internal static void CheckLanding()
    {
        if (ReferenceEquals(_wallLock, null) && ReferenceEquals(_disabledByHit, null))
            return;

        var player = Core.Logic?.Penitent;
        if (player == null || player.Dead || Main.Multiplayer?.NetworkManager?.IsConnected != true)
        {
            Clear();
            return;
        }

        if (_disabledByHit == null || _disabledByHit.enabled || _disabledByHit.EntityOwner != player)
            _disabledByHit = null;
        if (_wallLock == null || _wallLock.EntityOwner != player)
            _wallLock = null;

        var wall = _disabledByHit ?? _wallLock;
        // The mod's ANY query excludes PLAYER_LOGIC and keeps all other blockers.
        if (wall == null || !wall.gameObject.activeInHierarchy || (!wall.enabled && _disabledByHit == null) ||
            !player.Status.IsGrounded || player.Status.IsHurt || player.IsFallingStunt ||
            player.PlatformCharacterController?.isActiveAndEnabled != true || !player.PlatformCharacterController.IsGrounded ||
            Core.LevelManager?.InsideChangeLevel != false || Core.Input == null || Core.Input.HasBlocker("ANY") ||
            Core.UI?.Fade?.IsActive == true || RemotePlayerHud.IsMenuOpen)
            return;

        var animator = player.Animator;
        if (animator == null || !animator.isActiveAndEnabled || animator.IsInTransition(0))
            return;
        var state = animator.GetCurrentAnimatorStateInfo(0);
        if (!state.IsName("Idle") && !state.IsName("Run") && !state.IsName("Run Step"))
            return;

        bool restoreTrait = _disabledByHit != null;
        bool release = _wallLock == wall && Core.Input.HasBlocker(LogicLock);
        Clear();
        if (!restoreTrait && !release)
            return;

        if (restoreTrait)
            wall.enabled = true;
        animator.SetBool(StickFlag, false);
        if (release)
        {
            // ResetWallJumpStatus on ground can bypass the normal Detach path.
            wall.ToogleAbilities(true);
            Core.Input.SetBlocker(LogicLock, false);
        }
#if COOP_DEBUG_TOOLS
        ModLog.Info($"[CoopWall] room={Core.LevelManager.currentLevel?.LevelName} restoredTrait={restoreTrait} releasedWallLock={release}");
#endif
    }
}
