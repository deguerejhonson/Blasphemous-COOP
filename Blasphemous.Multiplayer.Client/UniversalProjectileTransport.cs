using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using System.Collections.Generic;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

internal static partial class UniversalProjectileSync
{
    private static readonly Dictionary<string, ProjectilePacket> Loading = new();
    private static int _eventSequence;
    private static bool SendPacket(ProjectilePacket packet)
    {
        if (!EnemySync.IsRoomSyncActive || Core.LevelManager?.currentLevel == null ||
            packet.FromObserver == EnemySync.IsEncounterExecutor) return false;
        packet.Room = Core.LevelManager.currentLevel.LevelName;
        packet.Version = EnemySync.RoomVersion;
        if (packet.Kind != ShotKind.Body) packet.Stamp = Time.unscaledTime;
        if (packet.Sequence == 0) packet.Sequence = ++_eventSequence;
        return Main.Multiplayer.NetworkManager.SendProjectile(packet);
    }

    internal static void ReceivePacket(ProjectilePacket p, long order, bool loading)
    {
        if (p.Kind == ShotKind.Probe)
        {
            if (!loading) SendPacket(new ProjectilePacket { Kind = ShotKind.Echo, EchoTime = p.Stamp,
                Extra = p.Sender, Sequence = p.Sequence });
            return;
        }
        if (p.Kind == ShotKind.Echo)
        {
            if (!loading) SyncClock(p);
            return;
        }
        if (loading)
        {
            // During loading only a live flight has persistent state. Old impacts
            // and contacts must not be executed during the first controllable frame.
            if (p.Terminal) Loading.Remove(p.Id);
            // Only the ordered stream can establish a live id. In particular a
            // datagram overtaken by End cannot resurrect an old flight during load.
            else if (p.Pose && (Loading.TryGetValue(p.Id, out var last)
                ? p.Sequence > last.Sequence : p.Kind != ShotKind.Frame && Loading.Count < 1024))
                Loading[p.Id] = p;
            return;
        }
        if (p.Pose)
        {
            if (p.Kind == ShotKind.Frame && !Remote.ContainsKey(p.Id)) return;
            ApplyFrame(p, order);
        }
        else if (p.Terminal) ScheduleRemoteEnd(p);
        else ReceiveEvent(p);
    }

    private const float MaxPrediction = 0.04f;
    private static float _offset, _targetOffset, _nextProbe, _lastClock, _bestRtt, _lastTransit, _jitter;
    private static int _probe;
    private static float _lastSourceStamp;
    private static bool _clockStarted, _measured, _observed;

    private static void ResetPlayback()
    {
        _clockStarted = _measured = _observed = false;
        _offset = _targetOffset = _nextProbe = _lastClock = _lastTransit = _jitter = 0;
        _bestRtt = float.PositiveInfinity;
        _probe = 0;
        _lastSourceStamp = -1f;
        ClearContacts();
    }

    private static void ObserveClock(float stamp, float now, bool seed)
    {
        // Captured before this observer arrived. It gives no estimate of transit time.
        if (seed || stamp <= _lastSourceStamp) return;
        _lastSourceStamp = stamp;
        float transit = now - stamp;
        if (!_clockStarted)
        {
            _clockStarted = true;
            _offset = _targetOffset = -transit;
        }
        if (_observed)
            _jitter += 0.08f * (Mathf.Min(0.15f, Mathf.Abs(transit - _lastTransit)) - _jitter);
        _lastTransit = transit;
        _observed = true;
    }

    private static void SyncClock(ProjectilePacket p)
    {
        if (p.Sequence != _probe || p.Extra != Main.Multiplayer.PlayerName) return;
        float rtt = Time.unscaledTime - p.EchoTime;
        if (rtt < 0f || rtt > 1f) return;
        _bestRtt = Mathf.Min(_bestRtt + 0.005f, rtt);
        if (rtt > _bestRtt + 0.04f) return;
        float estimate = p.Stamp - (p.EchoTime + rtt * 0.5f);
        _targetOffset = _measured ? Mathf.Lerp(_targetOffset, estimate, 0.25f) : estimate;
        if (!_clockStarted) _offset = _targetOffset;
        _clockStarted = _measured = true;
    }

