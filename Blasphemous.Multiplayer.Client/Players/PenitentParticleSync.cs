
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Blasphemous.Multiplayer.Client.Players;
using Framework.Managers;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Blasphemous.Multiplayer.Client;

internal sealed class PenitentParticleSync : MonoBehaviour
{
    internal const string Prefix = "coop/particles/";
    private const string BodyTemplate = "@penitent";
    private const float Timeout = 0.55f;
    private const float FastTimeout = 0.25f;
    private const float ParticleReplayOffset = 0.09f;
    private const int EffectLimit = 32;
    private const int EmitterLimit = 24;

    private sealed class Effect
    {
        internal string Key;
        internal string Template;
        internal ParticleSystem[] Systems;
        internal bool[] Visible;
        internal string[] Ids;

        internal string EmitterId(int index)
        {
            Ids ??= new string[Visible.Length];
            return Ids[index] ??= Key + "-" + index.ToString(CultureInfo.InvariantCulture);
        }
        internal bool Enemy;
        internal bool Fast;
        internal string ImpactShot;
        internal Vector3 VisualOffset;
        internal double NextSample;

        internal bool SampleDue(float now)
        {
            if (Fast)
                return EnemySync.EffectSampleDue(now, ref NextSample);
            if (now < NextSample)
                return false;
            NextSample = now + 0.1f;
            return true;
        }
    }

    private sealed class Replica
    {
        internal ParticleSystem System;
        internal GameObject Anchor;
        internal RemoteTransformSmoother Smoother;
        internal float LastTime;
        internal float Expiry;
        internal bool Emitting;
        internal int RoomVersion;
        internal float Stamp = -1f, StartAt = -1f, StopAt = -1f, RemoveAt = -1f;
        internal bool Fast;
    }

    private static readonly Dictionary<GameObject, Effect> Effects = new();
    private static readonly HashSet<ParticleSystem> ObservedSystems = new();
    private static readonly Dictionary<string, ParticleSystem[]> Templates = new();
    private static readonly List<GameObject> Retired = new();
    private static readonly Dictionary<string, float> MissingTemplates = new();
    private static Effect _body;
    private static GameObject _bodyOwner;
    private static int _sequence;
    private static float _nextSample;
    private readonly Dictionary<string, Replica> _replicas = new();
    private readonly List<string> _expired = new();

    internal static void Observe(GameObject effect, GameObject prefab = null, bool enemy = false,
        bool immediate = false, bool fast = false, string impactShot = null, Vector3 visualOffset = default)
    {
        if (effect == null || Effects.ContainsKey(effect) || Effects.Count >= EffectLimit)
            return;
        string template = prefab != null ? prefab.name : BaseName(effect);
        var systems = effect.GetComponentsInChildren<ParticleSystem>(true);
        bool observed = false;
        for (int i = 0; i < Mathf.Min(systems.Length, EmitterLimit); i++)
        {
            if (systems[i] != null && ObservedSystems.Add(systems[i]))
                observed = true;
            else
                systems[i] = null;
        }
        if (observed)
        {
            var tracked = CreateEffect(template, systems, enemy, fast);
            tracked.ImpactShot = impactShot;
            tracked.VisualOffset = visualOffset;
            Effects.Add(effect, tracked);
            if (immediate)
            {
                Sample(tracked, null);
                tracked.NextSample = Time.unscaledTime + (fast ? EnemySync.EffectInterval : 0.1f);
            }
        }
    }

    private static Effect CreateEffect(string template, ParticleSystem[] systems, bool enemy = false, bool fast = false) => new()
    {
        Key = (++_sequence).ToString(CultureInfo.InvariantCulture),
        Template = Convert.ToBase64String(Encoding.UTF8.GetBytes(template)).Replace('/', '_'),
        Systems = systems,
        Enemy = enemy,
        Fast = fast,
        Visible = new bool[Mathf.Min(systems.Length, EmitterLimit)]
    };

    internal static void Retire(GameObject effect)
    {
        if (!Effects.TryGetValue(effect, out var samples))
            return;
        Stop(samples);
        for (int i = 0; i < samples.Visible.Length; i++)
            if (!ReferenceEquals(samples.Systems[i], null))
                ObservedSystems.Remove(samples.Systems[i]);
        Effects.Remove(effect);
    }

    private static void Stop(Effect effect)
    {
        for (int i = 0; i < effect.Visible.Length; i++)
            if (effect.Visible[i])
                Send(effect, "end/" + effect.EmitterId(i));
    }

    internal static void ClearRoom()
    {
        Effects.Clear();
        ObservedSystems.Clear();
        Templates.Clear();
        MissingTemplates.Clear();
        Retired.Clear();
        _body = null;
        _bodyOwner = null;
        _nextSample = 0f;
    }

