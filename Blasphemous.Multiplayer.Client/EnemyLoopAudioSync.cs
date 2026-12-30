using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.Audio;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Common;
using FMOD.Studio;
using Framework.Managers;
using Gameplay.GameControllers.Enemies.Pietat;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Blasphemous.Multiplayer.Client;

internal static class EnemyLoopAudioSync
{
    private const float RefreshInterval = 0.1f;
    private const float DiscoveryInterval = 0.75f;
    private const float RemoteTimeout = Protocol.EnemyAudioLoopTimeoutMs / 1000f;
    private const float WorldReplayWindow = 0.35f;
    private const string UnityPrefix = "unity:";

    private sealed class LocalSound
    {
        internal string Id;
        internal string WorldKey;
        internal bool Share = true;
        internal bool Muted;
        internal FMOD.ATTRIBUTES_3D? NativeAttributes;
        internal float? NativeDistance;
        internal float? NativePanning;
        internal EventInstance Sound;
        internal AudioSource Source;
        internal AudioClip Clip;
        internal string Path;
        internal string EncodedPath;
        internal Transform Emitter;
        internal bool FollowEmitter;
        internal Vector3 Point;
        internal Vector3 EmitterOffset;
        internal int Duration;
        internal int[] Parameters;
        internal float StartGraceUntil;
        internal float NativeVolume = 1f;
        internal bool MixLocally;
        internal bool Sent;
    }

    private sealed class RemoteSound
    {
        internal EventInstance Sound;
        internal AudioSource Source;
        internal string Path;
        internal Vector3 Point;
        internal float UnityVolume = 1f;
        internal float Expires;
        internal float RestartAfter;
        internal string WorldKey;
        internal float StartedAt;
    }

    private static readonly Dictionary<Type, FieldInfo[]> EventFields = new();
    private static readonly Dictionary<string, int[]> ParameterIndices = new();
    private static readonly Dictionary<IntPtr, LocalSound> Local = new();
    private static readonly Dictionary<AudioSource, LocalSound> LocalUnity = new();
#if COOP_DEBUG_TOOLS
    private static readonly Dictionary<string, string> IdleLoopTrace = new();
#endif
    private static readonly FieldInfo PietatSource = AccessTools.Field(typeof(Pietat), "pietatAudioSource");
    private static readonly Dictionary<KeyValuePair<string, string>, RemoteSound> Remote = new();
    private static readonly Dictionary<string, float> RetryAt = new();
    private static readonly Dictionary<string, float> RecentWorldOneShots = new();
    private static readonly List<string> ExpiredWorldOneShots = new();
    private static readonly HashSet<string> LoggedSend = new();
    private static readonly HashSet<string> LoggedPlay = new();
    private static readonly HashSet<string> LoggedMissing = new();
    private static readonly List<IntPtr> ExpiredLocal = new();
    private static readonly List<AudioSource> ExpiredUnity = new();
    private static readonly List<KeyValuePair<string, string>> ExpiredRemote = new();
    private static float _nextRemoteSpatial;
    private static float _nextSample;
    private static float _nextDiscovery;
    private static bool _requestedSnapshot;
    private static int _nextId;

    internal static int RoomEpoch { get; private set; }

    internal static void Update()
    {
        if (EnemySync.CanShareAudio)
        {
            if (!_requestedSnapshot && Core.Audio != null)
                _requestedSnapshot = EnemySync.TrySendAudio("audio-ready");
            UpdateLocal();
        }
        UpdateRemote();
    }

