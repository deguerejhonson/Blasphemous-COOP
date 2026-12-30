#if COOP_DEBUG_TOOLS
using System;
using System.Diagnostics;
using Blasphemous.ModdingAPI;
using Framework.Managers;
using Blasphemous.Multiplayer.Common.Enums;
using Blasphemous.Multiplayer.Common;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

// Aggregate locally, including arenas without entries in the enemy registry.
// Particle application can be nested in queue dispatch or enemy playback.
internal static class CoopFrameTiming
{
    internal struct Timing
    {
        private long _sum, _peak, _frame;

        internal void Add(long start)
        {
            _frame += Stopwatch.GetTimestamp() - start;
        }

        internal void EndFrame()
        {
            _sum += _frame;
            _peak = Math.Max(_peak, _frame);
            _frame = 0;
        }

        internal string Milliseconds(int frames)
        {
            double ms = 1000d / Stopwatch.Frequency;
            return $"{_sum * ms / frames:F2}/{_peak * ms:F2}";
        }
    }

    internal static Timing Queue, Enemies, Bosses, ParticleApply, ParticleUpdate;
    internal static Timing EnemyAudioDispatch, OtherAudioDispatch, RemoteAudioSpatial;
    internal static int EnemyAudioPackets, RemoteSpatialUpdates;
    internal static int ParticleScans, ParticleClones, ParticleSamples;
    private static int _frames, _slow, _collections, _version, _peakRemote;
    private static float _duration, _peak;
    private static string _room;
    private static bool _executor;

    // The wire type is a byte. Track aggregate cost and the worst single
    // dispatch without allocating dictionaries or logging every packet.
    private static readonly long[] DispatchTicks = new long[256];
    private static readonly int[] DispatchCounts = new int[256];
    private static long _slowestTicks;
    private static int _busiest, _slowest;
    internal static int Launches, Displays, FightScans, AreaScans;

    internal static void RecordDispatch(NetworkType type, long start)
    {
        long ticks = Stopwatch.GetTimestamp() - start;
        int i = (byte)type;
        DispatchCounts[i]++;
        DispatchTicks[i] += ticks;
        if (DispatchTicks[i] > DispatchTicks[_busiest]) _busiest = i;
        if (ticks <= _slowestTicks) return;
        _slowestTicks = ticks;
        _slowest = i;
    }

    private static string DispatchSummary()
    {
        if (_slowestTicks == 0) return "dispatch=none";
        double ms = 1000d / Stopwatch.Frequency;
        return $"topDispatch={(NetworkType)_busiest} count={DispatchCounts[_busiest]} " +
            $"topMsPerFrame={DispatchTicks[_busiest] * ms / _frames:F2} " +
            $"slowestDispatch={(NetworkType)_slowest} singleMs={_slowestTicks * ms:F2}";
    }

    // A five-second report often spans both JUMP and AREA. Measure the first
    // two seconds after each replay, stopping early if a new action starts.
    private static string _elderAction;
    private static int _elderFrame, _elderFrames;
    private static float _elderTime, _elderWorst;
    private static double _launchMs;

