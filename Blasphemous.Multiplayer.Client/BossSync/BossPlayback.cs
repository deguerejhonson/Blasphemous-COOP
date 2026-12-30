using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Blasphemous.ModdingAPI;
using Framework.Managers;
using UnityEngine;
using State = Blasphemous.Multiplayer.Client.BossSync.BossSyncManager.BossState;

namespace Blasphemous.Multiplayer.Client.BossSync;

// A boss is controlled by the host even when another player executes the room.
// Never put samples from different machines on the same time axis.
internal static class BossPlayback
{
    private static readonly PresentationClock HostClock = new();
    private static readonly Dictionary<string, List<State>> Tracks = new();
    private static readonly Dictionary<string, State> Sent = new();
    private static readonly Dictionary<string, Payload> Packed = new();
    private static readonly Queue<Cue> Cues = new();
    private static string _sender;
    private static bool _shared;
    private static int _roomGeneration;

    // A long frame skips missed send slots instead of producing catch-up bursts.
    internal static float NextCapture(float deadline, float now, float interval) =>
        deadline <= 0f || now - deadline >= interval ? now + interval : deadline + interval;

    internal static void ResetRoomStream()
    {
        _roomGeneration++;
        _shared = false;
        Packed.Clear();
    }
    private static PresentationClock Clock => _shared ? EnemyTimeline.Clock : HostClock;
    internal static float TimeOnHost => Clock.RenderTime;
    internal static bool Ready => Clock.Ready;

    private struct Payload
    {
        internal byte[] Value;
        internal float Time;
    }

    // These three multi-part streams come from the room executor (not necessarily the host).
    internal static void SendPacked(string route, byte[] bytes)
    {
        float now = Time.unscaledTime;
        if (Packed.TryGetValue(route, out var last) && now - last.Time < 0.145f &&
            last.Value.Length == bytes.Length)
        {
            int i = 0;
            while (i < bytes.Length && last.Value[i] == bytes[i]) i++;
            if (i == bytes.Length) return;
        }
        byte[] packet = new byte[bytes.Length + 4];
        Buffer.BlockCopy(BitConverter.GetBytes(now), 0, packet, 0, 4);
        Buffer.BlockCopy(bytes, 0, packet, 4, bytes.Length);
        if (EnemySync.TrySendRoomEvent(route + Convert.ToBase64String(packet).Replace('/', '_')))
            Packed[route] = new Payload { Value = bytes, Time = now };
    }

    internal sealed class PoseTrack
    {
        private readonly Queue<Payload> _queue = new(8);
        private float _from = -1f, _to = -1f, _last = -1f;

        internal void Clear()
        {
            _queue.Clear();
            _from = _to = _last = -1f;
        }

        internal void Offer(string encoded, int stride, int maxCount = 1)
        {
            byte[] bytes;
            try { bytes = Convert.FromBase64String(encoded.Replace('_', '/')); }
            catch (FormatException) { return; }
            int size = bytes.Length - 4;
            if (size <= 0 || size > stride * maxCount || size % stride != 0) return;
            float stamp = BitConverter.ToSingle(bytes, 0);
            if (!(stamp >= 0 && stamp < float.MaxValue && stamp > _last)) return;
            _last = stamp;
            if (EnemySync.IsRoomSyncActive)
            {
                EnemyTimeline.Clock.ForBoss();
                EnemyTimeline.Observe(stamp);
            }
            if (_queue.Count == 8) _queue.Dequeue();
            _queue.Enqueue(new Payload { Value = bytes, Time = stamp });
        }

        internal bool TryTake(out byte[] bytes)
        {
            bytes = null;
            if (_queue.Count == 0 || (_to > EnemyTimeline.RenderTime && EnemyTimeline.Ready)) return false;
            var next = _queue.Dequeue();
            _from = _to;
            _to = next.Time;
            bytes = next.Value;
            return true;
        }

        internal float Progress => _from < 0f || !EnemyTimeline.Ready || _to - _from > 0.3f
            ? 1f : Mathf.Clamp01((EnemyTimeline.RenderTime - _from) / (_to - _from));
    }

    private struct Cue
    {
        internal float Stamp, Arrival;
        internal Action Play;
    }

    internal static int Count => Tracks.Count;