    private static void UpdateLocal()
    {
        float now = Time.unscaledTime;
        if (now < _nextSample)
            return;
        _nextSample = now + RefreshInterval;
        if (now >= _nextDiscovery)
        {
            _nextDiscovery = now + DiscoveryInterval;
            DiscoverPlaying();
            WorldNativeAudioSync.DiscoverLoops();
            PruneWorldOneShots(now);
        }

        foreach (var entry in Local)
        {
            LocalSound sound = entry.Value;
            if (IsPlaying(sound.Sound))
            {
                sound.StartGraceUntil = 0f;
                sound.Sound.getTimelinePosition(out int timeline);
                Publish(sound, timeline);
            }
            else if (now >= sound.StartGraceUntil)
                ExpiredLocal.Add(entry.Key);
        }
        foreach (IntPtr handle in ExpiredLocal)
        {
            var ended = Local[handle];
            SendStop(ended);
            if (ended.WorldKey != null)
                RestoreLocalVolume(ended);
            Local.Remove(handle);
        }
        ExpiredLocal.Clear();

        foreach (var entry in LocalUnity)
        {
            AudioSource source = entry.Key;
            if (source != null && source.isPlaying && source.clip == entry.Value.Clip &&
                source.loop == (entry.Value.Duration < 0))
                Publish(entry.Value, Mathf.RoundToInt(source.time * 1000f));
            else if (now >= entry.Value.StartGraceUntil)
                ExpiredUnity.Add(source);
        }
        foreach (var source in ExpiredUnity)
        {
            SendStop(LocalUnity[source]);
            LocalUnity.Remove(source);
        }
        ExpiredUnity.Clear();
    }

    private static void DiscoverPlaying()
    {
        // Audio discovery includes bosses and enemies outside the movement replication registry.
        foreach (var enemy in Object.FindObjectsOfType<Enemy>())
        {
            bool discoverUnityLoops = !enemy.Dead && EnemySync.CanRecoverIdleAudio(enemy);
            foreach (var audio in enemy.GetComponentsInChildren<Component>(false))
            {
                if (audio == null)
                    continue;
                EnemyIdleAudioSync.Recover(enemy, audio);
                if (discoverUnityLoops && audio is AudioSource ambient && ambient.loop && ambient.isPlaying &&
                    !LocalUnity.ContainsKey(ambient) && ambient.GetComponentInParent<Enemy>() == enemy)
                    TrackUnity(ambient);

                foreach (var field in GetEventFields(audio.GetType()))
                {
                    object value = field.GetValue(audio);
                    if (value is EventInstance sound)
                    {
#if COOP_DEBUG_TOOLS
                        if (IsIdleLoopField(field.Name))
                            TraceIdleLoop(enemy, audio, field, sound);
#endif
                        Discover(sound, audio.transform, enemy);
                    }
                    else if (value is IEnumerable<EventInstance> sounds)
                        foreach (var instance in sounds)
                        {
#if COOP_DEBUG_TOOLS
                            if (IsIdleLoopField(field.Name))
                                TraceIdleLoop(enemy, audio, field, instance);
#endif
                            Discover(instance, audio.transform, enemy);
                        }
                }
            }
            if (enemy is Pietat pietat && PietatSource?.GetValue(pietat) is AudioSource source &&
                source != null && source.isPlaying && !LocalUnity.ContainsKey(source))
                TrackUnity(source);
        }
        EnemyIdleAudioSync.Prune();

        foreach (var weapon in UniversalProjectileSync.TrackedEnemyProjectiles)
            if (weapon != null && weapon.gameObject.activeInHierarchy)
            {
                Enemy owner = UniversalProjectileSync.OwnerOf(weapon) as Enemy;
                foreach (var field in GetEventFields(weapon.GetType()))
                    if (field.GetValue(weapon) is EventInstance sound)
                        Discover(sound, weapon.transform, owner);
            }
    }

    internal static bool IsPlaying(EventInstance sound) =>
        sound.isValid() && sound.getPlaybackState(out PLAYBACK_STATE state) == FMOD.RESULT.OK &&
        state != PLAYBACK_STATE.STOPPED;

