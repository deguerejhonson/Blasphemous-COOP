using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.Data;
using Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects;
using Framework.Managers;
using Gameplay.GameControllers.Penitent.Abilities;
using Gameplay.GameControllers.Penitent.Audio;
using HarmonyLib;
using UnityEngine;


namespace Blasphemous.Multiplayer.Client.Players
{
    [HarmonyPatch(typeof(GrabLadder), "TopLadderReposition")]
    internal static class LadderTopSyncPatch
    {
        private static void Postfix()
        {
            if (Main.Multiplayer?.NetworkManager?.IsConnected == true)
                Main.Multiplayer.PlayerAudioSyncManager.Send("coop/ladder/top");
        }
    }

    [HarmonyPatch(typeof(PenitentAudio), "SlidingLadder")]
    internal static class LadderSlideStartSyncPatch
    {
        private static void Postfix() => Main.Multiplayer?.MainPlayerManager?.SetLadderSliding(true);
    }

    [HarmonyPatch(typeof(PenitentAudio), "StopSlidingLadder")]
    internal static class LadderSlideStopSyncPatch
    {
        private static void Postfix() => Main.Multiplayer?.MainPlayerManager?.SetLadderSliding(false);
    }

    public class MainPlayerManager
    {
        private Vector2 lastPosition;
        private byte lastAnimation;
        private bool lastDirection;
        private bool? lastLadderPaused;
        private bool ladderSliding;
        private int lastHealth = -1;
        private int lastColor = -1;
        private float nextVitalsUpdate;

        private void SendVitals()
        {
            var life = Core.Logic.Penitent.Stats.Life;
            if (life == null || life.Final <= 0f)
                return;

            float now = Time.realtimeSinceStartup;
            byte health = (byte)Mathf.RoundToInt(Mathf.Clamp01(life.MissingRatio) * 100f);
            byte color = PlayerNameColors.Preferred;
            if (health == lastHealth && color == lastColor && now < nextVitalsUpdate)
                return;

            Main.Multiplayer.NetworkManager.SendPlayerVitals(health, color);
            lastHealth = health;
            lastColor = color;
            nextVitalsUpdate = now + 1f;
        }

        internal static bool IsLadderClimb(string state) =>
            state == "ladder_going_up" || state == "ladder_going_down";
        internal static bool IsLadderTopTransition(string state) =>
            state == "grab_ladder_to_go_down" || state == "grab_ladder_to_go_up" || state == "release_ladder_to_floor_up";

        private byte pendingLedgeClimb = byte.MaxValue;

        private const string HangOnLedge = "Player_hangonledge";
        internal const string ClimbLedge = "Player_Climb_Edge";

        private readonly float positionCutoff = 0.03f;
        private float nextPositionRefresh;
        private readonly float totalTimeBeforeSendAnimation = 0.5f;
        private float currentTimeBeforeSendAnimation = 0;

        public void Update()
        {
            if (Main.Multiplayer.NetworkManager.IsConnected && Core.Logic.Penitent != null)
            {
                RemotePlayerHitboxSync.SendLocal();
                SendVitals();
                Vector2 newPosition = CurrentPosition;
                Main.Multiplayer.MapManager.ReportLocalCell(newPosition);
                byte newAnimation = WorldMovementSync.IsCarriedPassenger ? (byte)0 : CurrentAnimation;
                if (pendingLedgeClimb != byte.MaxValue)
                {
                    Main.Multiplayer.NetworkManager.SendPosition(newPosition, pendingLedgeClimb);
                    lastPosition = newPosition;
                    lastAnimation = pendingLedgeClimb;
                    pendingLedgeClimb = byte.MaxValue;

                    // During a transition the current state can still be the hanging pose.
                    if (newAnimation < AnimationStates.animations.Length &&
                        AnimationStates.animations[newAnimation].name == HangOnLedge)
                        newAnimation = lastAnimation;
                }

                if (newAnimation != lastAnimation && currentTimeBeforeSendAnimation <= 0 &&
                    newAnimation < AnimationStates.animations.Length &&
                    IsLadderTopTransition(AnimationStates.animations[newAnimation].name))
                {
                    Main.Multiplayer.NetworkManager.SendPosition(newPosition, newAnimation);
                    lastPosition = newPosition;
                    lastAnimation = newAnimation;
                }

                // Recover a lost final motion sample even when the player has stopped.
                if (Time.realtimeSinceStartup >= nextPositionRefresh || Mathf.Abs(newPosition.x - lastPosition.x) > positionCutoff || Mathf.Abs(newPosition.y - lastPosition.y) > positionCutoff)
                {
                    nextPositionRefresh = Time.realtimeSinceStartup + 0.25f;
                    Main.Multiplayer.NetworkManager.SendPosition(newPosition);
                    lastPosition = newPosition;
                }

                // Check & send updated animation clip
                if (newAnimation != lastAnimation)
                {
                    // Don't send new animations right after a special animation
                    if (currentTimeBeforeSendAnimation <= 0 && newAnimation != 255)
                    {
                        Main.Multiplayer.NetworkManager.SendAnimation(newAnimation);
                    }
                    lastAnimation = newAnimation;
                }

                bool? ladderPaused = newAnimation < AnimationStates.animations.Length &&
                    IsLadderClimb(AnimationStates.animations[newAnimation].name)
                    ? Core.Logic.Penitent.Animator.speed <= 0f : (bool?)null;
                if (ladderPaused.HasValue && ladderPaused != lastLadderPaused)
                    Main.Multiplayer.PlayerAudioSyncManager.Send(ladderPaused.Value ? "coop/ladder/pause" : "coop/ladder/resume");
                lastLadderPaused = ladderPaused;

                // Check & send updated facing direction
                bool newDirection = CurrentDirection;
                if (newDirection != lastDirection)
                {
                    Main.Multiplayer.NetworkManager.SendDirection(newDirection);
                    lastDirection = newDirection;
                }
            }

            // Decrease frame counter for special animation delay
            if (currentTimeBeforeSendAnimation > 0)
                currentTimeBeforeSendAnimation -= Time.deltaTime;
        }

