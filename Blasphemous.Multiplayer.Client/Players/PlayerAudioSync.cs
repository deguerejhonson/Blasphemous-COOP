using Blasphemous.Multiplayer.Client.BossSync;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects;
using Blasphemous.Multiplayer.Client.ProgressSync.Helpers;
using Blasphemous.Multiplayer.Client;
using Blasphemous.Multiplayer.Common;
using Blasphemous.ModdingAPI;
using Gameplay.GameControllers.Entities.Audio;
using Gameplay.GameControllers.Entities;
using FMOD.Studio;
using Gameplay.GameControllers.Penitent.Abilities;
using System;
using System.Reflection;
using Framework.FrameworkCore;
using Framework.Managers;
using Framework.Util;
using Gameplay.GameControllers.Effects.Player.Healing;
using Gameplay.GameControllers.Effects.Player.Dust;
using Gameplay.GameControllers.Penitent.Audio;
using HarmonyLib;
using System.Collections.Generic;
using Tools.Level.Actionables;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Audio
{
    [HarmonyPatch(typeof(Entity), nameof(Entity.Damage), typeof(float), typeof(string))]
    internal static class PenitentDamageSoundSyncPatch
    {
        private static void Prefix(Entity __instance, string __1)
        {
            var multiplayer = Main.Multiplayer;
            if (__instance == Core.Logic?.Penitent && !__instance.Mute &&
                !string.IsNullOrEmpty(__1) && __1.Trim().Length != 0 && multiplayer?.NetworkManager.IsConnected == true)
                multiplayer.PlayerAudioSyncManager.Send(PlayerAudioSyncManager.DamageSoundPrefix + __1);
        }
    }

    public sealed class PlayerAudioSyncManager
    {
        internal const string DamageSoundPrefix = "coop/damage/sound/";
        private const float FullVolumeDistance = 3f;
        private const float HearingDistance = 8f;
        private const float EnemyHearingDistance = 18f;
        private static AudioListener _spatialAudioListener;
        private static int _enemySpatialFrame = -1;
        private static Camera _enemyCamera;
        private static FMOD.ATTRIBUTES_3D _enemyListenerAttributes;
        private static bool _hasEnemyListener;

        private static void RefreshEnemySpatial()
        {
            if (_enemySpatialFrame == Time.frameCount)
                return;

            _enemySpatialFrame = Time.frameCount;
            _enemyCamera = Camera.main;
            if (_spatialAudioListener == null)
                _spatialAudioListener = UnityEngine.Object.FindObjectOfType<AudioListener>();

            Transform listener = _spatialAudioListener != null ? _spatialAudioListener.transform :
                _enemyCamera != null ? _enemyCamera.transform : Core.Logic?.Penitent?.transform;
            _hasEnemyListener = listener != null;
            if (_hasEnemyListener)
                _enemyListenerAttributes = FMODUnity.RuntimeUtils.To3DAttributes(listener);
        }

        internal static void ApplySpatialAudio(EventInstance sound, Vector3 position, bool useViewport = true)
            => ApplySpatialAudio(sound, position, useViewport, FullVolumeDistance, HearingDistance);

        internal static void ApplyEnemySpatialAudio(EventInstance sound, Vector3 position, float sourceVolume = 1f)
        {
            if (!sound.isValid())
                return;

            RefreshEnemySpatial();
            Camera camera = _enemyCamera;
            float volume = camera != null ? GetEnemyViewportVolume(camera, position) : 1f;
            if (_hasEnemyListener)
                sound.set3DAttributes(_enemyListenerAttributes);
            sound.setVolume(sourceVolume * volume);
            // Distance is a bank parameter on several calls and loops. It belongs to the listener.
            sound.setParameterValue("Distance", 1f - volume);
            if (camera != null)
                sound.setParameterValue("Panning", Mathf.Clamp01(camera.WorldToViewportPoint(position).x));
        }

        internal static void ApplyLocalEnemyVolume(EventInstance sound, Vector3 position, float nativeVolume)
        {
            if (sound.isValid())
            {
                Camera camera = Camera.main;
                sound.setVolume(nativeVolume * (camera != null ? GetEnemyViewportVolume(camera, position) : 1f));
            }
        }

        internal static void ApplyEnemySpatialAudio(AudioSource sound, Vector3 position, float sourceVolume)
        {
            RefreshEnemySpatial();
            Camera camera = _enemyCamera;
            sound.volume = sourceVolume * (camera != null ? GetEnemyViewportVolume(camera, position) : 1f);
            sound.panStereo = camera != null ? 2f * Mathf.Clamp01(camera.WorldToViewportPoint(position).x) - 1f : 0f;
        }

        private static float GetEnemyViewportVolume(Camera camera, Vector3 position)
        {
            Vector3 viewport = camera.WorldToViewportPoint(position);
            if (viewport.z <= 0f)
                return 0f;

            if (viewport.x >= 0f && viewport.x <= 1f && viewport.y >= 0f && viewport.y <= 1f)
                return 1f;

            // Keep on-screen enemy audio at full volume. Outside the viewport, measure
            // attenuation from the nearest screen edge so it fades instead of cutting out.
            Vector3 edgeViewport = new Vector3(Mathf.Clamp01(viewport.x), Mathf.Clamp01(viewport.y), viewport.z);
            Vector3 edgeWorld = camera.ViewportToWorldPoint(edgeViewport);
            float outsideDistance = Vector2.Distance(position, edgeWorld);
            float progress = Mathf.InverseLerp(0f, EnemyHearingDistance, outsideDistance);
            return 1f - Mathf.SmoothStep(0f, 1f, progress);
        }

        private static void ApplySpatialAudio(EventInstance sound, Vector3 position, bool useViewport,
            float fullVolumeDistance, float hearingDistance)
        {
            if (!sound.isValid())
                return;

            SetAtAudioListener(sound);
            sound.setVolume(GetVolume(position, useViewport, fullVolumeDistance, hearingDistance));
            sound.setParameterValue("Panning", FMODAudioManager.GetPanningValueByPosition(position));
        }

        private static float GetVolume(Vector3 position, bool useViewport, float fullVolumeDistance, float hearingDistance)
        {
            Camera camera = useViewport ? Camera.main : null;
            if (camera != null)
                return GetEnemyViewportVolume(camera, position);
            if (useViewport)
                return 1f;

            var listener = Core.Logic?.Penitent;
            if (listener == null)
                return 0f;

            float distance = Vector2.Distance(listener.transform.position, position);
            float progress = Mathf.InverseLerp(fullVolumeDistance, hearingDistance, distance);
            return 1f - Mathf.SmoothStep(0f, 1f, progress);
        }

        private static void SetAtAudioListener(EventInstance sound)
        {
            if (_spatialAudioListener == null)
                _spatialAudioListener = UnityEngine.Object.FindObjectOfType<AudioListener>();
            Transform listener = _spatialAudioListener != null ? _spatialAudioListener.transform :
                Camera.main != null ? Camera.main.transform : Core.Logic?.Penitent?.transform;
            if (listener != null)
                sound.set3DAttributes(FMODUnity.RuntimeUtils.To3DAttributes(listener));
        }

        internal static void PlaySpatialOneShot(EventInstance sound, Vector3 position, bool useViewport = true)
        {
            if (!sound.isValid())
                return;

            // EventOneShot creates another instance and drops this instance's settings.
            ApplySpatialAudio(sound, position, useViewport);
            sound.start();
            sound.release();
        }

        internal static bool PlaySpatialKey(string key, Vector3 position, bool eventPath = false, bool useViewport = true)
        {
            var audio = Core.Audio;
            if (audio == null || string.IsNullOrEmpty(key))
                return false;

            eventPath |= key.StartsWith("event:/", StringComparison.OrdinalIgnoreCase);
            var sound = eventPath ? audio.CreateEvent(key, position) : audio.CreateCatalogEvent(key, position);
            if (!sound.isValid())
                return false;

            PlaySpatialOneShot(sound, position, useViewport);
            return true;
        }

        internal static bool PlayEnemySpatialKey(string key, Vector3 position, bool eventPath = false)
        {
            var audio = Core.Audio;
            if (audio == null || string.IsNullOrEmpty(key))
                return false;

            eventPath |= key.StartsWith("event:/", StringComparison.OrdinalIgnoreCase);
            var sound = eventPath ? audio.CreateEvent(key, position) : audio.CreateCatalogEvent(key, position);
            if (!sound.isValid())
                return false;

            ApplyEnemySpatialAudio(sound, position);
            EnemyNativeEventStart.StartRemote(sound);
            sound.release();
            return true;
        }

        private readonly HashSet<string> _loggedSent = new();
        private readonly HashSet<string> _loggedPlayed = new();
        private readonly HashSet<string> _loggedMissingPlayer = new();
        private readonly HashSet<string> _loggedMissingEvent = new();

        public void Send(string eventName)
        {
            Main.Multiplayer.NetworkManager.SendPlayerAudio(eventName);
            if (_loggedSent.Add(eventName))
                ModLog.Info($"[CoopAudio] Queued local sound '{eventName}'");
        }

        public void Receive(string playerName, string eventName)
        {
            if (string.IsNullOrEmpty(eventName))
                return;
            if (eventName.StartsWith(RemotePlayerHitboxSync.Prefix, StringComparison.Ordinal))
            {
                OtherPlayerScript remotePlayer = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(playerName);
                if (remotePlayer != null)
                    RemotePlayerHitboxSync.Receive(remotePlayer, eventName);
                return;
            }
            if (eventName.StartsWith(Protocol.RoomEnemyAudioPrefix, StringComparison.Ordinal))
            {
                EnemySync.ReceiveAudio(playerName, eventName);
                return;
            }
            if (eventName.StartsWith(EnemySync.EventPrefix, StringComparison.Ordinal))
            {
                EnemySync.Receive(playerName, eventName);
                return;
            }
            if (eventName.StartsWith(WorldLeverSync.Prefix, StringComparison.Ordinal))
            {
                WorldLeverSync.Receive(eventName);
                return;
            }
            if (eventName.StartsWith(WorldMovementSync.Prefix, StringComparison.Ordinal))
            {
                WorldMovementSync.Receive(playerName, eventName);
                return;
            }
            if (eventName.StartsWith(SwordImpactSync.Prefix, StringComparison.Ordinal))
            {
                try { SwordImpactSync.Receive(eventName); }
                catch (Exception exception)
                {
                    if (_loggedMissingEvent.Add(SwordImpactSync.Prefix))
                        ModLog.Warn($"[CoopAudio] Could not replay a native sword impact: {exception.Message}");
                }
                return;
            }

            if (eventName == RoomPassageSync.BellCarrierEffect)
            {
                RoomPassageSync.ReceiveBellCarrierBreak(playerName);
                return;
            }
            if (eventName.StartsWith(GroundTrapSync.Prefix, StringComparison.Ordinal))
            {
                GroundTrapSync.Apply(eventName.Substring(GroundTrapSync.Prefix.Length), animate: true);
                return;
            }
            if (eventName.StartsWith(Map.GuiltSync.EffectPrefix, StringComparison.Ordinal))
            {
                Map.GuiltSync.ReceiveEffect(playerName, eventName);
                return;
            }

            if (BossFinalHitVisuals.TryPlay(eventName))
                return;
            if (eventName.StartsWith(Protocol.ExpositoGrabPrefix, StringComparison.Ordinal))
            {
                ExpositoGrabSync.Receive(playerName, eventName);
                return;
            }
            if (eventName.StartsWith(Protocol.MelquiadesEffectPrefix, StringComparison.Ordinal))
            {
                BossPlayback.ReceiveEffect(eventName, MelquiadesSync.ReceiveEffect);
                return;
            }
            if (eventName.StartsWith(Protocol.SierpesEffectPrefix, StringComparison.Ordinal))
            {
                SierpesSync.Receive(eventName);
                return;
            }
            if (eventName.StartsWith(Protocol.NativeBossAttackEffectPrefix, StringComparison.Ordinal))
            {
                BossPlayback.ReceiveEffect(eventName, BossNativeAttackEffects.Receive);
                return;
            }
            if (eventName.StartsWith(Protocol.PontiffEffectPrefix, StringComparison.Ordinal))
            {
                if (!PontiffSync.ReceivePhaseExit(playerName, eventName))
                    BossPlayback.ReceiveEffect(eventName, PontiffEffects.Receive);
                return;
            }

            OtherPlayerScript player = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(playerName);
            if (player == null)
            {
                if (_loggedMissingPlayer.Add(playerName))
                    ModLog.Warn($"[CoopAudio] Received sound from {playerName} before their character was available");
                return;
            }

            if (eventName.StartsWith(PenitentAbilityAudio.Prefix, StringComparison.Ordinal))
            {
                PenitentAbilityAudio.Receive(player, eventName);
                return;
            }

            if (eventName.StartsWith(PenitentAbilityExtras.BeamPrefix, StringComparison.Ordinal))
            {
                PenitentAbilityExtras.ReceiveBeam(player, eventName);
                return;
            }


            if (eventName.StartsWith(PenitentParticleSync.Prefix, StringComparison.Ordinal))
            {
                PenitentParticleSync.Receive(player, eventName);
                return;
            }

            if (eventName.StartsWith(PenitentNativeOneShot.Prefix, StringComparison.Ordinal))
            {
                PenitentNativeOneShot.Receive(player, eventName);
                return;
            }

            if (eventName.StartsWith(PenitentSkillVisualSync.Prefix, StringComparison.Ordinal))
            {
                PenitentSkillVisualSync.Receive(player, eventName);
                return;
            }

            if (eventName.StartsWith(RemotePenitentShadow.Prefix, StringComparison.Ordinal))
            {
                RemotePenitentShadow.Receive(player, eventName);
                return;
            }

            if (eventName.StartsWith(SwordHitPauseSyncPatch.EventPrefix, StringComparison.Ordinal))
            {
                if (float.TryParse(eventName.Substring(SwordHitPauseSyncPatch.EventPrefix.Length),
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float duration))
                    player.PauseSwordImpact(duration);
                return;
            }

            if (eventName.StartsWith(MovementAudio.Prefix, StringComparison.Ordinal))
            {
                if (MovementAudio.TryDecode(eventName, out string key, out byte[] surface, out bool onElusivePlatform))
                    PlayMovementSound(playerName, player, key, surface, onElusivePlatform);
                return;
            }

            if (eventName == "coop/ladder/slide-start" || eventName == "coop/ladder/slide-stop")
            {
                player.SetLadderSlideSound(eventName == "coop/ladder/slide-start");
                return;
            }

            if (eventName == "coop/ladder/pause" || eventName == "coop/ladder/resume")
            {
                player.SetLadderPaused(eventName == "coop/ladder/pause");
                return;
            }

            if (eventName == "coop/ladder/top")
            {
                player.SmoothLadderTop();
                return;
            }

            float? weaponMaterial = null;
            if (eventName.StartsWith(WeaponHitAudio.Prefix, StringComparison.Ordinal))
            {
                if (!WeaponHitAudio.TryDecode(eventName, out string key, out float dirt))
                    return;
                eventName = key;
                weaponMaterial = dirt;
            }

            bool isDamageSound = eventName.StartsWith(DamageSoundPrefix, StringComparison.Ordinal);
            if (isDamageSound)
                eventName = eventName.Substring(DamageSoundPrefix.Length);

            if (!isDamageSound && eventName.StartsWith("coop/", System.StringComparison.Ordinal))
            {
                try
                {
                    if (eventName == RemoteCherubRespawn.EventPrefix + "0" ||
                        eventName == RemoteCherubRespawn.EventPrefix + "1")
                    {
                        RemoteCherubRespawn.Play(player, eventName.EndsWith("1", StringComparison.Ordinal));
                        return;
                    }

                    if (PlayerHitEffects.TryPlay(eventName, player))
                        return;

                    if (eventName.StartsWith(ConfessorStatueSync.EventPrefix, StringComparison.Ordinal))
                    {
                        ConfessorStatueSync.PlayHit(eventName);
                        return;
                    }

                    if (eventName.StartsWith(InteractableSoundSync.EventPrefix, StringComparison.Ordinal))
                    {
                        InteractableSoundSync.Receive(eventName);
                        return;
                    }

                    if (eventName.StartsWith(RemoteExecutionVisual.EventPrefix, StringComparison.Ordinal))
                    {
                        RemoteExecutionVisual.Play(player, eventName);
                        return;
                    }

                    if (eventName.StartsWith(RemotePortalTravel.EventPrefix, StringComparison.Ordinal))
                    {
                        RemotePortalTravel.Play(player, eventName);
                        return;
                    }

                    if (eventName.StartsWith(MudAreaVisualSyncPatch.EventPrefix, StringComparison.Ordinal))
                    {
                        MudAreaVisualSyncPatch.Play(eventName);
                        return;
                    }

                    if (eventName.StartsWith(RemoteDefenseEffects.EventPrefix, StringComparison.Ordinal))
                    {
                        RemoteDefenseEffects.Play(player, eventName);
                        return;
                    }

                    if (eventName.StartsWith(WallContactVisual.EventPrefix, StringComparison.Ordinal))
                    {
                        WallContactVisual.Play(eventName);
                        return;
                    }

                    if (eventName.StartsWith(DashDustSyncPatch.EventPrefix, StringComparison.Ordinal))
                    {
                        DashDustSyncPatch.Play(eventName);
                        return;
                    }

                    var effects = player.GetComponent<RemotePlayerActionEffects>();
                    if (effects == null)
                        effects = player.gameObject.AddComponent<RemotePlayerActionEffects>();
                    effects.Receive(eventName, player);
                }
                catch (System.Exception exception)
                {
                    if (_loggedMissingEvent.Add(eventName))
                        ModLog.Warn($"[CoopAudio] Could not replay '{eventName}': {exception.Message}");
                }
                return;
            }

            if (MovementAudio.IsMovementSound(eventName))
            {
                PlayMovementSound(playerName, player, eventName, null);
                return;
            }

            if (eventName == "PenitentJump")
                ShowMovementDust(player, StepDust.StepDustType.Jump);

            try
            {
                Vector3 position = GetRemoteAudioPosition(player);
                bool isEventPath = isDamageSound || eventName.StartsWith("event:/", System.StringComparison.OrdinalIgnoreCase);
                var audio = Core.Audio;
                var sound = isEventPath
                    ? audio.CreateEvent(eventName, position)
                    : audio.CreateCatalogEvent(eventName, position);
                if (!sound.isValid())
                {
                    if (_loggedMissingEvent.Add(eventName))
                        ModLog.Warn($"[CoopAudio] FMOD could not resolve '{eventName}' (path={isEventPath})");
                    return;
                }

                if (weaponMaterial.HasValue)
                    sound.setParameterValue("Dirt", weaponMaterial.Value);
                PlaySpatialOneShot(sound, position);
#if COOP_DEBUG_TOOLS
                if (eventName.IndexOf("land", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Camera camera = Camera.main;
                    Vector3 viewport = camera != null ? camera.WorldToViewportPoint(position) : Vector3.zero;
                    float volume = GetVolume(position, true, FullVolumeDistance, HearingDistance);
                    ModLog.Info($"[CoopDiag][Movement audio] source=remote-penitent sender={playerName} event={eventName} " +
                        $"emitter=VisualRoot position={position.ToString("F3")} root={player.transform.position.ToString("F3")} " +
                        $"viewport={viewport.ToString("F3")} volume={volume:F3} surface=raw-event");
                }
#endif
                if (_loggedPlayed.Add(eventName))
                    ModLog.Info($"[CoopAudio] Played '{eventName}' from {playerName}");
            }
            catch (System.Exception exception)
            {
                ModLog.Warn($"Could not play remote player audio '{eventName}' from {playerName}: {exception.Message}");
            }
        }

        private static Vector3 GetRemoteAudioPosition(OtherPlayerScript player) =>
            player == null ? Vector3.zero : player.VisualRoot != null ? player.VisualRoot.position : player.transform.position;

        private void PlayMovementSound(string playerName, OtherPlayerScript player, string key, byte[] surface,
            bool onElusivePlatform = false)
        {
            ShowMovementDust(player, key == "PenitentFootStep"
                ? StepDust.StepDustType.Running : StepDust.StepDustType.Landing);

            Vector3 position = GetRemoteAudioPosition(player);
            var sound = Core.Audio.CreateCatalogEvent(key, position);
            if (!sound.isValid())
            {
                if (_loggedMissingEvent.Add(key))
                    ModLog.Warn($"[CoopAudio] FMOD could not resolve '{key}'");
                return;
            }

            try
            {
                if (surface != null)
                    MovementAudio.ApplySurface(sound, surface);
                // Platform footsteps follow the same screen-visibility rule as other emitters.
                // The floor marker identifies their source but must not force distance-only falloff.
                ApplySpatialAudio(sound, position);
#if COOP_DEBUG_TOOLS
                if (key != "PenitentFootStep")
                {
                    Camera camera = Camera.main;
                    Vector3 viewport = camera != null ? camera.WorldToViewportPoint(position) : Vector3.zero;
                    float volume = GetVolume(position, true, FullVolumeDistance, HearingDistance);
                    ModLog.Info($"[CoopDiag][Movement audio] source=remote-penitent sender={playerName} event={key} " +
                        $"emitter=VisualRoot position={position.ToString("F3")} root={player.transform.position.ToString("F3")} " +
                        $"viewport={viewport.ToString("F3")} volume={volume:F3} surface={MovementAudio.DescribeSurface(surface)}");
                }
#endif
                sound.start();
            }
            finally
            {
                sound.release();
            }
        }

        private static void ShowMovementDust(OtherPlayerScript player, StepDust.StepDustType type)
        {
            var spawner = Core.Logic?.Penitent?.StepDustSpawner;
            if (spawner == null)
                return;

            var previousType = spawner.CurrentStepDustSpawn;
            try
            {
                spawner.CurrentStepDustSpawn = type;
                var dust = spawner.GetStepDust(player.transform.position);
                if (dust != null)
                    dust.SetSpriteOrientation(player.IsFacingRight ? EntityOrientation.Right : EntityOrientation.Left);
            }
            catch (System.Exception exception)
            {
                ModLog.Warn($"[CoopAudio] Could not show remote movement dust: {exception.Message}");
            }
            finally
            {
                spawner.CurrentStepDustSpawn = previousType;
            }
        }
    }

    internal static class MovementAudio
    {
        internal const string Prefix = "coop/surface/";
        private static readonly List<Collider2D> ActiveFloorContacts = new();
        private static readonly string[] Parameters =
        {
            "Dirt", "Water", "Snow", "Stone", "Wood", "Marble", "Flesh", "Metal",
            "Mud", "SecretFloor", "Grass", "Demake", "Palio", "Snake",
        };
        private static readonly FieldInfo[] Fields = Array.ConvertAll(Parameters, name =>
            AccessTools.Field(typeof(EntityAudio), (name == "SecretFloor" ? "Secret" : name) + "Value"));

        internal static bool IsMovementSound(string key) =>
            key == "PenitentFootStep" || key == "PenitentLanding" ||
            key == "PenitentLandingForward" || key == "PenitentHardLanding";

        internal static void TrackFloorContact(Collider2D collider, bool isActive)
        {
            if (collider == null)
                return;

            ActiveFloorContacts.Remove(collider);
            if (isActive)
                ActiveFloorContacts.Add(collider);
        }

        private static bool IsOnElusivePlatform
        {
            get
            {
                ActiveFloorContacts.RemoveAll(collider => collider == null || !collider.enabled ||
                    !collider.gameObject.activeInHierarchy);
                if (ActiveFloorContacts.Count == 0)
                    return false;

                return ActiveFloorContacts[ActiveFloorContacts.Count - 1]
                    .GetComponentInParent<ElusivePlatform>() != null;
            }
        }

        internal static string Encode(string key, PenitentAudio audio)
        {
            var bytes = new byte[Parameters.Length * sizeof(float)];
            bool onElusivePlatform = key == "PenitentFootStep" && IsOnElusivePlatform;
            int markerIndex = -1;
            for (int i = 0; i < Fields.Length; i++)
            {
                float value = Fields[i]?.GetValue(audio) is float current ? current : 0f;
                Buffer.BlockCopy(BitConverter.GetBytes(value), 0, bytes, i * sizeof(float), sizeof(float));
                if (markerIndex < 0 && value == 0f)
                    markerIndex = i;
            }

            // NaN is outside the valid surface-parameter range, so both old and new
            // receivers ignore this slot while newer receivers can identify the step.
            if (onElusivePlatform && markerIndex >= 0)
                Buffer.BlockCopy(BitConverter.GetBytes(float.NaN), 0, bytes, markerIndex * sizeof(float), sizeof(float));

            return Prefix + key + "/" + Convert.ToBase64String(bytes);
        }

        internal static bool TryDecode(string message, out string key, out byte[] surface, out bool onElusivePlatform)
        {
            key = null;
            surface = null;
            onElusivePlatform = false;
            int separator = message.IndexOf('/', Prefix.Length);
            if (separator < 0)
                return false;

            key = message.Substring(Prefix.Length, separator - Prefix.Length);
            if (!IsMovementSound(key))
                return false;

            try { surface = Convert.FromBase64String(message.Substring(separator + 1)); }
            catch (FormatException) { return false; }

            if (surface.Length != Parameters.Length * sizeof(float))
                return false;

            if (key == "PenitentFootStep")
                for (int i = 0; i < Parameters.Length; i++)
                    if (float.IsNaN(BitConverter.ToSingle(surface, i * sizeof(float))))
                    {
                        onElusivePlatform = true;
                        break;
                    }

            return true;
        }

        internal static void ApplySurface(FMOD.Studio.EventInstance sound, byte[] surface)
        {
            for (int i = 0; i < Parameters.Length; i++)
            {
                float value = BitConverter.ToSingle(surface, i * sizeof(float));
                if (value >= 0f && value <= 1f)
                    sound.setParameterValue(Parameters[i], value);
            }
        }

        internal static string DescribeSurface(byte[] surface)
        {
            if (surface == null)
                return "catalog-default";

            var values = new List<string>();
            for (int i = 0; i < Parameters.Length; i++)
            {
                float value = BitConverter.ToSingle(surface, i * sizeof(float));
                if (value > 0f && value <= 1f)
                    values.Add(Parameters[i] + "=" + value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            }
            return values.Count == 0 ? "none" : string.Join(",", values.ToArray());
        }
    }

    [HarmonyPatch(typeof(PenitentAudio), "SetParameterValuesByFloor")]
    internal static class PenitentFloorContactPatch
    {
        [HarmonyPostfix]
        private static void AfterFloorSurfaceUpdated(PenitentAudio __instance, Collider2D __0)
        {
            if (__instance == Core.Logic?.Penitent?.Audio)
                MovementAudio.TrackFloorContact(__0, isActive: true);
        }
    }

    [HarmonyPatch(typeof(PenitentAudio), "FloorSensorListenerOnExit")]
    internal static class PenitentFloorContactExitPatch
    {
        [HarmonyPostfix]
        private static void AfterFloorContactExit(PenitentAudio __instance, Collider2DParam __1)
        {
            if (__instance == Core.Logic?.Penitent?.Audio)
                MovementAudio.TrackFloorContact(__1.Collider2DArg, isActive: false);
        }
    }

    internal static class WeaponHitAudio
    {
        internal const string Prefix = "coop/weapon-hit/";
        private static readonly FieldInfo DirtValue = AccessTools.Field(typeof(EntityAudio), "DirtValue");

        internal static bool IsWeaponHit(string key) => key == "PenitentSimpleEnemyHit" || key == "PenitentHeavyEnemyHit" ||
            key == "PenitentComboHit" || key == "PenitentComboHitUp" || key == "PenitentComboHitDown" ||
            key == "PenitentRangeAttackHit";

        internal static bool IsSwordHit(string key) => IsWeaponHit(key) && key != "PenitentRangeAttackHit";

        internal static string Encode(string key, PenitentAudio audio)
        {
            if (DirtValue?.GetValue(audio) is not float dirt || !(dirt >= 0f && dirt <= 1f))
                return key;
            return Prefix + key + "/" + dirt.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        }

        internal static bool TryDecode(string message, out string key, out float dirt)
        {
            key = null;
            dirt = 0f;
            int separator = message.IndexOf('/', Prefix.Length);
            if (separator < 0)
                return false;
            key = message.Substring(Prefix.Length, separator - Prefix.Length);
            return IsWeaponHit(key) &&
                InteractableSoundSync.TryNumber(message.Substring(separator + 1), out dirt) && dirt >= 0f && dirt <= 1f;
        }
    }

    // Forward one-shot audio and lifecycle events for remote player effects.
    [HarmonyPatch]
    internal static class PenitentAudioSyncPatch
    {
        private static readonly Dictionary<string, string> EventFields = new()
        {
            ["PlayFootStep"] = "FootStepEventKey",
            ["PlayIdleModeSword"] = "IdleModeSword",
            ["EmptyFlask"] = "EmptyFlaskEventKey",
            ["PlayJumpSound"] = "JumpEventKey",
            ["PlayRunStopSound"] = "RunStopEventKey",
            ["PlayLandingSound"] = "LandingEventKey",
            ["PlayLandingForward"] = "LandingForwardEventKey",
            ["ClimbLadder"] = "ClimbLadderEventKey",
            ["GrabCliffLede"] = "HangCliffEventKey",
            ["ClimbCliffLede"] = "ClimbCliffEventKey",
            ["JumpOff"] = "JumpOffEventKey",
            ["SlidingLadderLanding"] = "SlidingLadderLandingEventKey",
            ["PlayStartDialogue"] = "StartDialogue",
            ["PlayEndDialogue"] = "EndDialogue",
            ["PlayRangeAttack"] = "RangeAttack",
            ["PlayRangeAttackHit"] = "=PenitentRangeAttackHit",
            ["PlayBasicAttack1"] = "BasicAttack1EventKey",
            ["PlayBasicAttack2"] = "BasicAttack2EventKey",
            ["PlayHeavyAttack"] = "PenitentHeavyAttackEventKey",
            ["PlayAirAttack1"] = "BasicAirAttack1EventKey",
            ["PlayAirAttack2"] = "BasicAirAttack2EventKey",
            ["PlayLoadedChargedAttack"] = "LoadedChargedAttackEventKey",
            ["PlayReleaseChargedAttack"] = "ReleaseChargedAttackEventKey",
            ["PlayStartParry"] = "StartParryEventKey",
            ["PlayParryAttack"] = "ParryEventKey",
            ["PlaySimpleHitToEnemy"] = "=PenitentSimpleEnemyHit",
            ["PlayHeavyHitToEnemy"] = "=PenitentHeavyEnemyHit",
            ["PlayComboHit"] = "=PenitentComboHit",
            ["PlayComboHitUp"] = "=PenitentComboHitUp",
            ["PlayComboHitDown"] = "=PenitentComboHitDown",
            ["PlayDeath"] = "DeathEventKey",
            ["PlayDeathSpikes"] = "DeathBySpikesEventKey",
            ["PlayDeathFall"] = "DeathByFallEventKey",
            ["PlayOverthrow"] = "OverthrowEventKey",
            ["PlayPushBack"] = "PushBackEventKey",
            ["PlaySimpleDamage"] = "SimpleEnemyDamageEventKey",
            ["PlayHeavyDamage"] = "HeavyEnemyDamageEventKey",
            ["PlayUnHangFromWall"] = "=PenitentUnHangFromWall",
            ["PlayHardLanding"] = "HardLanding",
            ["PlayVerticalAttackStart"] = "VerticalAttackStart",
            ["PlayVerticalAttackFalling"] = "VerticalAttackFalling",
            ["PlayVerticalAttackLanding"] = "VerticalAttackLanding",
            ["PlayFinishingComboDown"] = "ComboHitDown",
            ["ActivatePrayer"] = "PenitentActivatePrayerEventKey",
            ["PrayerInvincibility"] = "PrayerInvincibilityEventKey"
        };

        private static readonly Dictionary<string, string> ActionEvents = new()
        {
            ["PlayDashSound"] = "coop/dash/start",
            ["StopDashSound"] = "coop/dash/stop",
            ["PlayParryHit"] = "coop/parry/hit",
            ["StopParryFx"] = "coop/parry/stop",
            ["UseFlask"] = "coop/flask/sound/start",
            ["StopUseFlask"] = "coop/flask/sound/stop",
            ["HealingExplosion"] = "coop/flask/burst",
            ["PlayIdleModeBlood"] = "coop/idle/start",
            ["StopIdleModeBlood"] = "coop/idle/stop"
        };

        internal static bool Handles(string method) => EventFields.ContainsKey(method) || ActionEvents.ContainsKey(method);
        internal static bool IsForwarding { get; private set; }

        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            foreach (string methodName in System.Linq.Enumerable.Concat(EventFields.Keys, ActionEvents.Keys))
            {
                System.Reflection.MethodInfo method = AccessTools.Method(typeof(PenitentAudio), methodName, Type.EmptyTypes);
                if (method != null && method.GetParameters().Length == 0)
                    yield return method;
            }
        }

        private static void Prefix(PenitentAudio __instance, System.Reflection.MethodBase __originalMethod, out bool __state)
        {
            __state = IsForwarding;
            Multiplayer multiplayer = Main.Multiplayer;
            if (__instance == null || multiplayer == null || !multiplayer.NetworkManager.IsConnected ||
                Core.Logic?.Penitent == null || Core.Logic.Penitent.Audio != __instance)
                return;

            if (ActionEvents.TryGetValue(__originalMethod.Name, out string action))
            {
                // PlayParryHit stops its previous instance internally. StartSound does
                // the same on the receiver, so only forward independent stops.
                if (__originalMethod.Name == "StopParryFx" && __state)
                    return;
                IsForwarding = true;
                if (__originalMethod.Name != "PlayDashSound")
                    multiplayer.PlayerAudioSyncManager.Send(action);
                return;
            }
            if (!EventFields.TryGetValue(__originalMethod.Name, out string fieldName))
                return;

            string eventName = fieldName.StartsWith("=", StringComparison.Ordinal)
                ? fieldName.Substring(1) : AccessTools.Field(typeof(PenitentAudio), fieldName)?.GetValue(__instance) as string;
            if (string.IsNullOrEmpty(eventName) || WeaponHitAudio.IsSwordHit(eventName))
                return;
            IsForwarding = true;
            if (MovementAudio.IsMovementSound(eventName))
                eventName = MovementAudio.Encode(eventName, __instance);
            else if (WeaponHitAudio.IsWeaponHit(eventName))
                eventName = WeaponHitAudio.Encode(eventName, __instance);
            multiplayer.PlayerAudioSyncManager.Send(eventName);
        }

        private static void Finalizer(bool __state) => IsForwarding = __state;

        private static void Postfix(PenitentAudio __instance, MethodBase __originalMethod)
        {
            // The original start method stops the previous dash sound first.
            var multiplayer = Main.Multiplayer;
            if (__originalMethod.Name == "PlayDashSound" &&
                multiplayer?.NetworkManager.IsConnected == true &&
                Core.Logic?.Penitent?.Audio == __instance)
                multiplayer.PlayerAudioSyncManager.Send(ActionEvents[__originalMethod.Name]);
        }
    }

    [HarmonyPatch]
    internal static class HealingAuraSyncPatch
    {
        private static readonly Dictionary<string, string> Actions = new()
        {
            [nameof(HealingAura.StartAura)] = "coop/flask/start",
            [nameof(HealingAura.StopAura)] = "coop/flask/stop"
        };

        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            foreach (string method in Actions.Keys)
                yield return AccessTools.Method(typeof(HealingAura), method);
        }

        private static void Postfix(HealingAura __instance, System.Reflection.MethodBase __originalMethod)
        {
            var multiplayer = Main.Multiplayer;
            if (multiplayer?.NetworkManager.IsConnected != true)
                return;

            // A sync failure must not interrupt the game's healing lifecycle.
            try
            {
                if (RemotePlayerActionEffects.GetLiveHealingAura(Core.Logic?.Penitent?.Healing) == __instance)
                    multiplayer.PlayerAudioSyncManager.Send(Actions[__originalMethod.Name]);
            }
            catch (Exception exception)
            {
                ModLog.Warn($"[CoopAudio] Could not sync healing aura '{__originalMethod.Name}': {exception.Message}");
            }
        }
    }

    [HarmonyPatch(typeof(HealingAura), nameof(HealingAura.PlayHealingExplosion))]
    internal static class RemoteHealingAuraSoundPatch
    {
        // The prefab's animation event calls the local Penitent's audio.
        // Remote healing audio is received through its own network event.
        private static bool Prefix(HealingAura __instance) =>
            __instance.GetComponentInParent<RemotePlayerActionEffects>() == null;
    }

}