    private static void Discover(EventInstance sound, Transform emitter, Enemy owner)
    {
        if (!IsPlaying(sound) || sound.getDescription(out var description) != FMOD.RESULT.OK ||
            description.getPath(out string path) != FMOD.RESULT.OK ||
            !EnemyNativeEventStart.IsShareablePath(path, hasOwner: true))
            return;

        bool mixLocally = EnemySync.IsAuthoritativeEnemy(owner);
        if (Local.TryGetValue(sound.handle, out var tracked))
        {
            // A start missed by the Harmony scope may already be registered without local
            // mixing. Upgrade it when discovery identifies its authoritative enemy owner.
            if (!mixLocally || tracked.MixLocally)
                return;

            tracked.MixLocally = true;
            if (sound.getVolume(out float nativeVolume, out _) == FMOD.RESULT.OK)
                tracked.NativeVolume = nativeVolume;
            if (emitter != null)
            {
                tracked.Emitter = emitter;
                tracked.Point = GetPoint(sound, emitter);
                tracked.EmitterOffset = tracked.Point - emitter.position;
            }
            PlayerAudioSyncManager.ApplyLocalEnemyVolume(sound, tracked.Point, tracked.NativeVolume);
            ModLog.Info($"[CoopAudio][Enemy] Applied local screen-distance mix to '{path}' after discovery (localMix=true)");
            return;
        }

        TrackStarted(sound, description, emitter, path, alreadyPlaying: true, mixLocally: mixLocally);
    }

    internal static bool IsTracked(EventInstance sound) => Local.ContainsKey(sound.handle);

    internal static void TrackStarted(EventInstance sound, EventDescription description,
        Transform emitter, string path, bool alreadyPlaying = false, bool attached = false, bool mixLocally = false,
        string worldKey = null, bool share = true, Vector3? worldOrigin = null)
    {
        if (Local.TryGetValue(sound.handle, out var previous))
        {
            RestoreLocalVolume(previous);
            SendStop(previous);
            Local.Remove(sound.handle);
        }
        if (Local.Count >= 512 || description.isOneshot(out bool oneShot) != FMOD.RESULT.OK)
            return;

        int duration = -1;
        if (oneShot && description.getLength(out duration) != FMOD.RESULT.OK)
            duration = 0;

        Vector3 point = GetPoint(sound, emitter);
        if (worldOrigin.HasValue && emitter == null && point == Vector3.zero)
            point = worldOrigin.Value;
        string sequence = (++_nextId).ToString(CultureInfo.InvariantCulture);
        bool muted = worldKey != null && oneShot &&
            (HasRemoteWorldSound(worldKey, recentOnly: true) ||
             (!share && RecentWorldOneShots.TryGetValue(worldKey, out float replayUntil) && Time.unscaledTime < replayUntil));
        if (worldKey != null && !muted)
        {
            if (!oneShot)
                RetireWorldLoop(worldKey);
            StopRemoteWorldSounds(worldKey);
        }
        var tracked = new LocalSound
        {
            Id = worldKey == null ? sequence : worldKey + "." + sequence,
            WorldKey = worldKey,
            Share = share && !muted,
            Muted = muted,
            Sound = sound,
            Path = path,
            Emitter = emitter,
            FollowEmitter = !oneShot || attached,
            Point = point,
            EmitterOffset = emitter != null ? point - emitter.position : Vector3.zero,
            Duration = duration,
            Parameters = GetParameters(path, description),
            MixLocally = mixLocally,
            StartGraceUntil = Time.unscaledTime + 2f * RefreshInterval
        };
        if (mixLocally && sound.getVolume(out float nativeVolume, out _) == FMOD.RESULT.OK)
            tracked.NativeVolume = nativeVolume;
        if (worldKey != null)
        {
            if (sound.get3DAttributes(out var attributes) == FMOD.RESULT.OK)
                tracked.NativeAttributes = attributes;
            if (sound.getParameterValue("Distance", out float distance, out _) == FMOD.RESULT.OK)
                tracked.NativeDistance = distance;
            if (sound.getParameterValue("Panning", out float panning, out _) == FMOD.RESULT.OK)
                tracked.NativePanning = panning;
        }
        Local.Add(sound.handle, tracked);
        int timeline = 0;
        if (alreadyPlaying)
            sound.getTimelinePosition(out timeline);
        Publish(tracked, timeline);
    }

