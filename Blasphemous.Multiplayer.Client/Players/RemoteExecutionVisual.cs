using Blasphemous.Multiplayer.Client.Audio;
using FMOD.Studio;
using Framework.Managers;
using Gameplay.GameControllers.Combat;
using HarmonyLib;
using System;
using System.Globalization;
using System.Reflection;
using Tools.Level.Interactables;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players
{
    [HarmonyPatch(typeof(Execution), "ShowPlayer")]
    internal sealed class RemoteExecutionVisual : MonoBehaviour
    {
        internal const string EventPrefix = "coop/execution/";
        private static readonly FieldInfo InteractorAnimator =
            AccessTools.Field(typeof(Tools.Level.Interactable), "interactorAnimator");
        private OtherPlayerScript player;
        private EventInstance sound;

        private static void Postfix(Execution __instance, bool __0, bool ___PlayOnUse, float ___soundDelay)
        {
            var multiplayer = Main.Multiplayer;
            if (multiplayer?.NetworkManager.IsConnected != true || !IsLocalExecution(__instance))
                return;

            if (__0)
            {
                Send("finish");
                return;
            }

            var animator = InteractorAnimator?.GetValue(__instance) as Animator;
            var controller = animator != null ? animator.runtimeAnimatorController : null;
            if (controller != null)
            {
                var renderer = animator.GetComponentInChildren<SpriteRenderer>(true);
                Vector3 point = animator.transform.position;
                Send(string.Format(CultureInfo.InvariantCulture, "start/{0:R}/{1:R}/{2:R}/{3}/{4}",
                    point.x, point.y, point.z, renderer != null && renderer.flipX ? "1" : "0", controller.name));
            }

            if (___PlayOnUse)
                InteractableSoundSync.Send(__instance.ActivationSound, ___soundDelay, __instance.transform.position, false);
        }

        internal static bool IsLocalExecution(Execution execution) =>
            execution != null && execution.Penitent != null &&
            execution.Penitent == Core.Logic?.Penitent && execution.ExecutedEntity != null;

        internal static void Send(string message)
        {
            var multiplayer = Main.Multiplayer;
            if (multiplayer?.NetworkManager.IsConnected == true)
                multiplayer.PlayerAudioSyncManager.Send(EventPrefix + message);
        }

        internal static void Play(OtherPlayerScript player, string message)
        {
            string[] parts = message.Substring(EventPrefix.Length).Split(new[] { '/' }, 6);
            var previous = player.GetComponentInChildren<RemoteExecutionVisual>();
            switch (parts[0])
            {
                case "finish":
                    if (previous != null)
                        previous.Finish();
                    return;
                case "sound":
                    if (previous != null && parts.Length >= 2)
                        previous.PlaySound(message.Substring(EventPrefix.Length + "sound/".Length));
                    else if (parts.Length >= 2)
                        InteractableSoundSync.Play(message.Substring(EventPrefix.Length + "sound/".Length),
                            player.transform.position, false);
                    return;
                case "hit":
                    if (previous != null && previous.sound.isValid() && parts.Length == 2 &&
                        InteractableSoundSync.TryNumber(parts[1], out float hits))
                        previous.sound.setParameterValue("Hits", hits);
                    return;
                case "release":
                    if (previous != null)
                        previous.ReleaseSound();
                    return;
                case "start":
                    break;
                default:
                    return;
            }

            if (parts.Length != 6 || (parts[4] != "0" && parts[4] != "1") ||
                !InteractableSoundSync.TryNumber(parts[1], out float x) ||
                !InteractableSoundSync.TryNumber(parts[2], out float y) ||
                !InteractableSoundSync.TryNumber(parts[3], out float z))
                return;

            Animator source = FindAnimator(parts[5]);
            if (source == null)
                return;
            if (previous != null)
                previous.Finish();

            var visual = new GameObject("Remote execution");
            visual.SetActive(false);
            visual.transform.SetParent(player.transform, false);
            visual.transform.position = new Vector3(x, y, z);
            visual.transform.localScale = source.transform.lossyScale;
            RemoteCherubRespawn.CopySprites(source.transform, visual.transform, parts[4] == "1");

            var effect = visual.AddComponent<RemoteExecutionVisual>();
            var animator = visual.AddComponent<Animator>();
            animator.runtimeAnimatorController = source.runtimeAnimatorController;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            animator.fireEvents = false;
            effect.player = player;
            player.SuppressBodyForInteractionVisual();
            visual.SetActive(true);
            animator.SetTrigger("USED");
            Destroy(visual, 20f);
        }

        private static Animator FindAnimator(string controller)
        {
            foreach (var execution in Resources.FindObjectsOfTypeAll<EntityExecution>())
            {
                var prefab = execution.ExecutionPrefab;
                var interaction = prefab != null ? prefab.GetComponentInChildren<Execution>(true) : null;
                var animator = interaction != null ? InteractorAnimator?.GetValue(interaction) as Animator : null;
                if (animator != null && animator.runtimeAnimatorController?.name == controller)
                    return animator;
            }
            return null;
        }

        private void PlaySound(string key)
        {
            ReleaseSound();
            var audio = Core.Audio;
            if (audio == null || string.IsNullOrEmpty(key))
                return;
            sound = audio.CreateEvent(key, transform.position);
            if (sound.isValid())
            {
                PlayerAudioSyncManager.ApplySpatialAudio(sound, transform.position);
                sound.start();
            }
        }

        private void ReleaseSound()
        {
            if (sound.isValid())
                sound.release();
            sound = default;
        }

        private void Finish()
        {
            Release();
            gameObject.SetActive(false);
            Destroy(gameObject);
        }

        private void OnDestroy() => Release();

        private void Release()
        {
            ReleaseSound();
            if (player != null)
                player.ReleaseBodyFromInteractionVisual();
            player = null;
        }
    }

    [HarmonyPatch(typeof(Execution), "InteractionEnd")]
    internal static class ExecutionVisualEndPatch
    {
        private static void Postfix(Execution __instance)
        {
            if (RemoteExecutionVisual.IsLocalExecution(__instance))
                RemoteExecutionVisual.Send("finish");
        }
    }

    [HarmonyPatch(typeof(ExecutionAnimationEvents))]
    internal static class ExecutionAudioRelay
    {
        [HarmonyPostfix]
        [HarmonyPatch("PlayExecutionSound")]
        private static void Play(Execution ____execution, EventInstance ____executionSound)
        {
            if (RemoteExecutionVisual.IsLocalExecution(____execution) && ____executionSound.isValid())
                RemoteExecutionVisual.Send("sound/" + ____execution.ActivationSound);
        }

        [HarmonyPostfix]
        [HarmonyPatch("UpdateExecutionSoundEventParam")]
        private static void UpdateHits(Execution ____execution, float __0)
        {
            if (RemoteExecutionVisual.IsLocalExecution(____execution))
                RemoteExecutionVisual.Send("hit/" + __0.ToString("R", CultureInfo.InvariantCulture));
        }

        [HarmonyPostfix]
        [HarmonyPatch("StopExecutionSound")]
        private static void Stop(Execution ____execution)
        {
            if (RemoteExecutionVisual.IsLocalExecution(____execution))
                RemoteExecutionVisual.Send("release");
        }
    }
}

