using Framework.FrameworkCore;
using Framework.Managers;
using Gameplay.GameControllers.AnimationBehaviours.Effects.Player;
using Gameplay.GameControllers.Effects.Player.Dust;
using Gameplay.GameControllers.Entities.Audio;
using Blasphemous.Multiplayer.Client.Audio;
using HarmonyLib;
using System.Globalization;
using System.Reflection;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players
{
    [HarmonyPatch(typeof(WallClimbDust), nameof(WallClimbDust.TriggerDust))]
    internal sealed class WallContactVisual : MonoBehaviour
    {
        internal const string EventPrefix = "coop/wall/contact/";
        private static readonly FieldInfo Prefab = AccessTools.Field(typeof(WallClimbDust), "WallClimbDustPrefab");
        private static readonly FieldInfo WallWood = AccessTools.Field(typeof(EntityAudio), "WallWoodValue");
        private static readonly FieldInfo WallStone = AccessTools.Field(typeof(EntityAudio), "WallStoneValue");

        private static void Postfix(WallClimbDust __instance)
        {
            var multiplayer = Main.Multiplayer;
            var local = Core.Logic?.Penitent;
            if (multiplayer?.NetworkManager.IsConnected != true || local == null || __instance.EntityOwner != local)
                return;

            Vector3 point = local.transform.position;
            float wood = WallWood?.GetValue(local.Audio) is float woodValue ? woodValue : 0f;
            float stone = WallStone?.GetValue(local.Audio) is float stoneValue ? stoneValue : 0f;
            multiplayer.PlayerAudioSyncManager.Send(EventPrefix + string.Format(CultureInfo.InvariantCulture,
                "{0:R}/{1:R}/{2:R}/{3}/{4:R}/{5:R}", point.x, point.y, point.z,
                local.Status.Orientation == EntityOrientation.Left ? "1" : "0", wood, stone));
        }

        internal static void Play(string message)
        {
            string[] parts = message.Substring(EventPrefix.Length).Split('/');
            if (parts.Length != 6 || (parts[3] != "0" && parts[3] != "1") ||
                !InteractableSoundSync.TryNumber(parts[0], out float x) ||
                !InteractableSoundSync.TryNumber(parts[1], out float y) ||
                !InteractableSoundSync.TryNumber(parts[2], out float z) ||
                !InteractableSoundSync.TryNumber(parts[4], out float wood) ||
                !InteractableSoundSync.TryNumber(parts[5], out float stone))
                return;

            var point = new Vector3(x, y, z);
            var sound = Core.Audio.CreateCatalogEvent("PenitentStickToWall", point);
            if (sound.isValid())
            {
                sound.setParameterValue("Wood", Mathf.Clamp01(wood));
                sound.setParameterValue("Stone", wood <= 0f && stone <= 0f ? 1f : Mathf.Clamp01(stone));
                PlayerAudioSyncManager.PlaySpatialOneShot(sound, point);
            }

            var dust = Core.Logic?.Penitent?.GetComponentInChildren<WallClimbDust>();
            var prefab = dust != null ? Prefab?.GetValue(dust) as GameObject : null;
            var source = prefab != null ? prefab.GetComponentInChildren<Animator>(true) : null;
            bool flipped = parts[3] == "1";
            PlayDust(source, point, flipped);
            var local = Core.Logic?.Penitent;
            if (dust == null || local == null || dust.WallClimbDustAnimators == null)
                return;
            foreach (Animator extra in dust.WallClimbDustAnimators)
                if (extra != null && extra != source)
                    PlayDust(extra, point + extra.transform.position - local.transform.position, flipped);
        }

        private static void PlayDust(Animator source, Vector3 point, bool flipped)
        {
            if (source == null || source.runtimeAnimatorController == null)
                return;

            var visual = new GameObject("Remote wall contact dust");
            visual.SetActive(false);
            visual.transform.position = point;
            visual.transform.rotation = source.transform.rotation;
            visual.transform.localScale = source.transform.lossyScale;
            RemoteCherubRespawn.CopySprites(source.transform, visual.transform, flipped);
            foreach (var renderer in visual.GetComponentsInChildren<SpriteRenderer>(true))
                renderer.enabled = true;
            visual.AddComponent<WallContactVisual>();
            var animator = visual.AddComponent<Animator>();
            animator.runtimeAnimatorController = source.runtimeAnimatorController;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            animator.fireEvents = false;
            visual.SetActive(true);
            int state = Animator.StringToHash("Base Layer.WallClimbEffect");
            if (!animator.HasState(0, state))
                state = Animator.StringToHash("WallClimbEffect");
            if (animator.HasState(0, state))
                animator.Play(state, 0, 0f);
            animator.Update(0f);
            Destroy(visual, 2f);
        }
    }

    [HarmonyPatch(typeof(WallClimbDustBehaviour))]
    internal static class RemoteWallDustLifecycle
    {
        [HarmonyPrefix]
        [HarmonyPatch("OnStateEnter")]
        private static bool Enter(Animator animator) => animator.GetComponent<WallContactVisual>() == null;

        [HarmonyPrefix]
        [HarmonyPatch("OnStateExit")]
        private static bool Leave(Animator animator)
        {
            if (animator.GetComponent<WallContactVisual>() == null)
                return true;

            Object.Destroy(animator.gameObject);
            return false;
        }
    }
}