    internal static void WatchElder(string action, long started)
    {
        double elapsed = (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency;
        FinishElder();
        _elderAction = action;
        _launchMs = elapsed;
        _elderFrame = Time.frameCount;
        _elderTime = _elderWorst = 0f;
        _elderFrames = 0;
    }

    private static void FinishElder()
    {
        if (_elderAction != null && _elderTime > 0f)
            ModLog.Info($"[CoopElderTiming] action={_elderAction} launchMs={_launchMs:F2} " +
                $"seconds={_elderTime:F2} fps={_elderFrames / _elderTime:F1} worstMs={_elderWorst * 1000f:F1}");
        _elderAction = null;
    }

    internal static void Report()
    {
        string room = EnemySync.IsRoomSyncActive && Core.LevelManager?.InsideChangeLevel == false
            ? Core.LevelManager.currentLevel?.LevelName : null;
        if (room == null && _room == null) return;
        bool executor = EnemySync.IsEncounterExecutor;
        if (room == null || _room != room || _version != EnemySync.RoomVersion || _executor != executor)
        {
            _elderAction = null;
            WardenFlameTiming.Clear();
            CoopVfxTiming.SetRoom(room != null);
            _room = room;
            _version = EnemySync.RoomVersion;
            _executor = executor;
            Reset();
            return;
        }

        EnemyAudioDispatch.EndFrame();
        OtherAudioDispatch.EndFrame();
        RemoteAudioSpatial.EndFrame();
        Queue.EndFrame();
        Enemies.EndFrame();
        Bosses.EndFrame();
        ParticleApply.EndFrame();
        ParticleUpdate.EndFrame();
        _peakRemote = Math.Max(_peakRemote, UniversalProjectileSync.RemoteVisualCount);
        float dt = Time.unscaledDeltaTime;
        CoopVfxTiming.EndFrame(dt);
        // Delta time on the launch frame still describes the previous frame.
        if (_elderAction != null && Time.frameCount != _elderFrame)
        {
            _elderFrames++;
            _elderTime += dt;
            _elderWorst = Mathf.Max(_elderWorst, dt);
            if (_elderTime >= 2f) FinishElder();
        }
        if (room == Protocol.WardenScene)
            WardenFlameTiming.Sample(dt);
        _duration += dt;
        _frames++;
        _peak = Mathf.Max(_peak, dt);
        if (dt > 1f / 30f) _slow++;
        if (_duration < 5f) return;
        ModLog.Info($"[CoopAudioTiming] enemyDispatchMs={EnemyAudioDispatch.Milliseconds(_frames)} " +
            $"otherDispatchMs={OtherAudioDispatch.Milliseconds(_frames)} spatialMs={RemoteAudioSpatial.Milliseconds(_frames)} " +
            $"enemyPackets={EnemyAudioPackets} spatialUpdates={RemoteSpatialUpdates}");
        CoopVfxTiming.Report(room, _frames);
        if (room == Protocol.WardenScene)
            WardenFlameTiming.Report();
        ModLog.Info($"[CoopFrameTiming] room={room} executor={executor} fps={_frames / _duration:F1} " +
            $"worstMs={_peak * 1000f:F1} over33ms={_slow} gc0={GC.CollectionCount(0) - _collections} " +
            $"queueMs={Queue.Milliseconds(_frames)} enemiesMs={Enemies.Milliseconds(_frames)} " +
            $"bossesMs={Bosses.Milliseconds(_frames)} particleApplyMs={ParticleApply.Milliseconds(_frames)} " +
            $"particleUpdateMs={ParticleUpdate.Milliseconds(_frames)} samples={ParticleSamples} " +
            $"clones={ParticleClones} scans={ParticleScans} peakRemoteVisuals={_peakRemote} " +
            $"fightScans={FightScans} areaScans={AreaScans} launches={Launches} displays={Displays} " +
            DispatchSummary());
        Reset();
    }

    private static void Reset()
    {
        _duration = _peak = 0f;
        _frames = _slow = _peakRemote = ParticleScans = ParticleClones = ParticleSamples = 0;
        Queue = Enemies = Bosses = ParticleApply = ParticleUpdate = default;
        EnemyAudioDispatch = OtherAudioDispatch = RemoteAudioSpatial = default;
        EnemyAudioPackets = RemoteSpatialUpdates = 0;
        _collections = GC.CollectionCount(0);
        _busiest = _slowest = Launches = Displays = FightScans = AreaScans = 0;
        _slowestTicks = 0;
        Array.Clear(DispatchTicks, 0, DispatchTicks.Length);
        Array.Clear(DispatchCounts, 0, DispatchCounts.Length);
    }
}
#endif
