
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
        internal bool Enemy;
        internal bool Fast;
        internal string ImpactShot;
        internal Vector3 VisualOffset;
        internal float NextSample;
    }

    private sealed class Replica
    {
        internal ParticleSystem System;
        internal GameObject Anchor;
        internal RemoteTransformSmoother Smoother;
        internal float LastTime;
        internal float Expiry;
        internal bool Emitting;
        internal bool Fast;
    }

    private static readonly Dictionary<GameObject, Effect> Effects = new();
    private static readonly HashSet<ParticleSystem> ObservedSystems = new();
    private static readonly Dictionary<string, ParticleSystem[]> Templates = new();
    private static readonly List<GameObject> Retired = new();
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
                tracked.NextSample = Time.unscaledTime + (fast ? 1f / 30f : 0.1f);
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
                Send(effect, "end/" + effect.Key + "-" + i.ToString(CultureInfo.InvariantCulture));
    }

    internal static void ClearRoom()
    {
        Effects.Clear();
        ObservedSystems.Clear();
        Templates.Clear();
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
            else if (Time.unscaledTime >= pair.Value.NextSample)
            {
                pair.Value.NextSample = Time.unscaledTime + (pair.Value.Fast ? 1f / 30f : 0.1f);
                Sample(pair.Value, null);
            }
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
            string id = effect.Key + "-" + i.ToString(CultureInfo.InvariantCulture);
            if (system == null || system == ignored || !system.gameObject.activeInHierarchy || !system.IsAlive(false))
            {
                if (effect.Visible[i])
                    Send(effect, "end/" + id);
                effect.Visible[i] = false;
                continue;
            }

            Transform pose = system.transform;
            Vector3 point = pose.position + effect.VisualOffset, rotation = pose.eulerAngles, scale = pose.lossyScale;
            effect.Visible[i] = true;
            Send(effect, string.Format(CultureInfo.InvariantCulture,
                "{0}/{1}/{2}/{3:0.###}/{4:0.###}/{5:0.###}/{6:0.##}/{7:0.##}/{8:0.##}/{9:0.###}/{10:0.###}/{11:0.###}/{12:0.###}/{13}/{14}",
                id, effect.Template, i, point.x, point.y, point.z, rotation.x, rotation.y, rotation.z,
                scale.x, scale.y, scale.z, system.time, system.randomSeed, system.isEmitting ? 1 : 0));
        }
    }

    private static void Send(Effect effect, string sample)
    {
        if (effect.ImpactShot != null)
            EnemySync.SendRoomEvent("shot-impact-particle/" + effect.ImpactShot + "/" + sample);
        else if (effect.Enemy)
            EnemySync.SendRoomEvent("native-particle/" + (effect.Fast ? "fast/" : string.Empty) + sample);
        else
            Main.Multiplayer.NetworkManager.SendPlayerAudio(Prefix + sample);
    }

    internal static void Receive(OtherPlayerScript player, string message, float? receivedAt = null,
        float? interpolationDelay = null)
    {
        string payload = message.Substring(Prefix.Length);
        bool fast = payload.StartsWith("fast/", StringComparison.Ordinal);
        if (fast)
            payload = payload.Substring("fast/".Length);
        string[] parts = payload.Split('/');
        var receiver = player.GetComponent<PenitentParticleSync>();
        if (parts.Length == 2 && parts[0] == "end")
        {
            receiver?.Remove(parts[1]);
            return;
        }
        if (parts.Length != 15)
            return;
        if (receiver == null)
            receiver = player.gameObject.AddComponent<PenitentParticleSync>();
        receiver.Apply(parts, fast, receivedAt, interpolationDelay);
    }

    private void Apply(string[] parts, bool fast, float? receivedAt, float? interpolationDelay)
    {
        if (!int.TryParse(parts[2], out int index) || index < 0 || index >= EmitterLimit ||
            !ReadVector(parts, 3, out Vector3 point) || !ReadVector(parts, 6, out Vector3 rotation) ||
            !ReadVector(parts, 9, out Vector3 scale) || !InteractableSoundSync.TryNumber(parts[12], out float phase) ||
            phase < 0f || !uint.TryParse(parts[13], out uint seed))
            return;

        string id = parts[0];
        bool start = !_replicas.TryGetValue(id, out var replica);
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
            float offset = receivedAt.HasValue ? 0f : ParticleReplayOffset;
            system.Simulate(Mathf.Clamp(phase - offset, 0f, 15f), false, true, true);
            system.Play(false);
        }
        if (!emitting && (start || replica.Emitting))
            system.Stop(false, ParticleSystemStopBehavior.StopEmitting);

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
            var body = local.GetComponentsInChildren<ParticleSystem>(true);
            return index < body.Length ? body[index] : null;
        }

        if (Templates.TryGetValue(name, out var cached) && index < cached.Length && cached[index] != null)
            return cached[index];

        foreach (var candidate in Resources.FindObjectsOfTypeAll<ParticleSystem>())
            for (Transform current = candidate != null ? candidate.transform : null; current != null; current = current.parent)
            {
                if (BaseName(current.gameObject) != name)
                    continue;
                var systems = current.GetComponentsInChildren<ParticleSystem>(true);
                if (index >= systems.Length)
                    continue;
                Templates[name] = systems;
                return systems[index];
            }

        return null;
    }

    private static string BaseName(GameObject source) =>
        source.name.EndsWith("(Clone)", StringComparison.Ordinal) ? source.name.Substring(0, source.name.Length - 7).TrimEnd() : source.name;

    private ParticleSystem CloneVisual(ParticleSystem template, out GameObject container)
    {
        container = new GameObject("Remote particle anchor");
        container.SetActive(false);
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
        foreach (var pair in _replicas)
        {
            pair.Value.Smoother?.Advance();
            if (Time.unscaledTime >= pair.Value.Expiry)
                _expired.Add(pair.Key);
        }
        foreach (string id in _expired)
            Remove(id);
        _expired.Clear();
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