    internal static void Reset()
    {
        _sender = null;
        ResetRoomStream();
        Tracks.Clear();
        Sent.Clear();
        Cues.Clear();
        HostClock.Reset();
#if COOP_DEBUG_TOOLS
        _sent = _skipped = _received = _played = 0;
        _nextLog = 0f;
#endif
    }

    internal static void Remove(string key) => Tracks.Remove(key);

    internal static void Observe(float stamp)
    {
        if (_shared) EnemyTimeline.Clock.ForBoss();
        HostClock.ForBoss();
        HostClock.Observe(stamp);
        if (_shared) EnemyTimeline.Observe(stamp);
    }

    internal static void Tick()
    {
        float now = Time.unscaledTime;
        HostClock.Tick(now);
        // A room-authority handoff resets the enemy clock independently.
        if (_shared && (!EnemySync.IsRoomSender(_sender) || !EnemyTimeline.Ready))
            _shared = false;
        while (Cues.Count > 0)
        {
            var cue = Cues.Peek();
            if (Ready && cue.Stamp > TimeOnHost && now - cue.Arrival < 0.18f) break;
            PlayEffect(Cues.Dequeue().Play);
        }
#if COOP_DEBUG_TOOLS
        if (now >= _nextLog && (_received != 0 || _sent != 0 || _played != 0))
        {
            _nextLog = now + 5f;
            ModLog.Info($"[CoopBossTiming] room={Core.LevelManager?.currentLevel?.LevelName} sent={_sent} skipped={_skipped} received={_received} tracks={Tracks.Count} bufferMs={Clock.Delay * 1000f:F1} effects={_played}");
            _sent = _skipped = _received = _played = 0;
        }
#endif
    }

#if COOP_DEBUG_TOOLS
    private static int _sent, _skipped, _received, _played;
    private static float _nextLog;
#endif

    // Keep the number of slash-delimited fields unchanged for the room router.
    private static string Timed(string payload) =>
        payload + "@" + Time.unscaledTime.ToString("R", CultureInfo.InvariantCulture);

    internal static void SendEffect(string message)
    {
        string timed = Timed(message);
        Main.Multiplayer.NetworkManager.SendPlayerAudio(Encoding.UTF8.GetByteCount(timed) <= byte.MaxValue ? timed : message);
    }

    internal static void SendRoomEffect(string payload)
    {
        if (!EnemySync.TrySendRoomEvent(Timed(payload)))
            EnemySync.TrySendRoomEvent(payload);
    }

    internal static bool TakeStamp(ref string message, out float stamp)
    {
        stamp = 0f;
        int split = message.LastIndexOf('@');
        if (split < 0 || !float.TryParse(message.Substring(split + 1), NumberStyles.Float,
                CultureInfo.InvariantCulture, out stamp) || !(stamp >= 0f && stamp < float.MaxValue))
            return false;
        message = message.Substring(0, split);
        return true;
    }

    internal static void ReceiveEffect(string message, Action<string> replay)
    {
        if (TakeStamp(ref message, out float stamp))
            Schedule(stamp, () => replay(message));
        else
            replay(message);
    }

    internal static void ReceiveRoomEffect(string[] fields, Action<string[]> replay)
    {
        int generation = _roomGeneration;
        if (TakeStamp(ref fields[fields.Length - 1], out float stamp))
            Schedule(stamp, () =>
            {
                if (generation == _roomGeneration) replay(fields);
            });
        else
            replay(fields);
    }

    private static void PlayEffect(Action play)
    {
        try
        {
            play();
#if COOP_DEBUG_TOOLS
            _played++;
#endif
        }
        catch (Exception e) { ModLog.Warn("[CoopBossTiming] Native effect: " + e.GetBaseException().Message); }
    }

    internal static void Schedule(float stamp, Action play)
    {
        if (Cues.Count == 0 && (!Ready || stamp <= TimeOnHost))
        {
            PlayEffect(play);
            return;
        }
        // Never drop an ordered start/end pair on congestion.
        if (Cues.Count >= 128) PlayEffect(Cues.Dequeue().Play);
        Cues.Enqueue(new Cue { Play = play, Stamp = stamp, Arrival = Time.unscaledTime });
    }

    // Only for controllers already owned by the visual replica, with events disabled.
    internal static void ApplyReplicaPhase(Animator animator, int hash, float phase)
    {
        var current = animator.GetCurrentAnimatorStateInfo(0);
        if (current.fullPathHash == hash && !animator.IsInTransition(0) &&
            Mathf.Abs(current.normalizedTime - phase) < 0.001f) return;
        animator.Play(hash, 0, phase);
        animator.Update(0f);
    }

