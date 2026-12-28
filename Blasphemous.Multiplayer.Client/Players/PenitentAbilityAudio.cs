
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using Blasphemous.Multiplayer.Client.Players;
using FMOD.Studio;
using Framework.Managers;
using Gameplay.GameControllers.Enemies.BellGhost;
using Gameplay.GameControllers.Penitent.Abilities;
using Gameplay.GameControllers.Penitent.Attack;
using Gameplay.GameControllers.Penitent.Audio;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Audio;

internal sealed class PenitentAbilityAudio : MonoBehaviour
{
    internal const string Prefix = "coop/ability-loop/";
    private const float RefreshInterval = 0.1f;
    private const float Timeout = 0.65f;

    private sealed class LocalLoop
    {
        internal string Id;
        internal bool WasPlaying;
    }

    private sealed class RemoteLoop
    {
        internal EventInstance Sound;
        internal string Path;
        internal Vector3 Point;
        internal float Expires;
    }

    private static readonly FieldInfo ChargeInstance =
        AccessTools.Field(typeof(PenitentAudio), "_chargedAttackEventInstance");
    private static readonly FieldInfo PrayerInstance = AccessTools.Field(typeof(PrayerUse), "audioInstance");
    private static readonly FieldInfo PrayerParameter = AccessTools.Field(typeof(PrayerUse), "soundEventParameter");
    private static readonly FieldInfo PrayerLaunched = AccessTools.Field(typeof(PrayerUse), "soundEventLaunched");
    private static readonly FieldInfo FlightInstance =
        AccessTools.Field(typeof(RangeAttackProjectile), "_rangeAttackFlightAudioInstance");
    private static readonly FieldInfo WeaponFlightInstance =
        AccessTools.Field(typeof(ProjectileWeapon), "_ghostBulletFlightAudioInstance");
    private static readonly FieldInfo WeaponFlightSound =
        AccessTools.Field(typeof(ProjectileWeapon), "flightSound");

    private static readonly LocalLoop Charge = new() { Id = "charge" };
    private static readonly LocalLoop Prayer = new() { Id = "prayer" };
    private static readonly Dictionary<RangeAttackProjectile, LocalLoop> Flights = new();
    private static readonly List<RangeAttackProjectile> Retired = new();
    private static readonly Dictionary<ProjectileWeapon, LocalLoop> WeaponFlights = new();
    private static readonly List<ProjectileWeapon> RetiredWeapons = new();
    private static float _nextSample;
    private static int _nextFlight;
    private static int _nextWeaponFlight;

    private readonly Dictionary<string, RemoteLoop> _loops = new();
    private readonly List<string> _expired = new();

    internal static void ObserveBloodProjectile(RangeAttackProjectile projectile)
    {
        if (projectile == null)
            return;
        if (Flights.TryGetValue(projectile, out var old))
            SendStop(old);
        Flights[projectile] = new LocalLoop { Id = "blood" + (++_nextFlight).ToString(CultureInfo.InvariantCulture) };
    }

    internal static bool IsLocalBloodProjectile(RangeAttackProjectile projectile) =>
        projectile != null && Flights.ContainsKey(projectile);

    internal static void ObserveWeaponProjectile(ProjectileWeapon weapon)
    {
        if (weapon == null)
            return;
        if (WeaponFlights.TryGetValue(weapon, out var old))
            SendStop(old);
        WeaponFlights[weapon] = new LocalLoop
        {
            Id = "weapon" + (++_nextWeaponFlight).ToString(CultureInfo.InvariantCulture)
        };
    }

    internal static void RetireBloodProjectile(RangeAttackProjectile projectile)
    {
        if (!Flights.TryGetValue(projectile, out var loop))
            return;
        SendStop(loop);
        Flights.Remove(projectile);
    }

    internal static void ClearRoom()
    {
        Charge.WasPlaying = false;
        Prayer.WasPlaying = false;
        Flights.Clear();
        Retired.Clear();
        WeaponFlights.Clear();
        RetiredWeapons.Clear();
        _nextSample = 0f;
    }

    internal static void UpdateLocal()
    {
        var multiplayer = Main.Multiplayer;
        var player = Core.Logic?.Penitent;
        if (!multiplayer.NetworkManager.IsConnected || !multiplayer.CurrentlyInLevel || player == null ||
            Core.LevelManager?.InsideChangeLevel != false || Time.unscaledTime < _nextSample)
            return;

        _nextSample = Time.unscaledTime + RefreshInterval;
        Sample(Charge, ReadInstance(ChargeInstance, player.Audio), player.transform.position);
        var prayer = player.PrayerCast;
        string parameter = prayer != null ? PrayerParameter?.GetValue(prayer) as string : null;
        bool launched = prayer != null && PrayerLaunched?.GetValue(prayer) is true;
        Sample(Prayer, ReadInstance(PrayerInstance, prayer), player.transform.position, parameter, launched);

        foreach (var entry in Flights)
        {
            var projectile = entry.Key;
            if (projectile == null || !projectile.gameObject.activeInHierarchy)
            {
                SendStop(entry.Value);
                Retired.Add(projectile);
                continue;
            }
            Sample(entry.Value, ReadInstance(FlightInstance, projectile), projectile.transform.position);
        }
        foreach (var projectile in Retired)
            Flights.Remove(projectile);
        Retired.Clear();

        foreach (var entry in WeaponFlights)
        {
            var weapon = entry.Key;
            if (weapon == null || !weapon.gameObject.activeInHierarchy)
            {
                SendStop(entry.Value);
                RetiredWeapons.Add(weapon);
                continue;
            }
            Sample(entry.Value, ReadInstance(WeaponFlightInstance, weapon), weapon.transform.position,
                fallbackPath: WeaponFlightSound?.GetValue(weapon) as string);
        }
        foreach (var weapon in RetiredWeapons)
            WeaponFlights.Remove(weapon);
        RetiredWeapons.Clear();
    }

