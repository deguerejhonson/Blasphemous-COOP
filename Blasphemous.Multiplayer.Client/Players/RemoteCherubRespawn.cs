using Blasphemous.ModdingAPI;
using FMOD.Studio;
using Framework.Managers;
using Gameplay.GameControllers.AnimationBehaviours.Effects.Player;
using Gameplay.GameControllers.Penitent;
using Gameplay.GameControllers.Penitent.Spawn;
using HarmonyLib;
using System.Reflection;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players
{
    internal sealed class RemoteCherubRespawn : MonoBehaviour
    {
        internal const string EventPrefix = "coop/respawn/cherubs/";
        private static readonly FieldInfo PrefabField = AccessTools.Field(typeof(Penitent), "Cherubs");
        private OtherPlayerScript player;
        private EventInstance sound;

        internal static void Play(OtherPlayerScript player, bool flip)
        {
            var local = Core.Logic?.Penitent;
            var prefab = local != null ? PrefabField?.GetValue(local) as GameObject : null;
            var sourceAnimator = prefab != null ? prefab.GetComponent<Animator>() : null;
            if (sourceAnimator == null || sourceAnimator.runtimeAnimatorController == null)
            {
                ModLog.Warn("[CoopRespawn] Cherub respawn visuals are unavailable");
                return;
            }

            var previous = player.GetComponentInChildren<RemoteCherubRespawn>();
            if (previous != null)
                previous.Finish();

            // Copy only the rendering hierarchy. The original CherubRespawn
            // component controls the local player and subscribes to scene events.
            var visual = new GameObject("Remote Cherub Respawn");
            visual.SetActive(false);
            visual.transform.SetParent(player.transform, false);
            visual.transform.localScale = prefab.transform.localScale;
            CopySprites(prefab.transform, visual.transform, flip);
            var animator = visual.AddComponent<Animator>();
            animator.runtimeAnimatorController = sourceAnimator.runtimeAnimatorController;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;

            var effect = visual.AddComponent<RemoteCherubRespawn>();
            Object.Destroy(visual, 12f);
            visual.SetActive(true);
            effect.player = player;
            player.SuppressBodyForInteractionVisual();
            animator.SetTrigger("APPEAR");

            var original = prefab.GetComponent<CherubRespawn>();
            string key = original != null ? original.CherubRespawnFx : null;
            if (Core.Audio != null && !string.IsNullOrEmpty(key))
            {
                effect.sound = Core.Audio.CreateEvent(key, visual.transform.position);
                if (effect.sound.isValid())
                {
                    Audio.PlayerAudioSyncManager.ApplySpatialAudio(effect.sound, visual.transform.position);
                    effect.sound.start();
                }
            }
        }

        internal static void CopySprites(Transform source, Transform target, bool flip)
        {
            var template = source.GetComponent<SpriteRenderer>();
            if (template != null)
            {
                var sprite = target.gameObject.AddComponent<SpriteRenderer>();
                sprite.sharedMaterial = template.sharedMaterial;
                sprite.sprite = template.sprite;
                sprite.color = template.color;
                sprite.sortingLayerID = template.sortingLayerID;
                sprite.sortingOrder = template.sortingOrder;
                sprite.flipX = flip;
                sprite.enabled = template.enabled;
            }

            for (int i = 0; i < source.childCount; i++)
            {
                Transform child = source.GetChild(i);
                var copy = new GameObject(child.name);
                copy.transform.SetParent(target, false);
                copy.transform.localPosition = child.localPosition;
                copy.transform.localRotation = child.localRotation;
                copy.transform.localScale = child.localScale;
                CopySprites(child, copy.transform, flip);
                copy.SetActive(child.gameObject.activeSelf);
            }
        }

        internal void Finish()
        {
            RestorePlayer();
            Object.Destroy(gameObject);
        }

        private void LateUpdate() => Audio.PlayerAudioSyncManager.ApplySpatialAudio(sound, transform.position);

        private void OnDisable() => RestorePlayer();

        private void RestorePlayer()
        {
            if (player != null)
                player.ReleaseBodyFromInteractionVisual();
            player = null;

            if (!sound.isValid())
                return;
            sound.stop(FMOD.Studio.STOP_MODE.ALLOWFADEOUT);
            sound.release();
            sound = default;
        }
    }

    [HarmonyPatch(typeof(CherubRespawn), "PlayRespawnSound")]
    internal static class CherubRespawnSendPatch
    {
        private static readonly FieldInfo RootRenderer =
            AccessTools.Field(typeof(CherubRespawn), "_rootRenderer");

        private static void Postfix(CherubRespawn __instance)
        {
            var multiplayer = Main.Multiplayer;
            if (multiplayer?.NetworkManager.IsConnected != true)
                return;

            var sprite = RootRenderer?.GetValue(__instance) as SpriteRenderer;
            if (sprite != null)
                multiplayer.PlayerAudioSyncManager.Send(RemoteCherubRespawn.EventPrefix + (sprite.flipX ? "1" : "0"));
        }
    }

    [HarmonyPatch(typeof(CherubRespawnAnimationBehaviour), "OnStateUpdate")]
    internal static class RemoteCherubRespawnAnimationUpdatePatch
    {
        private static bool Prefix(Animator animator) =>
            animator.GetComponent<RemoteCherubRespawn>() == null;
    }

    [HarmonyPatch(typeof(CherubRespawnAnimationBehaviour), "OnStateExit")]
    internal static class RemoteCherubRespawnAnimationExitPatch
    {
        private static bool Prefix(Animator animator)
        {
            var effect = animator.GetComponent<RemoteCherubRespawn>();
            if (effect == null)
                return true;

            effect.Finish();
            return false;
        }
    }
}