        // Sends the current position/animation/direction when first entering a scene or joining server
        public void SendAllLocationData()
        {
            RemotePlayerHitboxSync.ResetLocalState();
            pendingLedgeClimb = byte.MaxValue;
            Main.Multiplayer.MapManager.ResetLocalCell();
            lastLadderPaused = null;
            ladderSliding = false;
            Main.Multiplayer.NetworkManager.SendPosition(lastPosition = CurrentPosition, initial: true);
            Main.Multiplayer.NetworkManager.SendAnimation(lastAnimation = 0);
            Main.Multiplayer.NetworkManager.SendDirection(lastDirection = CurrentDirection);
            RemotePlayerHitboxSync.SendLocal(force: true);
        }

        internal void SetLadderSliding(bool sliding)
        {
            ladderSliding = sliding;
            SendLadderSlideStatus();
        }

        private void SendLadderSlideStatus() => Main.Multiplayer.PlayerAudioSyncManager.Send(
            ladderSliding ? "coop/ladder/slide-start" : "coop/ladder/slide-stop");

        internal void ResendLadderStatus()
        {
            if (lastLadderPaused.HasValue)
                Main.Multiplayer.PlayerAudioSyncManager.Send(lastLadderPaused.Value ? "coop/ladder/pause" : "coop/ladder/resume");
            if (ladderSliding)
                SendLadderSlideStatus();
        }

        public void UseSpecialAnimation(byte animation)
        {
            currentTimeBeforeSendAnimation = totalTimeBeforeSendAnimation;
            Main.Multiplayer.NetworkManager.SendAnimation(animation);
        }

        internal void BeginLedgeClimb(AnimatorStateInfo state)
        {
            if (state.IsName(ClimbLedge))
                pendingLedgeClimb = FindAnimation(state);
        }

        public void SendAttackAnimation(AnimatorStateInfo state)
        {
            if (currentTimeBeforeSendAnimation > 0 || !Main.Multiplayer.NetworkManager.IsConnected)
                return;

            byte animation = FindAnimation(state);
            if (animation == 255)
                return;

            Main.Multiplayer.NetworkManager.SendAnimation(animation);
            lastAnimation = animation;
        }

        private Vector2 CurrentPosition
        {
            get
            {
                return Core.Logic.Penitent.transform.position;
            }
        }

        private byte CurrentAnimation
        {
            get
            {
                byte animation = FindAnimation(Core.Logic.Penitent.Animator.GetCurrentAnimatorStateInfo(0));
                if (animation == 255)
                    ModLog.Error("Current animation doesn't exist!");
                return animation;
            }
        }

        private static byte FindAnimation(AnimatorStateInfo state)
        {
            for (byte i = 0; i < AnimationStates.animations.Length; i++)
            {
                if (state.IsName(AnimationStates.animations[i].name))
                    return i;
            }
            return 255;
        }

        private bool CurrentDirection
        {
            get
            {
                return Core.Logic.Penitent.SpriteRenderer.flipX;
            }
        }
    }
}
