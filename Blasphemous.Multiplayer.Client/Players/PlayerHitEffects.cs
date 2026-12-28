using Framework.Managers;
using Gameplay.GameControllers.Effects.Entity;
using Gameplay.GameControllers.Effects.Player.Dust;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Penitent;
using Gameplay.GameControllers.Penitent.Animator;
using HarmonyLib;
using System.Reflection;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players
{
    internal static class PlayerHitEffects
    {
        private const string HitPrefix = "coop/hit/";
        internal const string SparkEvent = HitPrefix + "pushback";
        internal const string CancelFlashEvent = HitPrefix + "cancel-flash";
        private static readonly FieldInfo ShaderEffectsField =
            AccessTools.Field(typeof(PenitentAttackAnimations), "_spriteEffects");
        private static readonly FieldInfo PushBackSparkField =
            AccessTools.Field(typeof(PenitentMoveAnimations), "_pushBackSpark");
        private static readonly FieldInfo PushBackSparkHashField =
            AccessTools.Field(typeof(PushBackSpark), "_pushBackSparkAnimHash");

        internal static MasterShaderEffects GetShaderEffects(Penitent penitent)
        {
            var animations = penitent?.PenitentAttackAnimations;
            return animations != null ? ShaderEffectsField?.GetValue(animations) as MasterShaderEffects : null;
        }

        internal static PushBackSpark GetPushBackSpark(Penitent penitent)
        {
            var animations = penitent?.PenitentMoveAnimations;
            return animations != null ? PushBackSparkField?.GetValue(animations) as PushBackSpark : null;
        }

        internal static string GetHitEvent(DamageArea.DamageElement element)
        {
            switch (element)
            {
                case DamageArea.DamageElement.Normal:
                case DamageArea.DamageElement.Contact:
                    return HitPrefix + "flash";
                case DamageArea.DamageElement.Fire:
                    return HitPrefix + "fire";
                case DamageArea.DamageElement.Toxic:
                    return HitPrefix + "toxic";
                case DamageArea.DamageElement.Magic:
                    return HitPrefix + "magic";
                case DamageArea.DamageElement.Lightning:
                    return HitPrefix + "lightning";
                default:
                    return null;
            }
        }

        internal static void Send(string effect)
        {
            try
            {
                Main.Multiplayer.PlayerAudioSyncManager.Send(effect);
            }
            catch (System.Exception exception)
            {
                Blasphemous.ModdingAPI.ModLog.Warn($"Could not sync player hit effect '{effect}': {exception.Message}");
            }
        }

        internal static bool TryPlay(string action, OtherPlayerScript player)
        {
            switch (action)
            {
                case HitPrefix + "flash":
                    PlayFlash(player, null);
                    break;
                case CancelFlashEvent:
                    PlayFlash(player, null, GetCancelFlash());
                    break;
                case HitPrefix + "fire":
                    PlayFlash(player, DamageArea.DamageElement.Fire);
                    break;
                case HitPrefix + "toxic":
                    PlayFlash(player, DamageArea.DamageElement.Toxic);
                    break;
                case HitPrefix + "magic":
                    PlayFlash(player, DamageArea.DamageElement.Magic);
                    break;
                case HitPrefix + "lightning":
                    PlayFlash(player, DamageArea.DamageElement.Lightning);
                    break;
                case SparkEvent:
                    PlayPushBackSpark(player);
                    break;
                default:
                    return false;
            }
            return true;
        }

        private static MasterShaderEffects GetCancelFlash()
        {
            var cancel = Core.Logic?.Penitent?.CancelEffect;
            return cancel != null ? AccessTools.Field(typeof(PenitentCancelEffect), "shaderEffects")
                ?.GetValue(cancel) as MasterShaderEffects : null;
        }

        private static void PlayFlash(OtherPlayerScript player, DamageArea.DamageElement? element, MasterShaderEffects source = null)
        {
            var local = Core.Logic?.Penitent;
            if (source == null)
                source = GetShaderEffects(local);
            if (source == null)
                return;

            var body = player.CharacterRenderer.gameObject;
            var effects = body.GetComponent<MasterShaderEffects>();
            if (effects == null)
                effects = body.AddComponent<MasterShaderEffects>();

            effects.FlashColor = source.FlashColor;
            effects.FlashTimeAmount = source.FlashTimeAmount;
            if (!element.HasValue)
            {
                effects.TriggerColorFlash();
                return;
            }

            var materials = local.PenitentAttackAnimations.damageMaterials;
            var material = materials != null ? materials.Find(entry => entry.element == element.Value).mat : null;
            material = material != null ? material : source.damageEffectTestMaterial;
            if (material != null)
                effects.DamageEffectBlink(0f, 0.2f, material);
            else
                effects.TriggerColorFlash();
        }

        private static void PlayPushBackSpark(OtherPlayerScript player)
        {
            var local = Core.Logic?.Penitent;
            var spark = GetPushBackSpark(local);
            var source = spark?.PushBackSparkAnimator;
            var sprite = spark?.GetComponent<SpriteRenderer>();
            if (source == null || source.runtimeAnimatorController == null || sprite == null ||
                !(PushBackSparkHashField?.GetValue(spark) is int state))
                return;

            bool flip = player.IsFacingRight != (local.SpriteRenderer != null && !local.SpriteRenderer.flipX);
            Vector3 offset = spark.transform.position - local.transform.position;
            if (flip)
                offset.x = -offset.x;

            var instance = new GameObject("Remote hit sparks");
            instance.transform.position = player.VisualRoot.position + offset;
            instance.transform.localScale = spark.transform.lossyScale;
            var renderer = instance.AddComponent<SpriteRenderer>();
            renderer.sharedMaterial = sprite.sharedMaterial;
            renderer.color = sprite.color;
            renderer.sortingLayerID = sprite.sortingLayerID;
            renderer.sortingOrder = sprite.sortingOrder;
            renderer.flipX = sprite.flipX ^ flip;

            var animator = instance.AddComponent<Animator>();
            animator.runtimeAnimatorController = source.runtimeAnimatorController;
            Object.Destroy(instance, 1f);
            animator.Play(state, 0, 0f);
        }
    }

    [HarmonyPatch(typeof(PenitentAttackAnimations), "OnDamaged")]
    internal static class PlayerHitFlashSyncPatch
    {
        private static void Postfix(PenitentAttackAnimations __instance, Penitent __0, Hit __1)
        {
            var local = Core.Logic?.Penitent;
            var multiplayer = Main.Multiplayer;
            if (local == null || __0 != local || __instance != local.PenitentAttackAnimations ||
                multiplayer?.NetworkManager.IsConnected != true)
                return;

            string effect = PlayerHitEffects.GetHitEvent(__1.DamageElement);
            if (effect != null)
                PlayerHitEffects.Send(effect);
        }
    }

    [HarmonyPatch(typeof(PushBackSpark), nameof(PushBackSpark.TriggerPushBackSparks))]
    internal static class PlayerHitSparkSyncPatch
    {
        private static void Postfix(PushBackSpark __instance)
        {
            var multiplayer = Main.Multiplayer;
            if (multiplayer?.NetworkManager.IsConnected == true &&
                PlayerHitEffects.GetPushBackSpark(Core.Logic?.Penitent) == __instance)
                PlayerHitEffects.Send(PlayerHitEffects.SparkEvent);
        }
    }
}
