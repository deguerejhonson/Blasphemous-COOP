using Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects;
using Blasphemous.ModdingAPI;
using FMOD.Studio;
using Framework.FrameworkCore;
using Framework.Managers;
using Gameplay.GameControllers.Effects.Player.Healing;
using Gameplay.GameControllers.Penitent.Audio;
using Gameplay.GameControllers.Penitent.Abilities;
using Gameplay.GameControllers.Effects.Player.GhostTrail;
using HarmonyLib;
using System.Collections;
using System.Reflection;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Audio
{
    internal sealed class RemotePlayerActionEffects : MonoBehaviour
    {
        private EventInstance _dash;
        private EventInstance _parryHit;
        private EventInstance _flask;
        private EventInstance _idle;
        private HealingAura _aura;
        private GhostTrailGenerator _dashTrail;
        private SpriteRenderer _body;
        private float _nextTrailPart;
        private float _trailUntil;
        private Vector3? _lastTrailPosition;
        private static readonly FieldInfo DashTrailField =
            AccessTools.Field(typeof(Dash), "GhostTrailGenerator");
        private static readonly FieldInfo HealingAuraField =
            AccessTools.Field(typeof(Healing), "_healingAura");

        internal static HealingAura GetLiveHealingAura(Healing healing) =>
            healing != null ? HealingAuraField?.GetValue(healing) as HealingAura : null;

        public void Receive(string action, Players.OtherPlayerScript player)
        {
            var local = Core.Logic?.Penitent;

            Vector3 position = transform.position;
            if (action.StartsWith(PrieDieuAudioSyncPatch.AudioPrefix, System.StringComparison.Ordinal))
            {
                string key = action.Substring(PrieDieuAudioSyncPatch.AudioPrefix.Length);
                var sound = CreateSound(key, position);
                if (sound.isValid())
                {
                    StartEvent(sound, key);
                    sound.release();
                }
                return;
            }

            switch (action)
            {
                case "coop/parry/hit":
                    StartSound(ref _parryHit, PenitentAudio.ParryHitEventKey,
                        player.VisualRoot != null ? player.VisualRoot.position : position);
                    break;
                case "coop/parry/stop":
                    StopSound(ref _parryHit);
                    break;
                case "coop/dash/start":
                    StartSound(ref _dash, PenitentAudio.DashEventKey, position);
                    break;
                case "coop/dash/stop":
                    StopSound(ref _dash);
                    break;
                case "coop/dash/trail/start":
                    _body = player.CharacterRenderer;
                    _dashTrail = local?.Dash != null ? DashTrailField?.GetValue(local.Dash) as GhostTrailGenerator : null;
                    _nextTrailPart = Time.time;
                    _trailUntil = Time.time + 1.25f;
                    _lastTrailPosition = null;
                    LateUpdate();
                    break;
                case "coop/dash/trail/stop":
                    _trailUntil = 0f;
                    break;
                case "coop/idle/start":
                    StartSound(ref _idle, PenitentAudio.IdleModeBlood, position);
                    break;
                case "coop/idle/stop":
                    StopSound(ref _idle);
                    break;
                case "coop/flask/start":
                    GetAura(local?.Healing, player.VisualRoot)?.StartAura(
                        player.IsFacingRight ? EntityOrientation.Right : EntityOrientation.Left);
                    break;
                case "coop/flask/stop":
                    if (_aura != null)
                        _aura.StopAura();
                    break;
                case "coop/flask/sound/start":
                    StartSound(ref _flask, PenitentAudio.UseFlaskEventKey, position);
                    break;
                case "coop/flask/sound/stop":
                    StopSound(ref _flask);
                    break;
                case "coop/flask/burst":
                    var burst = CreateSound(PenitentAudio.HealingExplosionEventKey, position);
                    if (burst.isValid())
                    {
                        StartEvent(burst, PenitentAudio.HealingExplosionEventKey);
                        burst.release();
                    }
                    break;
            }
        }

        private HealingAura GetAura(Healing healing, Transform visualRoot)
        {
            if (_aura != null)
                return _aura;

            GameObject prefab = healing?.HealingAura;
            if (prefab == null)
                prefab = GetLiveHealingAura(healing)?.gameObject;
            if (prefab == null || prefab.GetComponentInChildren<HealingAura>(true) == null)
            {
                ModLog.Warn("[CoopAudio] Could not find the healing aura prefab");
                return null;
            }

            GameObject instance = Instantiate(prefab, visualRoot);
            instance.transform.localPosition = Vector3.zero;
            instance.SetActive(true);
            _aura = instance.GetComponentInChildren<HealingAura>(true);
            _aura.gameObject.SetActive(true);
            return _aura;
        }

        private void LateUpdate()
        {
            Vector3 position = transform.position;
            PlayerAudioSyncManager.ApplySpatialAudio(_dash, position);
            PlayerAudioSyncManager.ApplySpatialAudio(_flask, position);
            PlayerAudioSyncManager.ApplySpatialAudio(_idle, position);

            if (Time.time >= _trailUntil || Time.time < _nextTrailPart)
                return;

            var body = _body;
            if (body == null || !body.enabled || body.sprite == null)
                return;
            if (_lastTrailPosition.HasValue && _lastTrailPosition.Value == body.transform.position)
                return;

            _lastTrailPosition = body.transform.position;
            _nextTrailPart = Time.time + Mathf.Max(0.025f, _dashTrail != null ? _dashTrail.TimeStep : 0.05f);
            var image = new GameObject("Remote dash silhouette");
            image.transform.position = body.transform.position;
            image.transform.rotation = body.transform.rotation;
            image.transform.localScale = body.transform.lossyScale;
            var sprite = image.AddComponent<SpriteRenderer>();
            sprite.sprite = body.sprite;
            sprite.flipX = body.flipX;
            sprite.sharedMaterial = _dashTrail != null && _dashTrail.customMaterial != null ? _dashTrail.customMaterial : body.sharedMaterial;
            sprite.sortingLayerID = body.sortingLayerID;
            sprite.sortingOrder = body.sortingOrder - 1;
            Color color = _dashTrail != null ? _dashTrail.TrailColor : new Color(0.63f, 0.32f, 0.88f);
            color.a = _dashTrail != null ? _dashTrail.InitialGhostTrailAlpha : 0.55f;
            sprite.color = color;
            Destroy(image, 0.35f);
            StartCoroutine(FadeSilhouette(sprite, color));
        }

        private static IEnumerator FadeSilhouette(SpriteRenderer sprite, Color color)
        {
            float initialAlpha = color.a;
            for (float elapsed = 0f; sprite != null && elapsed < 0.35f; elapsed += Time.deltaTime)
            {
                color.a = Mathf.Lerp(initialAlpha, 0f, elapsed / 0.35f);
                sprite.color = color;
                yield return null;
            }
        }

        private static void StartSound(ref EventInstance sound, string key, Vector3 position)
        {
            StopSound(ref sound);
            if (string.IsNullOrEmpty(key))
                return;

            sound = CreateSound(key, position);
            if (sound.isValid())
                StartEvent(sound, key);
            else
                ModLog.Warn($"[CoopAudio] No event instance for '{key}'");
        }

        private static void StartEvent(EventInstance sound, string key)
        {
            FMOD.RESULT result = sound.start();
            if (result != FMOD.RESULT.OK)
                ModLog.Warn($"[CoopAudio] FMOD could not start '{key}': {result}");
        }

        private static EventInstance CreateSound(string key, Vector3 position)
        {
            if (string.IsNullOrEmpty(key))
                return default;

            var sound = key.StartsWith("event:/", System.StringComparison.OrdinalIgnoreCase)
                ? Core.Audio.CreateEvent(key, position)
                : Core.Audio.CreateCatalogEvent(key, position);
            PlayerAudioSyncManager.ApplySpatialAudio(sound, position);
            return sound;
        }

        private static void StopSound(ref EventInstance sound)
        {
            if (!sound.isValid())
                return;
            Core.Audio.StopEvent(ref sound);
            sound = default;
        }

        private void OnDisable()
        {
            StopSound(ref _dash);
            StopSound(ref _parryHit);
            StopSound(ref _flask);
            StopSound(ref _idle);
            _trailUntil = 0f;
            if (_aura != null)
                _aura.StopAura();
        }
    }
}