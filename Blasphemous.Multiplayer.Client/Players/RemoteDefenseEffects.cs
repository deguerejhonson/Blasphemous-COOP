using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Framework.FrameworkCore;
using Gameplay.GameControllers.Entities;
using Framework.Managers;
using Gameplay.GameControllers.AnimationBehaviours.Effects.Player;
using Gameplay.GameControllers.Effects.Player.Dust;
using Gameplay.GameControllers.Penitent.Abilities;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players
{
    internal sealed class RemoteDefenseEffects : MonoBehaviour
    {
        internal const string EventPrefix = "coop/defense/";
        private ParticleSystem slideParticles;

        internal static void Send(string action, bool flipped = false)
        {
            var multiplayer = Main.Multiplayer;
            if (multiplayer?.NetworkManager.IsConnected == true)
                multiplayer.PlayerAudioSyncManager.Send(EventPrefix + action + (flipped ? "/left" : "/right"));
        }

        internal static void Play(OtherPlayerScript player, string message)
        {
            var local = Core.Logic?.Penitent;
            if (local == null)
                return;

            string action = message.Substring(EventPrefix.Length);
            if (action.StartsWith("riposte/", System.StringComparison.Ordinal))
            {
                string[] parts = action.Split('/');
                if (parts.Length != 4 || !InteractableSoundSync.TryNumber(parts[1], out float x) ||
                    !InteractableSoundSync.TryNumber(parts[2], out float y) ||
                    !InteractableSoundSync.TryNumber(parts[3], out float z))
                    return;

                var riposte = local.ActiveRiposte;
                var prefab = riposte != null ? riposte.RiposteEffectObject : null;
                var template = prefab != null ? prefab.GetComponent<SimpleVFX>() : null;
                if (template == null)
                    return;

                // Keep all six native animators without taking a slot from the local attack pool.
                var lightning = Instantiate(template, new Vector3(x, y, z), Quaternion.identity);
                Destroy(lightning.gameObject, Mathf.Max(1f, template.maxTTL + 0.5f));
                lightning.OnObjectReuse();
                return;
            }

            switch (action)
            {
                case "parry/left":
                case "parry/right":
                    var dust = local.GetComponentInChildren<ParryDust>(true);
                    if (dust != null)
                    {
                        var source = dust.ParryDustAnimator;
                        var offset = source != null ? source.transform.position - local.transform.position : Vector3.zero;
                        PlayAnimator(player, source, offset, message.EndsWith("/left", System.StringComparison.Ordinal), "ParryDust");
                    }
                    break;
                case "throwback/left":
                case "throwback/right":
                    var throwback = local.GetComponentInChildren<ThrowbackDust>(true)?.ThrowbackDustAnimator;
                    if (throwback != null)
                        PlayAnimator(player, throwback, throwback.transform.position - local.transform.position,
                            message.EndsWith("/left", System.StringComparison.Ordinal), null, throwback: true);
                    break;
                case "guard/left":
                case "guard/right":
                    var guard = local.GuardSlide;
                    var prefab = guard != null ? guard.GuardSlideImpactEffect : null;
                    if (prefab != null)
                        PlayAnimator(player, prefab.GetComponentInChildren<Animator>(true), Vector3.zero,
                            message.EndsWith("/left", System.StringComparison.Ordinal), null);
                    var effect = player.GetComponent<RemoteDefenseEffects>() ?? player.gameObject.AddComponent<RemoteDefenseEffects>();
                    effect.StartSlideParticles(local.ParticleSystem, player.VisualRoot);
                    break;
                case "stop/right":
                    var current = player.GetComponent<RemoteDefenseEffects>();
                    if (current != null && current.slideParticles != null)
                        current.slideParticles.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                    break;
            }
        }

        private static void PlayAnimator(OtherPlayerScript player, Animator source, Vector3 offset,
            bool flipped, string state, bool throwback = false)
        {
            if (source == null || source.runtimeAnimatorController == null)
                return;

            var visual = new GameObject("Remote defense effect");
            visual.SetActive(false);
            visual.transform.SetParent(player.VisualRoot != null ? player.VisualRoot : player.transform, false);
            visual.transform.localPosition = offset;
            visual.transform.localScale = source.transform.lossyScale;
            RemoteCherubRespawn.CopySprites(source.transform, visual.transform, flipped);
            visual.AddComponent<RemoteDefenseImpact>();
            var animator = visual.AddComponent<Animator>();
            animator.runtimeAnimatorController = source.runtimeAnimatorController;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            animator.fireEvents = false;
            ThrowbackDust nativeDust = null;
            if (throwback)
            {
                nativeDust = visual.AddComponent<ThrowbackDust>();
                nativeDust.ThrowbackDustAnimator = animator;
                // This visual has no native Entity. Its facing has already been set on the copied sprites.
                nativeDust.enabled = false;
            }
            visual.SetActive(true);
            if (nativeDust != null)
                nativeDust.TriggerThrowbackDust();
            else if (state != null)
                animator.Play(state, 0, 0f);
            Destroy(visual, 2f);
        }

        private void StartSlideParticles(ParticleSystem source, Transform visualRoot)
        {
            if (source == null)
                return;

            if (slideParticles == null)
            {
                // Clone only a standalone particle hierarchy, never the Penitent or its scripts.
                foreach (Component child in source.GetComponentsInChildren<Component>(true))
                    if (!(child is Transform) && !(child is ParticleSystem) && !(child is ParticleSystemRenderer))
                        return;

                slideParticles = Instantiate(source, visualRoot != null ? visualRoot : transform, false);
                var local = Core.Logic?.Penitent;
                if (local != null)
                    slideParticles.transform.localPosition = source.transform.position - local.transform.position;
                slideParticles.gameObject.SetActive(true);
            }
            var emission = slideParticles.emission;
            emission.enabled = true;
            slideParticles.Play(true);
            CancelInvoke(nameof(StopSlideParticles));
            Invoke(nameof(StopSlideParticles), 2f);
        }

        private void StopSlideParticles()
        {
            if (slideParticles != null)
                slideParticles.Stop(true, ParticleSystemStopBehavior.StopEmitting);
        }
    }

    internal sealed class RemoteDefenseImpact : MonoBehaviour { }

    [HarmonyPatch(typeof(ParryDust), nameof(ParryDust.TriggerParryDust))]
    internal static class ParryDustVisualPatch
    {
        private static void Postfix(ParryDust __instance)
        {
            var local = Core.Logic?.Penitent;
            if (local != null && __instance.EntityOwner == local && __instance.ParryDustAnimator != null)
                RemoteDefenseEffects.Send("parry", local.Status.Orientation == EntityOrientation.Left);
        }
    }

    [HarmonyPatch(typeof(ThrowbackDust), nameof(ThrowbackDust.TriggerThrowbackDust))]
    internal static class ThrowbackDustVisualPatch
    {
        private static void Postfix(ThrowbackDust __instance)
        {
            var local = Core.Logic?.Penitent;
            if (local != null && __instance.EntityOwner == local && __instance.ThrowbackDustAnimator != null)
                RemoteDefenseEffects.Send("throwback", local.Status.Orientation == EntityOrientation.Left);
        }
    }

    // A defensive response may run inside the attacker's damage call. Only claim
    // the exact prefab and audio path used by the local defensive ability.
    [HarmonyPatch]
    internal static class NativeDefenseScope
    {
        private static Ability _source;

        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(Parry), "StartParry");
            yield return AccessTools.DeclaredMethod(typeof(GuardSlide), "OnCastStart");
            yield return AccessTools.DeclaredMethod(typeof(ActiveRiposte), "InstantiateRiposteEffect");
        }

        private static void Prefix(Ability __instance, out Ability __state)
        {
            __state = _source;
            var local = Core.Logic?.Penitent;
            _source = local != null && __instance.EntityOwner == local &&
                Main.Multiplayer?.NetworkManager?.IsConnected == true ? __instance : null;
        }

        private static void Finalizer(Ability __state) => _source = __state;

        internal static bool OwnsSound(string path) => !string.IsNullOrEmpty(path) &&
            ((_source is Parry parry && parry.ParryGuardFx == path) ||
             (_source is GuardSlide slide && slide.GuardSlideSoundFx == path));

        internal static bool RelaySpawn(GameObject prefab, GameObject spawned)
        {
            if (_source is GuardSlide slide && slide.GuardSlideImpactEffect == prefab)
            {
                var spark = spawned.GetComponent<SpriteRenderer>();
                RemoteDefenseEffects.Send("guard", spark != null ? spark.flipX :
                    slide.EntityOwner.Status.Orientation == EntityOrientation.Left);
                return true;
            }
            if (_source is ActiveRiposte riposte && riposte.RiposteEffectObject == prefab)
            {
                Vector3 point = spawned.transform.position;
                Main.Multiplayer.PlayerAudioSyncManager.Send(RemoteDefenseEffects.EventPrefix +
                    string.Format(CultureInfo.InvariantCulture, "riposte/{0:R}/{1:R}/{2:R}", point.x, point.y, point.z));
                return true;
            }
            return false;
        }
    }

    [HarmonyPatch(typeof(GuardSlide))]
    internal static class GuardSlideVisualPatch
    {
        [HarmonyPostfix]
        [HarmonyPatch("OnCastEnd")]
        private static void Stop(GuardSlide __instance)
        {
            if (Core.Logic?.Penitent != null && __instance.EntityOwner == Core.Logic.Penitent)
                RemoteDefenseEffects.Send("stop");
        }
    }

    [HarmonyPatch(typeof(GuardSlideImpactAnimationBehaviour))]
    internal static class RemoteGuardImpactBehaviourPatch
    {
        [HarmonyPrefix]
        [HarmonyPatch("OnStateUpdate")]
        private static bool Update(Animator animator) => animator.GetComponent<RemoteDefenseImpact>() == null;

        [HarmonyPrefix]
        [HarmonyPatch("OnStateExit")]
        private static bool Exit(Animator animator)
        {
            if (animator.GetComponent<RemoteDefenseImpact>() == null)
                return true;

            Object.Destroy(animator.gameObject);
            return false;
        }
    }
}