    internal static void UpdateLocal()
    {
        var multiplayer = Main.Multiplayer;
        if (!multiplayer.NetworkManager.IsConnected || !multiplayer.CurrentlyInLevel ||
            Core.LevelManager?.InsideChangeLevel != false)
            return;

        var player = Core.Logic?.Penitent;
        if (Time.unscaledTime >= _nextSample)
        {
            _nextSample = Time.unscaledTime + 0.1f;
            if (player != null && _bodyOwner != player.gameObject)
            {
                _bodyOwner = player.gameObject;
                _body = CreateEffect(BodyTemplate, player.GetComponentsInChildren<ParticleSystem>(true));
            }
            if (_body != null)
                Sample(_body, player?.ParticleSystem);
        }

        foreach (var pair in Effects)
        {
            if (pair.Key == null || !pair.Key.activeInHierarchy)
                Retired.Add(pair.Key);
            else if (pair.Value.SampleDue(Time.unscaledTime))
                Sample(pair.Value, null);
        }
        foreach (var effect in Retired)
            Retire(effect);
        Retired.Clear();
    }

    private static void Sample(Effect effect, ParticleSystem ignored)
    {
        for (int i = 0; i < effect.Visible.Length; i++)
        {
            var system = effect.Systems[i];
            if (system == null || system == ignored || !system.gameObject.activeInHierarchy || !system.IsAlive(false))
            {
                if (effect.Visible[i])
                    Send(effect, "end/" + effect.EmitterId(i));
                effect.Visible[i] = false;
                continue;
            }

            Transform pose = system.transform;
            Vector3 point = pose.position + effect.VisualOffset, rotation = pose.eulerAngles, scale = pose.lossyScale;
            effect.Visible[i] = true;
            Send(effect, string.Format(CultureInfo.InvariantCulture,
                "{0}/{1}/{2}/{3:0.###}/{4:0.###}/{5:0.###}/{6:0.##}/{7:0.##}/{8:0.##}/{9:0.###}/{10:0.###}/{11:0.###}/{12:0.###}/{13}/{14}",
                effect.EmitterId(i), effect.Template, i, point.x, point.y, point.z, rotation.x, rotation.y, rotation.z,
                scale.x, scale.y, scale.z, system.time, system.randomSeed, system.isEmitting ? 1 : 0));
        }
    }

    private static void Send(Effect effect, string sample)
    {
        if (effect.ImpactShot != null)
            UniversalProjectileSync.SendImpactParticle(effect.ImpactShot, sample);
        else if (effect.Enemy)
            EnemySync.SendRoomEvent("native-particle/" + (effect.Fast ? "fast/" : string.Empty) + sample +
                "/" + Time.unscaledTime.ToString("R", CultureInfo.InvariantCulture));
        else
            Main.Multiplayer.NetworkManager.SendPlayerAudio(Prefix + sample);
    }

    internal static void Receive(OtherPlayerScript player, string message, float? receivedAt = null,
        float? interpolationDelay = null, float? enemyStamp = null)
    {
        string payload = message.Substring(Prefix.Length);
        bool fast = payload.StartsWith("fast/", StringComparison.Ordinal);
        if (fast)
            payload = payload.Substring("fast/".Length);
        ReceiveParts(player, payload.Split('/'), fast, receivedAt, interpolationDelay, enemyStamp);
    }

    // EnemySync has already split the room envelope, including its trailing timestamp.
    internal static void ReceiveRoom(OtherPlayerScript player, string[] fields, bool fast, float? stamp)
    {
        int start = fast ? 3 : 2;
        int count = fields.Length - start - 1;
        if (count != 2 && count != 15) return;
        var parts = new string[count];
        Array.Copy(fields, start, parts, 0, count);
        ReceiveParts(player, parts, fast, null, null, stamp);
    }

    private static void ReceiveParts(OtherPlayerScript player, string[] parts, bool fast, float? receivedAt,
        float? interpolationDelay, float? enemyStamp)
    {
        var receiver = player.GetComponent<PenitentParticleSync>();
        if (parts.Length == 2 && parts[0] == "end")
        {
            if (enemyStamp.HasValue && receiver != null &&
                receiver._replicas.TryGetValue(parts[1], out var ending) && ending.RoomVersion == EnemySync.RoomVersion)
                ending.RemoveAt = enemyStamp.Value;
            else
                receiver?.Remove(parts[1]);
            return;
        }
        if (parts.Length != 15)
            return;
        if (receiver == null)
            receiver = player.gameObject.AddComponent<PenitentParticleSync>();
#if COOP_DEBUG_TOOLS
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        CoopFrameTiming.ParticleSamples++;
#endif
        receiver.Apply(parts, fast, receivedAt, interpolationDelay, enemyStamp);
#if COOP_DEBUG_TOOLS
        CoopFrameTiming.ParticleApply.Add(start);
#endif
    }