    private static void RetireWorldLoop(string worldKey)
    {
        // Keep mixing the old native handle until FMOD finishes its fade.
        foreach (var sound in Local.Values)
        {
            if (sound.WorldKey != worldKey || sound.Duration >= 0 || !sound.Share)
                continue;
            SendStop(sound);
            sound.Share = false;
            sound.Sent = false;
        }
    }

    internal static Vector3 GetPoint(EventInstance sound, Transform emitter)
    {
        if (sound.get3DAttributes(out var attributes) == FMOD.RESULT.OK)
        {
            var point = new Vector3(attributes.position.x, attributes.position.y, attributes.position.z);
            if (point != Vector3.zero || emitter == null)
                return point;
        }
        return emitter != null ? emitter.position : Vector3.zero;
    }

    internal static void TrackUnity(AudioSource source)
    {
        if (source == null || source.clip == null || !EnemySync.CanShareAudio)
            return;
        if (LocalUnity.TryGetValue(source, out var previous))
            SendStop(previous);

        var tracked = new LocalSound
        {
            Id = (++_nextId).ToString(CultureInfo.InvariantCulture),
            Source = source,
            Clip = source.clip,
            Path = UnityPrefix + source.clip.name,
            Emitter = source.transform,
            FollowEmitter = true,
            Point = source.transform.position,
            Duration = source.loop ? -1 : Mathf.RoundToInt(source.clip.length * 1000f),
            StartGraceUntil = Time.unscaledTime + 2f * RefreshInterval
        };
        LocalUnity[source] = tracked;
        Publish(tracked, Mathf.RoundToInt(source.time * 1000f));
    }

