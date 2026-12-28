using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.PvP.Models;
using Framework.Managers;
using Gameplay.GameControllers.Enemies.Projectiles;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Penitent.Attack;
using System.Collections;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players
{
    public class OtherPlayerAttackScript : MonoBehaviour
    {
        private const float DEBLA_DURATION = 1.2f;
        private const float VERDIALES_DURATION = 2f;

        private static readonly int SwordDefault = Animator.StringToHash("Default");
        private Transform _visualRoot;
        private SwordAnimatorInyector _swordSlash;
        private BoxCollider2D DamageArea { get; set; }

        internal void SetupAttack(Transform visualRoot)
        {
            transform.localPosition = Vector3.zero;
            _visualRoot = visualRoot;

            // Create damage area collider
            gameObject.layer = LayerMask.NameToLayer("Enemy");
            DamageArea = gameObject.AddComponent<BoxCollider2D>();
            DamageArea.offset = new Vector2(0, 0.92f);
            DamageArea.size = new Vector2(0.665f, 1.866f);
            DamageArea.isTrigger = true;
        }

        // Upon death, the hitbox should be disabled
        public void SetHitboxStatus(bool active)
        {
            DamageArea.enabled = active;
        }

        private bool TryCreateSwordVisual()
        {
            if (_swordSlash != null)
                return true;
            if (_visualRoot == null || Core.Logic?.Penitent?.PenitentAttack?.CurrentPenitentWeapon is not PenitentSword weapon)
                return false;
            var source = weapon.SlashAnimator;
            if (source == null || source.SpriteRenderer == null || source.SwordAnimator == null ||
                source.SwordAnimator.runtimeAnimatorController == null)
                return false;

            var effect = new GameObject(source.gameObject.name);
            effect.SetActive(false);
            effect.transform.SetParent(_visualRoot, false);
            effect.layer = source.gameObject.layer;

            var renderer = effect.AddComponent<SpriteRenderer>();
            renderer.sharedMaterial = source.SpriteRenderer.sharedMaterial;
            renderer.sortingLayerID = source.SpriteRenderer.sortingLayerID;
            renderer.sortingOrder = source.SpriteRenderer.sortingOrder;

            var animator = effect.AddComponent<Animator>();
            animator.runtimeAnimatorController = source.SwordAnimator.runtimeAnimatorController;
            animator.updateMode = source.SwordAnimator.updateMode;
            var slash = effect.AddComponent<SwordAnimatorInyector>();
            // The native visual methods work without an Entity. Only Start and Update need its local owner.
            slash.enabled = false;
            slash.SwordAnimator = animator;
            slash.SpriteRenderer = renderer;
            _swordSlash = slash;
            effect.SetActive(true);
            return true;
        }

        public void PlaySwordSlash(SwordTrail trail, int level, bool red, bool flipX, float startTime) =>
            PlaySwordSlash(trail, level, red, flipX, startTime, startTime > 0f, null);

        internal void PlaySwordSlash(SwordTrail trail, int level, bool red, bool flipX, float startTime, bool seek, float? speed)
        {
            PenitentSword.AttackType? type = trail switch
            {
                SwordTrail.Basic1 => PenitentSword.AttackType.Basic1,
                SwordTrail.Basic2 => PenitentSword.AttackType.Basic2,
                SwordTrail.Combo => PenitentSword.AttackType.Combo,
                SwordTrail.Air1 => PenitentSword.AttackType.Air1,
                SwordTrail.Air2 => PenitentSword.AttackType.Air2,
                SwordTrail.Crouch => PenitentSword.AttackType.Crouch,
                SwordTrail.GroundUpward => PenitentSword.AttackType.GroundUpward,
                SwordTrail.AirUpward => PenitentSword.AttackType.AirUpward,
                _ => (PenitentSword.AttackType?)null
            };
            if (!type.HasValue || !TryCreateSwordVisual())
                return;

            _swordSlash.SpriteRenderer.flipX = flipX;
            if (speed.HasValue)
                _swordSlash.SetAnimatorSpeed(speed.Value);
            var color = red ? PenitentSword.AttackColor.Red : PenitentSword.AttackColor.Default;
            level = Mathf.Max(1, level);
            if (seek && trail is (SwordTrail.Basic1 or SwordTrail.GroundUpward))
            {
                string label = trail == SwordTrail.Basic1 ? "Basic1_Lv" : "BasicUpward_Lv";
                _swordSlash.PlayAttackDesiredTime(level, startTime, color, label);
                return;
            }

            var animator = _swordSlash.SwordAnimator;
            _swordSlash.ResetParameters();
            if (animator.IsInTransition(0) || animator.GetCurrentAnimatorStateInfo(0).shortNameHash != SwordDefault)
            {
                // Finish the previous native state's exit before giving the controller the new slash parameters.
                animator.Play(SwordDefault, 0, 0f);
                animator.Update(0f);
            }
            _swordSlash.SetSlashAnimation(new PenitentSword.SwordSlash
            {
                Type = type.Value,
                Level = level,
                Color = _swordSlash.GetColorValue(color)
            });
        }

        // When receiving an attack from another player, make their character play the sword/prayer animation
        public void PlayEffectAnimation(EffectType effect, bool facingRight)
        {
            SwordTrail? trail = effect switch
            {
                EffectType.SidewaysGrounded => SwordTrail.Basic1,
                EffectType.UpwardsGrounded => SwordTrail.GroundUpward,
                EffectType.SidewaysAir => SwordTrail.Air1,
                EffectType.UpwardsAir => SwordTrail.AirUpward,
                EffectType.Crouch => SwordTrail.Crouch,
                _ => (SwordTrail?)null
            };
            if (trail.HasValue)
                PlaySwordSlash(trail.Value, 1, false, !facingRight, 0f);
            else if (effect == EffectType.Debla)
                StartCoroutine(DisplayDebla());
        }

        private IEnumerator DisplayDebla()
        {
            ModLog.Info("Spawning debla object for " + transform.parent.name);
            if (Core.Logic.Penitent == null)
                yield break;

            GameObject debla = Instantiate(Core.Logic.Penitent.PrayerCast.lightBeamPrayer.areaPrefab, transform);
            debla.name = "Debla";
            debla.transform.localPosition = Vector3.zero;
            Destroy(debla.GetComponent<Gameplay.GameControllers.Bosses.Quirce.Attack.BossSpawnedAreaAttack>());
            Destroy(debla.transform.GetChild(0).GetChild(0).gameObject);
            debla.GetComponent<Animator>().Play("AttackLoop");
            yield return new WaitForSecondsRealtime(DEBLA_DURATION);
            Destroy(debla);
        }

        private IEnumerator DisplayVerdiales()
        {
            ModLog.Info("Spawning verdiales object for " + transform.parent.name);
            if (Core.Logic.Penitent == null)
                yield break;

            GameObject crawlerright = Instantiate(Core.Logic.Penitent.PrayerCast.crawlerBallsPrayer.projectilePrefab, transform);
            crawlerright.name = "Crawler right";
            crawlerright.transform.localPosition = Vector3.zero;
            crawlerright.GetComponentInChildren<AttackArea>().enabled = false;
            crawlerright.GetComponentInChildren<PolygonCollider2D>().enabled = false;
            crawlerright.GetComponentInChildren<StraightProjectile>().Init(crawlerright.transform.position, crawlerright.transform.position + Vector3.right, 16);
            crawlerright.transform.position += Vector3.right * 0.01f;

            GameObject crawlerleft = Instantiate(Core.Logic.Penitent.PrayerCast.crawlerBallsPrayer.projectilePrefab, transform);
            crawlerleft.name = "Crawler left";
            crawlerleft.transform.localPosition = Vector3.zero;
            crawlerleft.GetComponentInChildren<AttackArea>().enabled = false;
            crawlerleft.GetComponentInChildren<PolygonCollider2D>().enabled = false;
            crawlerleft.GetComponentInChildren<StraightProjectile>().Init(crawlerleft.transform.position, crawlerleft.transform.position + Vector3.left, 16);
            crawlerleft.transform.position += Vector3.left * 0.01f;

            yield return new WaitForSecondsRealtime(VERDIALES_DURATION);
            Destroy(crawlerright);
            Destroy(crawlerleft); // Will probably have to leave colliders active to detect walls, maybe just change layermask to exlude enemy layer ?
        }
    }
}