    private static EventInstance ReadInstance(FieldInfo field, object source) =>
        source != null && field?.GetValue(source) is EventInstance sound ? sound : default;

    private static void Sample(LocalLoop loop, EventInstance sound, Vector3 point, string parameter = null,
        bool enabled = false, string fallbackPath = null)
    {
        if (!sound.isValid() || sound.getPlaybackState(out var state) != FMOD.RESULT.OK ||
            (state != PLAYBACK_STATE.PLAYING && state != PLAYBACK_STATE.STARTING && state != PLAYBACK_STATE.SUSTAINING))
        {
            if (!string.IsNullOrEmpty(fallbackPath))
            {
                SendSnapshot(loop, fallbackPath, point, 0, parameter, enabled);
                return;
            }
            SendStop(loop);
            return;
        }

        if (sound.getDescription(out var description) != FMOD.RESULT.OK ||
            description.getPath(out string path) != FMOD.RESULT.OK || string.IsNullOrEmpty(path))
            return;

        if (sound.getTimelinePosition(out int timeline) != FMOD.RESULT.OK)
            timeline = 0;
        SendSnapshot(loop, path, point, timeline, parameter, enabled);
    }

    private static void SendSnapshot(LocalLoop loop, string path, Vector3 point, int timeline,
        string parameter, bool enabled)
    {
        loop.WasPlaying = true;
        Send(string.Format(CultureInfo.InvariantCulture, "{0}/{1}/{2:0.###}/{3:0.###}/{4:0.###}/{5}/{6}/{7}",
            loop.Id, Encode(path), point.x, point.y, point.z, timeline, Encode(parameter ?? string.Empty), enabled ? 1 : 0));
    }

    private static void SendStop(LocalLoop loop)
    {
        if (loop.WasPlaying)
            Send("end/" + loop.Id);
        loop.WasPlaying = false;
    }

    private static void Send(string message) => Main.Multiplayer.NetworkManager.SendPlayerAudio(Prefix + message);

    internal static void Receive(OtherPlayerScript player, string message)
    {
        string[] parts = message.Substring(Prefix.Length).Split('/');
        var receiver = player.GetComponent<PenitentAbilityAudio>();
        if (parts.Length == 2 && parts[0] == "end")
        {
            receiver?.Stop(parts[1]);
            return;
        }
        if (parts.Length != 8)
            return;
        if (receiver == null)
            receiver = player.gameObject.AddComponent<PenitentAbilityAudio>();
        receiver.Apply(parts);
    }

    private void Apply(string[] parts)
    {
        if (!InteractableSoundSync.TryNumber(parts[2], out float x) ||
            !InteractableSoundSync.TryNumber(parts[3], out float y) ||
            !InteractableSoundSync.TryNumber(parts[4], out float z) ||
            !int.TryParse(parts[5], out int timeline) || timeline < 0 || Core.Audio == null)
            return;

        string path = Decode(parts[1]), parameter = Decode(parts[6]);
        if (string.IsNullOrEmpty(path) || parameter == null)
            return;
        Vector3 point = new Vector3(x, y, z);
        string id = parts[0];
        if (_loops.TryGetValue(id, out var loop) && loop.Path != path)
        {
            Stop(id);
            loop = null;
        }

        bool needsStart = loop == null;
        if (needsStart)
        {
            if (_loops.Count >= 24)
                return;
            var sound = Core.Audio.CreateEvent(path, point);
            if (!sound.isValid())
                return;
            loop = new RemoteLoop { Sound = sound, Path = path };
            _loops.Add(id, loop);
            if (timeline > 0)
                loop.Sound.setTimelinePosition(timeline);
        }

        loop.Point = point;
        loop.Expires = Time.unscaledTime + Timeout;
        if (parameter.Length > 0)
            loop.Sound.setParameterValue(parameter, parts[7] == "1" ? 1f : 0f);
        PlayerAudioSyncManager.ApplySpatialAudio(loop.Sound, point);
        if (needsStart)
            loop.Sound.start();
    }

    private void LateUpdate()
    {
        foreach (var entry in _loops)
        {
            if (Time.unscaledTime >= entry.Value.Expires)
                _expired.Add(entry.Key);
            else
                PlayerAudioSyncManager.ApplySpatialAudio(entry.Value.Sound, entry.Value.Point);
        }
        foreach (string id in _expired)
            Stop(id);
        _expired.Clear();
    }

    private void Stop(string id)
    {
        if (!_loops.TryGetValue(id, out var loop))
            return;
        Release(loop);
        _loops.Remove(id);
    }

    private void OnDestroy()
    {
        foreach (var loop in _loops.Values)
            Release(loop);
    }

    private static void Release(RemoteLoop loop)
    {
        if (!loop.Sound.isValid())
            return;
        loop.Sound.stop(FMOD.Studio.STOP_MODE.ALLOWFADEOUT);
        loop.Sound.release();
    }

    private static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).Replace('/', '_');

    private static string Decode(string value)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(value.Replace('_', '/'))); }
        catch (FormatException) { return null; }
    }
}