    private void Apply(string[] parts, bool fast, float? receivedAt, float? interpolationDelay, float? enemyStamp)
    {
        if (!int.TryParse(parts[2], out int index) || index < 0 || index >= EmitterLimit ||
            !ReadVector(parts, 3, out Vector3 point) || !ReadVector(parts, 6, out Vector3 rotation) ||
            !ReadVector(parts, 9, out Vector3 scale) || !InteractableSoundSync.TryNumber(parts[12], out float phase) ||
            phase < 0f || !uint.TryParse(parts[13], out uint seed))
            return;

        string id = parts[0];
        bool start = !_replicas.TryGetValue(id, out var replica);
        if (!start && enemyStamp.HasValue &&
            (replica.RoomVersion != EnemySync.RoomVersion || replica.RemoveAt >= 0f))
        {
            Remove(id);
            start = true;
        }
        if (start)
        {
            if (_replicas.Count >= EffectLimit * 3)
                return;
            string key;
            try { key = Encoding.UTF8.GetString(Convert.FromBase64String(parts[1].Replace('_', '/'))); }
            catch (FormatException) { return; }
            var template = FindTemplate(key, index);
            if (template == null)
                return;
            var clone = CloneVisual(template, out GameObject anchor);
            if (clone == null)
            {
                if (anchor != null)
                    Destroy(anchor);
                return;
            }
            var smoother = clone.GetComponent<RemoteTransformSmoother>() ??
                clone.gameObject.AddComponent<RemoteTransformSmoother>();
            smoother.SetManualUpdate(true);
            replica = new Replica { System = clone, Anchor = anchor, Smoother = smoother, Fast = fast };
            if (replica.System == null)
                return;
            _replicas.Add(id, replica);
        }

        var system = replica.System;
        Quaternion orientation = Quaternion.Euler(rotation);
        // A projectile impact was already scheduled on the shot's own timeline.
        if (enemyStamp.HasValue)
        {
            if (enemyStamp.Value <= replica.Stamp) return;
            replica.RoomVersion = EnemySync.RoomVersion;
            replica.Stamp = enemyStamp.Value;
            replica.Smoother.SetSnapshotTarget(point, orientation, scale, false,
                fast ? 1f / 30f : 0.1f, EnemyTimeline.Delay, 12f, enemyStamp, extrapolate: false, sourceTime: true);
        }
        else if (receivedAt.HasValue && interpolationDelay == 0f)
            replica.Smoother.Snap(point, orientation, scale, localPosition: false);
        else
            replica.Smoother.SetSnapshotTarget(point, orientation, scale, localPosition: false,
                sampleInterval: fast ? 1f / 30f : 0.1f,
                interpolationDelay: interpolationDelay ?? RemoteTransformSmoother.MaxInterpolationDelay,
                snapDistance: 12f, receivedAt: receivedAt);
        bool emitting = parts[14] == "1";
        if (start || (emitting && (!replica.Emitting || phase < replica.LastTime - 0.25f)))
        {
            system.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
            system.useAutoRandomSeed = false;
            system.randomSeed = seed;
            float offset = receivedAt.HasValue || enemyStamp.HasValue ? 0f : ParticleReplayOffset;
            system.Simulate(Mathf.Clamp(phase - offset, 0f, 15f), false, true, true);
            if (enemyStamp.HasValue)
            {
                replica.StartAt = enemyStamp.Value;
                replica.StopAt = -1f;
                replica.Anchor.SetActive(false);
            }
            else
                system.Play(false);
        }
        if (!emitting && (start || replica.Emitting))
        {
            if (enemyStamp.HasValue) replica.StopAt = enemyStamp.Value;
            else system.Stop(false, ParticleSystemStopBehavior.StopEmitting);
        }

        replica.LastTime = phase;
        replica.Emitting = emitting;
        replica.Expiry = Time.unscaledTime + (replica.Fast ? FastTimeout : Timeout);
    }

    private static bool ReadVector(string[] input, int index, out Vector3 result)
    {
        result = Vector3.zero;
        if (!InteractableSoundSync.TryNumber(input[index], out float x) ||
            !InteractableSoundSync.TryNumber(input[index + 1], out float y) ||
            !InteractableSoundSync.TryNumber(input[index + 2], out float z))
            return false;
        result = new Vector3(x, y, z);
        return true;
    }

