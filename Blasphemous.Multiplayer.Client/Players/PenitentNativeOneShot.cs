
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.ModdingAPI;
using Framework.Managers;
using Gameplay.GameControllers.Enemies.BellGhost;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Entities.Audio;
using Gameplay.GameControllers.Penitent.Audio;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Audio;

[HarmonyPatch]
internal static class PenitentNativeOneShot
{
    internal const string Prefix = "coop/penitent-one-shot/";
    private static int _nativeAudioScope;
    private static bool _forwarding;
    internal static bool TracingGlass =>
        Main.Multiplayer?.NetworkManager?.IsConnected == true &&
        Core.LevelManager?.currentLevel?.LevelName == BreakableSyncManager.GlassRoom;

    [HarmonyPatch]
    private static class AdditionalPenitentAudio
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var method in typeof(PenitentAudio).GetMethods(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (!method.IsAbstract && method.Name.StartsWith("Play", StringComparison.Ordinal) &&
                    !PenitentAudioSyncPatch.Handles(method.Name))
                    yield return method;
        }

        private static void Prefix(PenitentAudio __instance, out bool __state)
        {
            __state = Main.Multiplayer?.NetworkManager?.IsConnected == true && Core.Logic?.Penitent?.Audio == __instance;
            if (__state)
                _nativeAudioScope++;
        }

