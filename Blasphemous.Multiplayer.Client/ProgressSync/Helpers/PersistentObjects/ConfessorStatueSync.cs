using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Client.Audio;
using Framework.Managers;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using System;
using System.Collections;
using System.Globalization;
using Tools.Level.Actionables;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects
{
    [HarmonyPatch(typeof(PersistentBreakableObject), nameof(PersistentBreakableObject.Damage))]
    internal static class ConfessorStatueSync
    {
        internal const string EventPrefix = "coop/confessor/statue/";
        private static readonly AccessTools.FieldRef<PersistentBreakableObject, float> Health =
            AccessTools.FieldRefAccess<PersistentBreakableObject, float>("health");
        private static readonly AccessTools.FieldRef<PersistentBreakableObject, bool> Destroyed =
            AccessTools.FieldRefAccess<PersistentBreakableObject, bool>("destroyed");
        private static readonly System.Reflection.MethodInfo HitReaction = AccessTools.Method(typeof(PersistentBreakableObject), "HitReaction");
        private static readonly System.Reflection.MethodInfo SendHealth = AccessTools.Method(typeof(PersistentBreakableObject), "SendHealthToAnimator");
        private static readonly System.Reflection.MethodInfo SetDestroyedState = AccessTools.Method(typeof(PersistentBreakableObject), "SetDestroyedState");
        private static readonly System.Reflection.FieldInfo HitSound = AccessTools.Field(typeof(PersistentBreakableObject), "hitFxSound");
        private static readonly System.Reflection.FieldInfo Collider = AccessTools.Field(typeof(PersistentBreakableObject), "wallCollider");
        private static readonly System.Reflection.FieldInfo DirectionLock = AccessTools.Field(typeof(PersistentBreakableObject), "breakableFrom");
        private static readonly System.Reflection.FieldInfo DestructionTargets = AccessTools.Field(typeof(PersistentBreakableObject), "OnDestroy");

        private static void Prefix(float ___health, out float __state) => __state = ___health;

        private static void Postfix(PersistentBreakableObject __instance, float ___health, float __state)
        {
            var multiplayer = Main.Multiplayer;
            if (multiplayer?.NetworkManager.IsConnected != true || multiplayer.ProgressManager.CurrentlyUpdatingProgress ||
                ___health <= 0f || ___health >= __state || !TryFindFlag(__instance, out string flag))
                return;

            multiplayer.PlayerAudioSyncManager.Send(EventPrefix + flag + "/" + ___health.ToString("R", CultureInfo.InvariantCulture));
        }

        internal static bool IsDestroyedFlag(string flag) =>
            flag != null && flag.Length == "CONFESSOR_1_DESTROYED".Length &&
            flag.StartsWith("CONFESSOR_", StringComparison.Ordinal) &&
            flag[10] >= '1' && flag[10] <= '7' &&
            flag.EndsWith("_DESTROYED", StringComparison.Ordinal);

        internal static void ApplyDestroyedFlag(string flag, bool animate)
        {
            var statue = FindStatue(flag);
            if (statue == null || Destroyed(statue))
                return;

            if (!animate)
            {
                Destroyed(statue) = true;
                Health(statue) = 0f;
                SendHealth?.Invoke(statue, null);
                FinishBreak(statue);
                return;
            }

            var direction = DirectionLock.GetValue(statue);
            try
            {
                DirectionLock.SetValue(statue, Enum.ToObject(DirectionLock.FieldType, 0));
                Health(statue) = 1f;
                statue.Damage(new Hit { DamageAmount = 1f });
            }
            finally
            {
                DirectionLock.SetValue(statue, direction);
            }
        }

        internal static void RestoreOnEntry() =>
            Main.Instance.StartCoroutine(RestoreWhenReady(Core.LevelManager?.currentLevel));

        private static IEnumerator RestoreWhenReady(object level)
        {
            yield return null;
            while (Core.UI?.Fade?.IsActive == true && ReferenceEquals(Core.LevelManager?.currentLevel, level))
                yield return null;
            if (!ReferenceEquals(Core.LevelManager?.currentLevel, level) ||
                Main.Multiplayer?.NetworkManager.IsConnected != true)
                yield break;

            for (int i = 1; i <= 7; i++)
            {
                string flag = "CONFESSOR_" + i + "_DESTROYED";
                if (Core.Events.GetFlag(flag))
                    ApplyDestroyedFlag(flag, false);
            }
        }

        internal static void PlayHit(string message)
        {
            string[] parts = message.Substring(EventPrefix.Length).Split('/');
            if (parts.Length != 2 || !IsDestroyedFlag(parts[0]) ||
                !InteractableSoundSync.TryNumber(parts[1], out float health) || health <= 0f)
                return;

            var statue = FindStatue(parts[0]);
            if (statue == null || Destroyed(statue) || health >= Health(statue))
                return;

            Health(statue) = health;
            HitReaction?.Invoke(statue, null);
            SendHealth?.Invoke(statue, null);
            string sound = HitSound?.GetValue(statue) as string;
            if (!string.IsNullOrEmpty(sound))
                PlayerAudioSyncManager.PlaySpatialKey(sound, statue.transform.position);
        }

        private static void FinishBreak(PersistentBreakableObject statue)
        {
            SetDestroyedState?.Invoke(statue, null);
            var collider = Collider?.GetValue(statue) as Collider2D;
            if (collider != null)
                collider.enabled = false;
        }

        private static bool TryFindFlag(PersistentBreakableObject statue, out string flag)
        {
            foreach (var fsm in UnityEngine.Object.FindObjectsOfType<PlayMakerFSM>())
            {
                string value = GetFlag(fsm);
                if (IsDestroyedFlag(value) && FindStatue(value) == statue)
                {
                    flag = value;
                    return true;
                }
            }
            flag = null;
            return false;
        }

        private static PersistentBreakableObject FindStatue(string flag)
        {
            PersistentBreakableObject nearest = null;
            float best = 64f;
            var statues = UnityEngine.Object.FindObjectsOfType<PersistentBreakableObject>();
            if (statues.Length == 0)
                return null;

            foreach (var fsm in UnityEngine.Object.FindObjectsOfType<PlayMakerFSM>())
            {
                if (GetFlag(fsm) != flag)
                    continue;

                foreach (var statue in statues)
                {
                    if (statue.animator == null || fsm.gameObject.scene != statue.gameObject.scene)
                        continue;
                    if (DestructionTargets?.GetValue(statue) is GameObject[] targets &&
                        Array.Exists(targets, target => target != null &&
                            (fsm.transform.IsChildOf(target.transform) || target.transform.IsChildOf(fsm.transform))))
                        return statue;

                    if (fsm.transform.IsChildOf(statue.transform) || statue.transform.IsChildOf(fsm.transform))
                    {
                        nearest = statue;
                        best = 0f;
                        continue;
                    }

                    float distance = (fsm.transform.position - statue.transform.position).sqrMagnitude;
                    if (distance < best)
                    {
                        best = distance;
                        nearest = statue;
                    }
                }
            }
            return nearest;
        }

        private static string GetFlag(PlayMakerFSM fsm) =>
            fsm.FsmVariables?.FindFsmString("ConfessorFlag")?.Value;
    }
}