    internal static float Rate(Animator animator, AnimatorStateInfo state)
    {
        if (animator == null || !animator.isActiveAndEnabled || state.fullPathHash == 0 ||
            state.length <= 0.001f || animator.IsInTransition(0)) return 0f;
        float rate = animator.speed * state.speed * state.speedMultiplier * Time.timeScale / state.length;
        return rate >= -100f && rate <= 100f ? rate : 0f;
    }

    internal static bool ShouldSend(string id, Vector3 pos, Quaternion rot, byte visual, int hash,
        float phase, float life, string target, float rate)
    {
        float now = Time.unscaledTime;
        if (Sent.TryGetValue(id, out var last))
        {
            float dt = now - last.Stamp;
            if (dt >= 0f && dt < 0.155f && last.Visual == visual && last.Life == life &&
                last.TargetName == target && last.AnimationHash == hash && last.Rate == rate &&
                Mathf.Abs(phase - last.AnimationTime - rate * dt) < 0.005f &&
                (pos - last.Position).sqrMagnitude < 0.000001f &&
                Mathf.Abs(Quaternion.Dot(rot, last.Rotation)) > 0.9999999f)
            {
#if COOP_DEBUG_TOOLS
                _skipped++;
#endif
                return false;
            }
        }
        Sent[id] = new State(pos, rot, visual, hash, phase, life, now, target, now, rate);
#if COOP_DEBUG_TOOLS
        _sent++;
#endif
        return true;
    }

    internal static void Push(string sender, string key, State value)
    {
        if (_sender != null && _sender != sender) Reset();
        _sender = sender;
        if (!Tracks.TryGetValue(key, out var track))
        {
            if (Tracks.Count >= 256) return;
            Tracks.Add(key, track = new List<State>(8));
        }
        if (track.Count != 0)
        {
            State last = track[track.Count - 1];
            if (value.Stamp <= last.Stamp) return;
            if (value.Stamp - last.Stamp > 0.3f || value.ReceivedAt - last.ReceivedAt > 0.3f)
                track.Clear();
        }
        if (track.Count == 8) track.RemoveAt(0);
        track.Add(value);
        _shared = EnemySync.IsRoomSender(sender);
        Observe(value.Stamp);
#if COOP_DEBUG_TOOLS
        _received++;
#endif
    }

    internal static bool TryRead(string key, out State value, bool discrete = false,
        float snapDistance = 5f, bool spriteName = false)
    {
        value = default;
        if (!Tracks.TryGetValue(key, out var track) || track.Count == 0) return false;
        State live = track[track.Count - 1];
        float time = Ready ? TimeOnHost : live.Stamp;
        while (track.Count > 1 && track[1].Stamp <= time) track.RemoveAt(0);
        State a = track[0], b = track.Count > 1 ? track[1] : a;
        float elapsed = Mathf.Max(0f, time - a.Stamp);
        float u = b.Stamp > a.Stamp ? Mathf.Clamp01(elapsed / (b.Stamp - a.Stamp)) : 0f;
        // Hide/show, warps and discontinuities must not sweep through the arena.
        if (discrete || ((a.Visual ^ b.Visual) & 6) != 0 ||
            (a.Position - b.Position).sqrMagnitude > snapDistance * snapDistance)
            u = 0f;
        float phase = a.AnimationTime;
        if (a.AnimationHash != 0)
        {
            if (a.AnimationHash == b.AnimationHash && b.Stamp > a.Stamp &&
                Mathf.Abs(b.AnimationTime - phase - (b.Stamp - a.Stamp) * a.Rate) < 0.12f)
                phase = Mathf.Lerp(phase, b.AnimationTime, u);
            else if (a.Stamp == b.Stamp)
                phase += Mathf.Min(elapsed, 0.155f) * a.Rate;
        }
        value = new State(Vector3.Lerp(a.Position, b.Position, u), Quaternion.Slerp(a.Rotation, b.Rotation, u),
            a.Visual, a.AnimationHash, phase, live.Life, a.ReceivedAt, spriteName ? a.TargetName : live.TargetName, a.Stamp, a.Rate);
        return true;
    }
}