        private static void Finalizer(bool __state)
        {
            if (__state)
                _nativeAudioScope--;
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(EntityAudio), "PlayOneShotEvent")]
    private static void OnUnlistedPenitentEvent(EntityAudio __instance, string __0, out Vector3? __state)
    {
        __state = SwordImpactSync.AudioPoint;
        var penitent = Core.Logic?.Penitent;
        if (TracingGlass && penitent != null && penitent.Audio == __instance && !__instance.Mute &&
            WeaponHitAudio.IsWeaponHit(__0))
            ModLog.Info($"[CoopDiag][Glass] Native Penitent hit audio {WeaponHitAudio.Encode(__0, penitent.Audio)}");
        if (penitent == null || penitent.Audio != __instance || __instance.Mute ||
            PenitentAudioSyncPatch.IsForwarding || Main.Multiplayer?.NetworkManager?.IsConnected != true ||
            string.IsNullOrEmpty(__0))
            return;
        if (WeaponHitAudio.IsSwordHit(__0))
        {
            SwordImpactSync.AudioPoint = __state ?? SwordImpactSync.WeaponAudioPoint(penitent.transform.position);
            return;
        }
        string message = MovementAudio.IsMovementSound(__0) ? MovementAudio.Encode(__0, penitent.Audio) :
            WeaponHitAudio.IsWeaponHit(__0) ? WeaponHitAudio.Encode(__0, penitent.Audio) : __0;
        Main.Multiplayer.NetworkManager.SendPlayerAudio(message);
    }

    [HarmonyFinalizer]
    [HarmonyPatch(typeof(EntityAudio), "PlayOneShotEvent")]
    private static void FinishPenitentEvent(Vector3? __state) => SwordImpactSync.AudioPoint = __state;

    [HarmonyPatch(typeof(ProjectileWeapon), "PlayExplosionSound")]
    private static class LocalProjectileExplosion
    {
        private static void Prefix(ProjectileWeapon __instance, string ___explosionSound, out bool __state)
        {
            __state = _forwarding;
            var penitent = Core.Logic?.Penitent;
            if (penitent == null || string.IsNullOrEmpty(___explosionSound) ||
                Main.Multiplayer?.NetworkManager?.IsConnected != true ||
                !(__instance.AttackingEntity == penitent.gameObject ||
                  PenitentSkillVisualSync.IsLocalAttackEffect(__instance.gameObject)))
                return;

            // The original sound is gated by the caster's camera. The observer uses its own viewport.
            _forwarding = true;
            SendAt(___explosionSound, __instance.transform.position, path: true);
        }

        private static void Finalizer(bool __state) => _forwarding = __state;
    }

    [HarmonyPatch]
    private static class ScopedFmodPlayback
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            var type = typeof(FMODAudioManager);
            yield return AccessTools.Method(type, "PlayOneShot", new[] { typeof(string), typeof(Vector3) });
            yield return AccessTools.Method(type, "EventOneShotPanned", new[] { typeof(string), typeof(Vector3) });
            yield return AccessTools.Method(type, "EventOneShotPanned",
                new[] { typeof(string), typeof(Vector3), typeof(FMOD.Studio.EventInstance).MakeByRefType() });
            yield return AccessTools.Method(type, "PlaySfxOnCatalog", new[] { typeof(string) });
            yield return AccessTools.Method(type, "PlaySfxOnCatalog", new[] { typeof(string), typeof(float) });
            yield return AccessTools.Method(type, "PlaySfx", new[] { typeof(string), typeof(float) });
            yield return AccessTools.Method(type, "PlaySfxAtPosition", new[] { typeof(string), typeof(Vector2), typeof(float) });
            yield return AccessTools.Method(typeof(FMODUnity.RuntimeManager), "PlayOneShot", new[] { typeof(string), typeof(Vector3) });
            yield return AccessTools.Method(typeof(FMODUnity.RuntimeManager), "PlayOneShotAttached", new[] { typeof(string), typeof(GameObject) });
        }

        private static void Prefix(MethodBase __originalMethod, object[] __args, out bool __state)
        {
            __state = _forwarding;
            if (__originalMethod.Name == "EventOneShotPanned" && __args[0] is string defense &&
                NativeDefenseScope.OwnsSound(defense) && __args[1] is Vector3 origin)
            {
                _forwarding = true;
                SendAt(defense, origin, path: true);
                return;
            }

            var penitent = Core.Logic?.Penitent;
            var enemy = PenitentSkillVisualSync.InNativeSkillImpact ? null : EnemyNativeEffects.Emitter;
            if (_forwarding || PenitentAudioSyncPatch.IsForwarding || SwordImpactSync.AudioPoint.HasValue ||
                (_nativeAudioScope == 0 && !PenitentSkillVisualSync.InNativeSkill && enemy == null) ||
                enemy != null ||
                Main.Multiplayer?.NetworkManager?.IsConnected != true || penitent == null ||
                !(__args[0] is string key) || string.IsNullOrEmpty(key))
                return;

            _forwarding = true;
            Vector3 point = (enemy ?? PenitentSkillVisualSync.EffectSource ?? penitent.transform).position;
            float delay = 0f;
            if (__args.Length > 1 && __args[1] is Vector3 requested && requested != Vector3.zero)
                point = requested;
            else if (__args.Length > 1 && __args[1] is Vector2 point2D)
                point = new Vector3(point2D.x, point2D.y, point.z);
            else if (__args.Length > 1 && __args[1] is GameObject emitter && emitter != null)
                point = emitter.transform.position;
            else if (__args.Length > 1 && __args[1] is float seconds)
                delay = Mathf.Clamp(seconds, 0f, 5f);
            bool path = __originalMethod.Name == "PlayOneShot" || __originalMethod.Name == "EventOneShotPanned" ||
                __originalMethod.Name == "PlaySfx" || __originalMethod.Name == "PlaySfxAtPosition" ||
                __originalMethod.Name == "PlayOneShotAttached" ||
                key.StartsWith("event:/", StringComparison.OrdinalIgnoreCase);
            if (enemy != null)
                UniversalProjectileSync.SendSound(key, point, path, delay);
            else
                SendAt(key, point, path, delay);
        }

        private static void Finalizer(bool __state) => _forwarding = __state;
    }

    internal static void SendAt(string key, Vector3 point, bool path = false, float delay = 0f)
    {
        if (string.IsNullOrEmpty(key))
            return;
        path |= key.StartsWith("event:/", StringComparison.OrdinalIgnoreCase);
        string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(key)).Replace('/', '_');
        Main.Multiplayer.NetworkManager.SendPlayerAudio(Prefix + string.Format(CultureInfo.InvariantCulture,
            "{0}/{1:0.###}/{2:0.###}/{3:0.###}/{4:0.###}/{5}", path ? 1 : 0, point.x, point.y, point.z, delay, encoded));
    }

    internal static void Receive(OtherPlayerScript player, string message)
    {
        string[] parts = message.Substring(Prefix.Length).Split('/');
        if (parts.Length != 6 || (parts[0] != "0" && parts[0] != "1") ||
            !InteractableSoundSync.TryNumber(parts[1], out float x) ||
            !InteractableSoundSync.TryNumber(parts[2], out float y) ||
            !InteractableSoundSync.TryNumber(parts[3], out float z) ||
            !InteractableSoundSync.TryNumber(parts[4], out float delay) || delay < 0f || delay > 5f)
            return;

        string key;
        try { key = Encoding.UTF8.GetString(Convert.FromBase64String(parts[5].Replace('_', '/'))); }
        catch (FormatException) { return; }
        if (key.Length == 0)
            return;

        Vector3 point = new Vector3(x, y, z);
        bool path = parts[0] == "1";
        if (delay > 0f)
            player.StartCoroutine(PlayAfterDelay(key, point, path, delay));
        else
            Play(key, point, path);
    }

    private static IEnumerator PlayAfterDelay(string key, Vector3 point, bool path, float delay)
    {
        yield return new WaitForSecondsRealtime(delay);
        Play(key, point, path);
    }

    private static void Play(string key, Vector3 point, bool path)
    {
        if (Core.Audio == null)
            return;
        var sound = path ? Core.Audio.CreateEvent(key, point) : Core.Audio.CreateCatalogEvent(key, point);
        PlayerAudioSyncManager.PlaySpatialOneShot(sound, point);
    }
}