    private static ParticleSystem FindTemplate(string name, int index)
    {
        if (name == BodyTemplate)
        {
            var local = Core.Logic?.Penitent;
            if (local == null)
                return null;
            if (_bodyOwner == local.gameObject && _body != null &&
                index < _body.Systems.Length && _body.Systems[index] != null)
                return _body.Systems[index];
            var body = local.GetComponentsInChildren<ParticleSystem>(true);
            return index < body.Length ? body[index] : null;
        }

        if (Templates.TryGetValue(name, out var cached) && index < cached.Length && cached[index] != null)
            return cached[index];

        // A missing emitter can be requested every 33 ms. Retry after assets have had
        // time to load, without blocking other indices of the same prefab.
        string lookup = name + "/" + index.ToString(CultureInfo.InvariantCulture);
        if (MissingTemplates.TryGetValue(lookup, out float retry) && Time.unscaledTime < retry)
            return null;
#if COOP_DEBUG_TOOLS
        CoopFrameTiming.ParticleScans++;
#endif
        foreach (var candidate in Resources.FindObjectsOfTypeAll<ParticleSystem>())
            for (Transform current = candidate != null ? candidate.transform : null; current != null; current = current.parent)
            {
                if (BaseName(current.gameObject) != name)
                    continue;
                var systems = current.GetComponentsInChildren<ParticleSystem>(true);
                if (index >= systems.Length)
                    continue;
                Templates[name] = systems;
                MissingTemplates.Remove(lookup);
                return systems[index];
            }

        if (MissingTemplates.Count >= 256) MissingTemplates.Clear();
        MissingTemplates[lookup] = Time.unscaledTime + 0.2f;
        return null;
    }

    private static string BaseName(GameObject source)
    {
        string name = source.name;
        return name.EndsWith("(Clone)", StringComparison.Ordinal) ? name.Substring(0, name.Length - 7).TrimEnd() : name;
    }

    private ParticleSystem CloneVisual(ParticleSystem template, out GameObject container)
    {
        container = new GameObject("Remote particle anchor");
        container.SetActive(false);
#if COOP_DEBUG_TOOLS
        CoopFrameTiming.ParticleClones++;
#endif
        var clone = Instantiate(template, container.transform, false);
        clone.gameObject.name = "Remote native particles";
        foreach (var component in clone.GetComponentsInChildren<Component>(true))
            if (component != null && !(component is Transform) && !(component is ParticleSystem) &&
                !(component is ParticleSystemRenderer))
                DestroyImmediate(component);

        foreach (var system in clone.GetComponentsInChildren<ParticleSystem>(true))
        {
            var main = system.main;
            main.playOnAwake = false;
            main.stopAction = ParticleSystemStopAction.None;
            if (system != clone)
            {
                var renderer = system.GetComponent<ParticleSystemRenderer>();
                if (renderer != null)
                    renderer.enabled = false;
            }
            var collision = system.collision;
            collision.enabled = false;
            var trigger = system.trigger;
            trigger.enabled = false;
        }
        clone.gameObject.SetActive(true);
        container.SetActive(true);
        return clone;
    }

    private void LateUpdate()
    {
        if (_replicas.Count == 0) return;
#if COOP_DEBUG_TOOLS
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        foreach (var pair in _replicas)
        {
            var item = pair.Value;
            if (item.Stamp >= 0f)
            {
                float time = EnemyTimeline.RenderTime;
                if (item.RoomVersion != EnemySync.RoomVersion ||
                    (item.RemoveAt >= 0f && time >= item.RemoveAt && item.StartAt < 0f))
                {
                    _expired.Add(pair.Key);
                    continue;
                }
                item.Smoother.AdvanceTo(time);
                if (item.StartAt >= 0f && time >= item.StartAt)
                {
                    item.StartAt = -1f;
                    item.Anchor.SetActive(true);
                    item.System.Play(false);
                }
                if (item.StopAt >= 0f && time >= item.StopAt)
                {
                    item.StopAt = -1f;
                    item.System.Stop(false, ParticleSystemStopBehavior.StopEmitting);
                }
            }
            else item.Smoother?.Advance();
            if (Time.unscaledTime >= pair.Value.Expiry)
                _expired.Add(pair.Key);
        }
        foreach (string id in _expired)
            Remove(id);
        _expired.Clear();
#if COOP_DEBUG_TOOLS
        CoopFrameTiming.ParticleUpdate.Add(start);
#endif
    }

    private void OnDestroy()
    {
        foreach (var replica in _replicas.Values)
            if (replica.Anchor != null)
                Destroy(replica.Anchor);
    }

    private void Remove(string id)
    {
        if (!_replicas.TryGetValue(id, out var replica))
            return;
        if (replica.Anchor != null)
        {
            replica.Anchor.SetActive(false);
            Destroy(replica.Anchor);
        }
        _replicas.Remove(id);
    }
}