    private static int[] GetParameters(string path, EventDescription description)
    {
        if (ParameterIndices.TryGetValue(path, out var existing))
            return existing;

        var indices = new List<int>();
        if (description.getParameterCount(out int count) == FMOD.RESULT.OK)
            for (int i = 0; i < count; i++)
            {
                if (description.getParameterByIndex(i, out var parameter) != FMOD.RESULT.OK ||
                    parameter.type != PARAMETER_TYPE.GAME_CONTROLLED)
                    continue;
                string name = parameter.name;
                if (!string.Equals(name, "Panning", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(name, "Distance", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(name, "Spanish", StringComparison.OrdinalIgnoreCase))
                    indices.Add(parameter.index);
            }
        return ParameterIndices[path] = indices.ToArray();
    }

    private static FieldInfo[] GetEventFields(Type type)
    {
        if (EventFields.TryGetValue(type, out var fields))
            return fields;

        var found = new List<FieldInfo>();
        for (Type current = type; current != null && current != typeof(Component); current = current.BaseType)
        {
            foreach (var field in current.GetFields(BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (field.FieldType == typeof(EventInstance) ||
                    typeof(IEnumerable<EventInstance>).IsAssignableFrom(field.FieldType))
                    found.Add(field);
        }

        return EventFields[type] = found.ToArray();
    }

    private static void Publish(LocalSound sound, int timeline)
    {
        if (sound.FollowEmitter && sound.Emitter != null)
            sound.Point = sound.Emitter.position + sound.EmitterOffset;
        if (sound.WorldKey != null)
            PlayerAudioSyncManager.ApplyEnemySpatialAudio(sound.Sound, sound.Point, sound.Muted ? 0f : sound.NativeVolume);
        else if (sound.MixLocally)
            PlayerAudioSyncManager.ApplyLocalEnemyVolume(sound.Sound, sound.Point, sound.NativeVolume);
        if (!sound.Share)
            return;
        string parameters = ReadParameters(sound);
        string command = sound.Sent ? Protocol.EnemyAudioRefresh : "audio-loop";
        string payload = command + "/" + sound.Id + "/" + (sound.EncodedPath ??= Encode(sound.Path)) + "/" +
            string.Format(CultureInfo.InvariantCulture, "{0:0.###}/{1:0.###}/{2:0.###}/{3}/{4}/{5}",
                sound.Point.x, sound.Point.y, sound.Point.z, Mathf.Max(0, timeline), sound.Duration, parameters);
        bool sent = EnemySync.TrySendAudio(payload);
        if (!sent && parameters.Length != 0)
            sent = EnemySync.TrySendAudio(payload.Substring(0, payload.Length - parameters.Length));
        if (!sent)
        {
            if (LoggedSend.Add("long/" + sound.Path))
                ModLog.Warn($"[CoopAudio][Enemy] Sound state could not be queued for '{sound.Path}'");
            return;
        }

        sound.Sent = true;
        if (LoggedSend.Add(sound.Path))
            ModLog.Info($"[CoopAudio][Enemy] Queued '{sound.Path}' at {sound.Point} (duration {sound.Duration} ms, localMix={sound.MixLocally})");
    }

    private static string ReadParameters(LocalSound sound)
    {
        if (sound.Source != null)
            return string.Format(CultureInfo.InvariantCulture, "0:{0:0.###},1:{1:0.###}",
                sound.Source.mute ? 0f : sound.Source.volume, sound.Source.pitch);
        if (sound.Parameters == null || sound.Parameters.Length == 0)
            return string.Empty;

        var result = new StringBuilder();
        foreach (int index in sound.Parameters)
            if (sound.Sound.getParameterValueByIndex(index, out float value, out _) == FMOD.RESULT.OK)
            {
                if (result.Length > 0)
                    result.Append(',');
                result.AppendFormat(CultureInfo.InvariantCulture, "{0}:{1:0.###}", index, value);
            }
        return result.ToString();
    }

    private static void SendStop(LocalSound sound)
    {
        if (sound.Sent)
            EnemySync.TrySendAudio("audio-loop-end/" + sound.Id);
    }

    internal static bool Receive(string sender, string[] parts)
    {
        if (parts.Length >= 2 && parts[1] == "audio-loop-end")
        {
            if (parts.Length == 3)
                StopRemote(new KeyValuePair<string, string>(sender, parts[2]), immediate: false);
            return true;
        }

        if (parts.Length < 2 || (parts[1] != "audio-loop" && parts[1] != Protocol.EnemyAudioRefresh))
            return false;
        bool extended = parts.Length == 10 || parts.Length == 11;
        if ((!extended && parts.Length != 8) || parts[2].Length == 0 ||
            !InteractableSoundSync.TryNumber(parts[4], out float x) ||
            !InteractableSoundSync.TryNumber(parts[5], out float y) ||
            !InteractableSoundSync.TryNumber(parts[6], out float z) ||
            !ReadInt(parts[7], out int timeline) || timeline < 0)
            return true;

        int duration = -1;
        if (extended && (!ReadInt(parts[8], out duration) || duration < -1))
            return true;
        int age = 0;
        if (parts.Length == 11 && (!ReadInt(parts[10], out age) || age < 0 || age > Protocol.EnemyAudioLoopTimeoutMs))
            return true;
        var id = new KeyValuePair<string, string>(sender, parts[2]);
        string path = Decode(parts[3]);
        if (string.IsNullOrEmpty(path) || Core.Audio == null)
            return true;

        var point = new Vector3(x, y, z);
        string worldKey = ReadWorldKey(parts[2]);
        if (worldKey != null && parts.Length == 11 && duration >= 0)
            return true;
        if (worldKey != null && !Remote.ContainsKey(id) &&
            (HasLocalWorldSound(worldKey) || HasRemoteWorldSound(worldKey, recentOnly: duration >= 0, otherThan: sender)))
            return true;

        if (Remote.TryGetValue(id, out var remote) && remote.Path != path)
        {
            StopRemote(id, immediate: false);
            remote = null;
        }
        if (remote != null && duration < 0 && Time.unscaledTime >= remote.RestartAfter &&
            (remote.Source != null ? !remote.Source.isPlaying : !IsPlaying(remote.Sound)))
        {
            StopRemote(id, immediate: true);
            remote = null;
        }

        bool start = remote == null;
        if (start)
        {
            if (duration > 0 && (long)timeline + age >= duration)
                return true;
            if (RetryAt.TryGetValue(path, out float retry) && Time.unscaledTime < retry)
                return true;
            remote = CreateRemote(path, point, timeline, age, duration);
            if (remote == null)
            {
                RetryAt[path] = Time.unscaledTime + 0.4f;
                if (LoggedMissing.Add(path))
                    ModLog.Warn($"[CoopAudio][Enemy] Could not resolve '{path}'");
                return true;
            }
            RetryAt.Remove(path);
            remote.StartedAt = Time.unscaledTime;
            remote.WorldKey = worldKey;
            remote.RestartAfter = remote.StartedAt + 4f * RefreshInterval;
            Remote[id] = remote;
        }

        remote.Point = point;
        remote.Expires = Time.unscaledTime + RemoteTimeout;
        if (extended && parts[9].Length > 0)
            ApplyParameters(remote, parts[9]);
        if (start)
        {
            ApplySpatial(remote);
            if (remote.Source != null)
                remote.Source.Play();
            else
                EnemyNativeEventStart.StartRemote(remote.Sound);
            if (worldKey != null && duration >= 0)
                RecentWorldOneShots[worldKey] = Time.unscaledTime + WorldReplayWindow;
            if (LoggedPlay.Add(sender + "/" + path))
                ModLog.Info($"[CoopAudio][Enemy] Played '{path}' from {sender} at {point} ({timeline} ms)");
        }
        return true;
    }

    private static string ReadWorldKey(string id)
    {
        const int keyLength = WorldNativeAudioSync.EventKeyLength;
        return id.StartsWith(WorldNativeAudioSync.EventIdPrefix, StringComparison.Ordinal) &&
            (id.Length == keyLength || (id.Length > keyLength && id[keyLength] == '.'))
            ? id.Substring(0, keyLength) : null;
    }

    private static bool HasLocalWorldSound(string key)
    {
        foreach (var sound in Local.Values)
            if (sound.WorldKey == key && !sound.Muted && IsPlaying(sound.Sound))
                return true;
        return false;
    }

    private static bool HasRemoteWorldSound(string key, bool recentOnly, string otherThan = null)
    {
        float now = Time.unscaledTime;
        foreach (var entry in Remote)
            if (entry.Value.WorldKey == key && entry.Key.Key != otherThan && entry.Value.Expires > now &&
                (!recentOnly || now - entry.Value.StartedAt <= WorldReplayWindow) && IsPlaying(entry.Value.Sound))
                return true;
        return false;
    }

    private static void PruneWorldOneShots(float now)
    {
        foreach (var entry in RecentWorldOneShots)
            if (now >= entry.Value)
                ExpiredWorldOneShots.Add(entry.Key);
        foreach (string key in ExpiredWorldOneShots)
            RecentWorldOneShots.Remove(key);
        ExpiredWorldOneShots.Clear();
    }

    private static void StopRemoteWorldSounds(string key)
    {
        foreach (var entry in Remote)
            if (entry.Value.WorldKey == key)
                ExpiredRemote.Add(entry.Key);
        foreach (var id in ExpiredRemote)
            StopRemote(id, immediate: true);
        ExpiredRemote.Clear();
    }

    private static RemoteSound CreateRemote(string path, Vector3 point, int timeline, int age, int duration)
    {
        if (path.StartsWith(UnityPrefix, StringComparison.Ordinal))
        {
            string name = path.Substring(UnityPrefix.Length);
            foreach (var clip in Resources.FindObjectsOfTypeAll<AudioClip>())
            {
                if (clip == null || clip.name != name || clip.length <= 0f)
                    continue;
                var source = new GameObject("Remote enemy audio").AddComponent<AudioSource>();
                source.playOnAwake = false;
                source.clip = clip;
                source.loop = duration < 0;
                float position = ((long)timeline + age) / 1000f;
                source.time = source.loop ? Mathf.Repeat(position, clip.length) :
                    Mathf.Clamp(position, 0f, Mathf.Max(0f, clip.length - 0.001f));
                return new RemoteSound { Source = source, Path = path };
            }
            return null;
        }

        EventInstance sound;
        try { sound = Core.Audio.CreateEvent(path, point); }
        catch (FMODUnity.EventNotFoundException) { return null; }
        catch (FMODUnity.SystemNotInitializedException) { return null; }
        if (!sound.isValid())
            return null;

        // Start persistent events from their native entry so the snapshot cannot skip a loop or sustain marker.
        if (duration >= 0 && (timeline > 0 || (duration > 0 && age > 0)))
            sound.setTimelinePosition((int)Math.Min(int.MaxValue, (long)timeline + (duration > 0 ? age : 0)));
        return new RemoteSound { Sound = sound, Path = path };
    }

    private static void ApplyParameters(RemoteSound sound, string payload)
    {
        foreach (string token in payload.Split(','))
        {
            int separator = token.IndexOf(':');
            if (separator <= 0 || !ReadInt(token.Substring(0, separator), out int index) || index < 0 ||
                !InteractableSoundSync.TryNumber(token.Substring(separator + 1), out float value))
                continue;

            if (sound.Source == null)
                sound.Sound.setParameterValueByIndex(index, value);
            else if (index == 0)
                sound.UnityVolume = Mathf.Clamp01(value);
            else if (index == 1)
                sound.Source.pitch = Mathf.Clamp(value, -3f, 3f);
        }
    }

#if COOP_DEBUG_TOOLS
    private static bool IsIdleLoopField(string name) =>
        name.IndexOf("idle", StringComparison.OrdinalIgnoreCase) >= 0 ||
        name.IndexOf("floating", StringComparison.OrdinalIgnoreCase) >= 0;

    private static void TraceIdleLoop(Enemy owner, Component component, FieldInfo field, EventInstance sound)
    {
        bool valid = sound.isValid();
        string playback = "invalid";
        string path = string.Empty;
        if (valid)
        {
            if (sound.getPlaybackState(out PLAYBACK_STATE state) == FMOD.RESULT.OK)
                playback = state.ToString();
            if (sound.getDescription(out var description) == FMOD.RESULT.OK)
                description.getPath(out path);
        }

        bool visible = false;
        foreach (var renderer in owner.GetComponentsInChildren<Renderer>(false))
            if (renderer != null && renderer.isVisible)
            {
                visible = true;
                break;
            }
        bool authoritative = EnemySync.IsAuthoritativeEnemy(owner);
        string key = owner.GetInstanceID() + "/" + component.GetInstanceID() + "/" + field.Name;
        string sample = valid + "/" + playback + "/" + path + "/" + visible + "/" + authoritative;
        if (IdleLoopTrace.TryGetValue(key, out string previous) && previous == sample)
            return;
        IdleLoopTrace[key] = sample;
        ModLog.Info($"[CoopDiag][Enemy idle audio] owner={owner.name} type={owner.GetType().Name} " +
            $"component={component.GetType().Name} field={field.Name} event={path} valid={valid} " +
            $"playback={playback} visible={visible} authoritative={authoritative}");
    }
#endif

    private static void ApplySpatial(RemoteSound sound)
    {
        if (sound.Source != null)
            PlayerAudioSyncManager.ApplyEnemySpatialAudio(sound.Source, sound.Point, sound.UnityVolume);
        else
            PlayerAudioSyncManager.ApplyEnemySpatialAudio(sound.Sound, sound.Point);
    }

    private static void UpdateRemote()
    {
        if (Time.unscaledTime < _nextRemoteSpatial)
            return;
        _nextRemoteSpatial = Time.unscaledTime + RefreshInterval;
#if COOP_DEBUG_TOOLS
        long spatialStart = System.Diagnostics.Stopwatch.GetTimestamp();
        CoopFrameTiming.RemoteSpatialUpdates += Remote.Count;
#endif
        foreach (var entry in Remote)
        {
            if (Time.unscaledTime >= entry.Value.Expires)
                ExpiredRemote.Add(entry.Key);
            else
                ApplySpatial(entry.Value);
        }

        foreach (var id in ExpiredRemote)
            StopRemote(id, immediate: false);
        ExpiredRemote.Clear();
#if COOP_DEBUG_TOOLS
        CoopFrameTiming.RemoteAudioSpatial.Add(spatialStart);
#endif
    }

    private static void StopRemote(KeyValuePair<string, string> id, bool immediate)
    {
        if (!Remote.TryGetValue(id, out var sound))
            return;
        DisposeRemote(sound, immediate);
        Remote.Remove(id);
    }

    private static void DisposeRemote(RemoteSound sound, bool immediate)
    {
        if (sound.Source != null)
        {
            sound.Source.Stop();
            Object.Destroy(sound.Source.gameObject);
        }
        else if (sound.Sound.isValid())
        {
            sound.Sound.stop(immediate ? FMOD.Studio.STOP_MODE.IMMEDIATE : FMOD.Studio.STOP_MODE.ALLOWFADEOUT);
            sound.Sound.release();
        }
    }

    private static void RestoreLocalVolume(LocalSound sound)
    {
        if (!sound.MixLocally || !sound.Sound.isValid())
            return;
        sound.Sound.setVolume(sound.NativeVolume);
        if (sound.NativeAttributes is FMOD.ATTRIBUTES_3D attributes)
            sound.Sound.set3DAttributes(attributes);
        if (sound.NativeDistance.HasValue)
            sound.Sound.setParameterValue("Distance", sound.NativeDistance.Value);
        if (sound.NativePanning.HasValue)
            sound.Sound.setParameterValue("Panning", sound.NativePanning.Value);
    }

    internal static void ClearRoom()
    {
        foreach (var entry in Remote.Values)
            DisposeRemote(entry, immediate: true);
        Remote.Clear();
        RetryAt.Clear();
        RecentWorldOneShots.Clear();
        foreach (var sound in Local.Values)
            RestoreLocalVolume(sound);
        Local.Clear();
        LocalUnity.Clear();
        EnemyIdleAudioSync.ClearRoom();
        WorldNativeAudioSync.ClearRoom();
#if COOP_DEBUG_TOOLS
        IdleLoopTrace.Clear();
#endif
        EnemyNativeEffects.ClearAudioSources();
        RoomEpoch++;
        _requestedSnapshot = false;
        _nextRemoteSpatial = 0f;
        _nextSample = 0f;
        _nextDiscovery = 0f;
    }

    private static bool ReadInt(string value, out int result) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);

    private static string Encode(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).Replace('/', '_');

    private static string Decode(string value)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(value.Replace('_', '/'))); }
        catch (FormatException) { return null; }
    }
}

[HarmonyPatch(typeof(Pietat), "PlayPietatAwakeningAudio")]
internal static class EnemyPietatAudio
{
    private static void Postfix(AudioSource ___pietatAudioSource) =>
        EnemyLoopAudioSync.TrackUnity(___pietatAudioSource);
}