    private static void UpdateClock(float now)
    {
        if (now >= _nextProbe && !Main.Multiplayer.SpectatorCameraManager.IsViewingOtherRoom)
        {
            _nextProbe = now + (_measured ? 1.5f : 1.05f);
            _probe = ++_eventSequence;
            SendPacket(new ProjectilePacket { Kind = ShotKind.Probe, Sequence = _probe });
        }
        float elapsed = Mathf.Clamp(now - _lastClock, 0f, 0.1f);
        _lastClock = now;
        _offset = Mathf.MoveTowards(_offset, _targetOffset, elapsed * 0.25f);
    }

    private static float BufferDelay => Mathf.Clamp(0.018f + 2f * _jitter, 0.018f, 0.08f);
    private static bool MayProject(Flight f, ProjectilePacket p) =>
        _measured && !f.TerminalTime.HasValue && !f.Resume && (p.Flags & 48) == 48 &&
        Time.timeScale > 0f && _jitter < 0.035f;
    private static float PlaybackTime(Flight f, float now)
    {
        if (f.EnemyEffect && EnemyTimeline.Ready)
            return Mathf.Max(f.RenderStamp, EnemyTimeline.RenderTime);
        if (!_clockStarted) return f.TerminalTime ?? f.LastStamp;
        var latest = f.Samples[f.Samples.Count - 1];
        float delay = MayProject(f, latest) ? BufferDelay :
            Mathf.Clamp(BufferDelay + (_measured ? _bestRtt * 0.5f : 0f), 0.018f, 0.2f);
        return Mathf.Max(f.RenderStamp, now + _offset - delay);
    }

    private static void ReceiveEvent(ProjectilePacket p)
    {
        if (p.Kind == ShotKind.Body || p.Kind == ShotKind.Claim)
        {
            ReceiveContact(p);
            return;
        }
        ObserveClock(p.Stamp, Time.unscaledTime, false);
        if (PendingImpacts.Count < 1024) PendingImpacts.Add(p);
    }

    private static void ReplayEffects(float now)
    {
        int kept = 0;
        for (int i = 0; i < PendingImpacts.Count; i++)
        {
            var p = PendingImpacts[i];
            Remote.TryGetValue(p.Id, out var f);
            float time = f != null ? PlaybackTime(f, now) : now + _offset - BufferDelay;
            if (p.Kind != ShotKind.Trail && f != null && f.TerminalTime.HasValue &&
                f.TerminalTime.Value <= p.Stamp && now < f.Expires)
            {
                PendingImpacts[kept++] = p;
                continue;
            }
            if (time < p.Stamp && p.Stamp - time < 0.7f)
            {
                PendingImpacts[kept++] = p;
                continue;
            }
            if (p.Kind == ShotKind.Trail && f?.Renderer != null && !f.TerminalTime.HasValue)
                PenitentSkillVisualSync.ReceiveWorldTrail(f.Renderer, p.Extra, 0f);
            else if (p.Kind == ShotKind.ImpactSound && p.Extra.Length != 0)
                PlaySound(p.Sender, p.Extra, Point(p), true);
            else if (p.Kind == ShotKind.ImpactParticle)
            {
                var player = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(p.Sender, logMissing: false);
                if (player != null)
                    PenitentParticleSync.Receive(player, PenitentParticleSync.Prefix + "fast/" + p.Extra, now, 0f);
            }
        }
        PendingImpacts.RemoveRange(kept, PendingImpacts.Count - kept);
    }

    internal static void ResumeFlights()
    {
        foreach (var p in Loading.Values)
        {
            p.Kind = ShotKind.Seed;
            ApplyFrame(p, 0);
        }
        Loading.Clear();
    }
}
