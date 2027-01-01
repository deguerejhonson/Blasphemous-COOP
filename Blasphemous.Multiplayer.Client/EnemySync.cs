using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.Audio;
using Blasphemous.Multiplayer.Client.BossSync;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Client.ProgressSync.Helpers.PersistentObjects;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using Gameplay.GameControllers.Effects.Entity;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Entities.Animations;
using Gameplay.GameControllers.Entities.StateMachine;
using Gameplay.GameControllers.Enemies.BellCarrier;
using Gameplay.GameControllers.Enemies.Framework.IA;
using Gameplay.GameControllers.Enemies.Framework.Damage;
using Gameplay.GameControllers.Enemies.WallEnemy;
using Gameplay.GameControllers.Enemies.WallEnemy.AI;
using Gameplay.GameControllers.Penitent;
using HarmonyLib;
using NodeCanvas.BehaviourTrees;
using System;
using System.Collections.Generic;
using System.Globalization;
using Tools.Level.Layout;
using Tools.Level.Utils;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Blasphemous.Multiplayer.Client;

[HarmonyPatch(typeof(Entity), nameof(Entity.Damage))]
internal static class EnemySync
{
    internal const string EventPrefix = Protocol.CommonEnemyAudioPrefix;
    internal const string DamageIdPrefix = Protocol.CommonEnemyDamagePrefix;
    internal static bool Enabled { get; private set; } = true;
    private static readonly Dictionary<string, Enemy> Enemies = new();
    private static readonly Dictionary<Enemy, string> Keys = new();
    private static readonly Dictionary<string, EnemySpawnPoint> Spawners = new();
    // Ordinary points missing on this PC still have a key, even before CreateEnemy.
    private static readonly Dictionary<string, EnemySpawnPoint> MissingSpawns = new();
    // Index the arena's inactive points, not the actors. Future waves must not
    // enter RoomLife, targeting or the FSM's death count just by loading a room.
    private static readonly Dictionary<string, EnemySpawnPoint> ArenaPoints = new();
    private static readonly HashSet<EnemySpawnPoint> AdmittedArenaPoints = new();
    private static readonly Dictionary<string, float> RoomLife = new();
    private static readonly HashSet<string> ConfirmedEnemies = new();
    private static readonly HashSet<Enemy> HiddenEnemies = new();
    private static readonly Dictionary<Enemy, float> GuestLife = new();
    private static readonly Dictionary<Enemy, Vector3> RemotePositions = new();
    private static readonly Dictionary<Enemy, Replica> Replicas = new();
    private static readonly HashSet<string> ReceivedRewards = new();
    private static readonly HashSet<Enemy> RewardedEnemies = new();
    private static readonly HashSet<string> ConsumedInSession = new();
    private static readonly HashSet<EnemySpawnPoint> RiposteSpawns = new();
    private static readonly HashSet<EnemySpawnPoint> HiddenStandbyPoints = new();
    private static readonly List<float> PendingRewards = new();
    private static readonly List<RoomEvent> PendingRoomEvents = new();
    private static readonly Dictionary<string, RoomEvent> PendingMotions = new();
    private static readonly List<string> AppliedMotions = new();
    private static readonly List<Enemy> NewRoomSpawns = new();
    private static readonly System.Reflection.MethodInfo ReleaseDeadSpawn =
        AccessTools.DeclaredMethod(typeof(EnemySpawnPoint), "OnEntityDie");
    private static readonly System.Reflection.FieldInfo PlayerSpawnListeners =
        AccessTools.DeclaredField(typeof(SpawnManager), "OnPlayerSpawn");
    private static EnemySpawnPoint _reopeningSpawn;
    private static string _authority;
    internal const float SnapshotInterval = 1f / 60f;
    internal const double EffectInterval = 1.0 / 30.0;
    private static double _nextEffectFrames;
    private static float _nextRefresh, _nextMotion, _nextTargeting;

    // Keep the 30 Hz grid across frame rounding. After a stall, send one current
    // sample and restart from now rather than replaying missed ticks in a burst.
    internal static bool EffectSampleDue(float now, ref double next)
    {
        if (now + 0.0005 < next)
            return false;
        next = (next == 0 || now - next >= EffectInterval ? now : next) + EffectInterval;
        return true;
    }

    private static int _rewardSequence, _roomVersion, _initializeSpawnsAfterFrame;
    private static long _receivedEventOrder;
    private static bool _roomReady, _snapshotReceived, _resetRoom, _spawnsReconciled, _applyingDamage, _applyingPlayerHit;

#if COOP_DEBUG_TOOLS
    private static Cadence _cadence;

    private struct Cadence
    {
        private float _start;
        private int _frames;
        internal int MotionTicks, EffectTicks, Received, Replaced, Samples, Starved, NativePoses, Skipped, Sent;

        internal void Report(float now)
        {
            if (_frames++ == 0)
                _start = now - Time.unscaledDeltaTime;
            float seconds = now - _start;
            if (seconds < 5f)
                return;
            if (Enemies.Count > 0 || Received != 0)
            {
                string detail = Executor
                    ? $"motionHz={MotionTicks / seconds:F1} effectHz={EffectTicks / seconds:F1} sent={Sent} skipped={Skipped}"
                    : $"received={Received} replaced={Replaced} pastLastSample={Starved}/{Samples} bufferMs={EnemyTimeline.Delay * 1000f:F1} clipPoses={NativePoses}";
                ModLog.Info($"[CoopEnemyTiming] room={Room} executor={Executor} " +
                    $"fps={_frames / seconds:F1} fixedMs={Time.fixedDeltaTime * 1000f:F1} {detail}");
            }
            this = default;
        }
    }
#endif

    private sealed class Replica
    {
        internal readonly List<Behaviour> Paused = new();
        internal readonly List<BehaviourTreeOwner> Trees = new();
        internal readonly List<Rigidbody2D> Bodies = new();
        internal SpriteRenderer Renderer;
        internal Sprite OriginalSprite;
        internal bool OriginalVisibility, UsesReceivedSprite;
        internal WallEnemy Alcove;
        internal BellCarrier Carrier;
        internal bool OriginalCarrierBlock;
        internal Collider2D GhostHurtbox;
        internal bool OriginalGhostHurtbox;
        internal float OriginalAlpha;
#if COOP_DEBUG_TOOLS
        internal bool LoggedInvisibleHit, LoggedAlcoveRepair;
#endif
        internal Vector3 OriginalSpritePosition, OriginalSpriteScale;
        internal Quaternion OriginalSpriteRotation;
        internal Transform Root;
        internal Animator Animator;
        internal bool OriginalAnimatorEnabled;
        internal bool OriginalAnimatorFireEvents, OriginalAnimatorRootMotion;
        internal float OriginalAnimatorSpeed;
        internal RemoteTransformSmoother MotionSmoother;
        internal readonly Queue<VisualSnapshot> Visuals = new();
        internal long PresentedOrder;
        internal float LastStamp = -1f;
        internal readonly EnemySpritePlayback Clip = new();
    }

    private readonly struct RoomEvent
    {
        internal readonly string Sender;
        internal readonly string[] Parts;
        internal readonly long Order;

        internal RoomEvent(string sender, string[] parts, long order)
        {
            Sender = sender;
            Parts = parts;
            Order = order;
        }
    }

    private struct VisualSnapshot
    {
        internal float Time;
        internal float Phase, Rate;
        internal int StateHash, ClipKey;
        internal Vector3 SpriteOffset, SpriteScale;
        internal float SpriteAngle;
        internal byte Alpha;
        internal bool HasSpriteTransform;
        internal long Order;
        internal string Sprite;
        internal bool FlipX;
        internal bool FlipY;
    }

    internal static bool HasAuthoritativeTargets => Active && Executor;
    internal static bool IsRoomSender(string player) => Active && _roomReady && _authority == player;
    internal static bool IsRoomSyncActive => Active && _roomReady;
    internal static bool CanShareAudio =>
        Main.Multiplayer?.NetworkManager?.IsConnected == true && Main.Multiplayer.CurrentlyInLevel &&
        Core.LevelManager?.InsideChangeLevel == false && !string.IsNullOrEmpty(Room);
    internal static int RoomVersion => _roomVersion;
    internal static bool CanSyncEncounterSetup => Active;
    internal static bool CanSyncEncounters => Active && Core.LevelManager?.InsideChangeLevel == false;
    internal static bool IsEncounterExecutor => _authority != null && _authority == Main.Multiplayer.PlayerName;

    private static string Room => Core.LevelManager?.currentLevel?.LevelName;
    private static bool Connected => Main.Multiplayer?.NetworkManager?.IsConnected == true &&
        Main.Multiplayer.SteamSessionManager?.IsInLobby == true && Main.Multiplayer.CurrentlyInLevel;
    private static bool Active => Enabled && Connected;
    private static bool Executor => _roomReady && _authority == Main.Multiplayer.PlayerName;

    internal static bool SetEnabled(bool enabled)
    {
        if (!Connected || !Main.Multiplayer.SteamSessionManager.IsHost)
            return false;
        Main.Multiplayer.NetworkManager.SendPlayerAudio(EventPrefix + Room + (enabled ? "/config/on" : "/config/off"));
        return true;
    }

    internal static void LeaveRoom(string room)
    {
        if (Active && Executor)
        {
            CaptureRoomEnemies(room);
            SendRoomLife(room);
        }
        ClearRoom();
    }

    internal static void ClearRoom(bool clearAudio = true)
    {
        if (clearAudio)
            EnemyLoopAudioSync.ClearRoom();
        ReleaseGuestState();
        RiposteSpawns.Clear();
        SpecialEncounterSync.ClearRoom();
        WorldEventSync.ClearRoom();
        ClearActors();
        PendingRoomEvents.Clear();
        PendingMotions.Clear();
        _receivedEventOrder = 0;
        _authority = null;
        _roomVersion = 0;
        _roomReady = false;
        _snapshotReceived = false;
        _resetRoom = false;
        _spawnsReconciled = false;
    }

    private static void ClearActors()
    {
        EnemyTargeting.Clear();
        EnemyExecutionSync.Clear();
        Enemies.Clear();
        Keys.Clear();
        Spawners.Clear();
        ArenaPoints.Clear();
        AdmittedArenaPoints.Clear();
        HiddenStandbyPoints.Clear();
        MissingSpawns.Clear();
        NewRoomSpawns.Clear();
        RoomLife.Clear();
        ConfirmedEnemies.Clear();
        EnemyDeathVisuals.ClearDeaths();
        UniversalProjectileSync.Clear();
        ExpositoWurmSync.Clear();
        BurntFaceSync.ClearMotion();
        ThreeAnguishesSync.ClearMotion();
        EnemyTrapSync.Clear();
        RewardedEnemies.Clear();
        _nextRefresh = 0f;
        _nextMotion = 0f;
        _nextEffectFrames = 0f;
        BossPlayback.ResetRoomStream();
        EnemyTimeline.Reset();
        LastSent.Clear();
#if COOP_DEBUG_TOOLS
        _cadence = default;
#endif
        _nextTargeting = 0f;
    }

    internal static void OnPeerEnteredRoom(string playerName)
    {
        WorldMovementSync.OnPeerEnteredRoom(playerName);
        if (HasAuthoritativeTargets)
        {
            LastSent.Clear();
            _nextRefresh = 0f;
        }
    }

    internal static void ResetSessionState()
    {
        PendingRewards.Clear();
        ReceivedRewards.Clear();
        ConsumedInSession.Clear();
    }

    internal static void ShareNativeReward(Enemy enemy, bool execution)
    {
        if (!IsAuthoritativeEnemy(enemy) || !(enemy.purgePointsWhenDead > 0f) || !RewardedEnemies.Add(enemy))
            return;
        float amount = enemy.purgePointsWhenDead * (execution ? 1.5f : 1f);
        SendRoomEvent("reward/" +
            (++_rewardSequence).ToString(CultureInfo.InvariantCulture) + "/" + amount.ToString("R", CultureInfo.InvariantCulture));
    }

    private static void ReleaseGuestState(bool keepEnemyState = false)
    {
        EnemyDeathVisuals.ClearReplicas();
        if (!keepEnemyState)
        {
            foreach (var enemy in HiddenEnemies)
                if (enemy != null && !enemy.Dead)
                    enemy.gameObject.SetActive(true);
            HiddenEnemies.Clear();
            foreach (var original in GuestLife)
                if (original.Key != null && !original.Key.Dead)
                    EnemyScaling.SetLife(original.Key, original.Value);
            GuestLife.Clear();
        }
        ConfirmedEnemies.Clear();
        RemotePositions.Clear();
        foreach (var replica in Replicas.Values)
            RestoreReplica(replica);
        Replicas.Clear();
    }

    internal static void Update()
    {
        if (!Active || Core.LevelManager?.InsideChangeLevel != false)
            return;
        if (!_roomReady)
        {
            if (!_snapshotReceived)
                return;
            ResumeRoom();
            if (!_roomReady)
                return;
        }
        // Standby activations can finish after a replicated death, including
        // a second proximity trigger aimed at the same actor. Arena VFX have
        // their own delayed-activation guard in WorldEventSync.
        foreach (var spawn in HiddenStandbyPoints)
        {
            var enemy = spawn != null ? spawn.SpawnedEnemy : null;
            if (enemy != null && enemy.gameObject.activeSelf && HiddenEnemies.Contains(enemy))
                enemy.gameObject.SetActive(false);
        }
        SpecialEncounterSync.Update(Room);
        WorldEventSync.Update();
        if (NewRoomSpawns.Count != 0 && Time.frameCount >= _initializeSpawnsAfterFrame)
        {
            if (Executor)
                InitializeNewSpawns();
            else
                NewRoomSpawns.Clear();
        }
        if (!Main.Multiplayer.SteamSessionManager.IsHost)
            foreach (var player in Main.Multiplayer.OtherPlayerManager.AllActivePlayers)
                player?.SetBossTargetEnabled(Executor);

        float now = Time.unscaledTime;
        if (Executor && now + 0.0001f >= _nextMotion)
        {
            // Carry small frame-time errors across ticks. A slow frame sends one fresh sample.
            _nextMotion = _nextMotion == 0f || now - _nextMotion >= SnapshotInterval
                ? now + SnapshotInterval : _nextMotion + SnapshotInterval;
            bool refreshTargets = now >= _nextTargeting;
            if (refreshTargets)
            {
                _nextTargeting = now + 0.1f;
                EnemyTrapSync.SendFrames();
            }
#if COOP_DEBUG_TOOLS
            _cadence.MotionTicks++;
#endif
            CaptureRoomEnemies(refreshTargets: refreshTargets);
            UniversalProjectileSync.SendFrames();
            EnemyDeathVisuals.SendFrames();
        }
        else if (!Executor)
        {
            ApplyPendingMotions();
            EnemyTimeline.Tick(now);
            EnemyDeathVisuals.CompleteExpired(HideReplicatedEnemy);
            foreach (var remote in RemotePositions)
                if (remote.Key != null && remote.Key.gameObject.activeInHierarchy && !EnemyDeathVisuals.IsPresenting(remote.Key) &&
                    Replicas.TryGetValue(remote.Key, out var replica))
                    AdvanceReplica(replica);
#if COOP_DEBUG_TOOLS
            long visualStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            UniversalProjectileSync.UpdateGuest();
#if COOP_DEBUG_TOOLS
            CoopVfxTiming.Playback.Add(visualStart);
#endif
        }

        if (Executor && EffectSampleDue(now, ref _nextEffectFrames))
        {
            UniversalProjectileSync.SendNativeEffectFrames();
#if COOP_DEBUG_TOOLS
            _cadence.EffectTicks++;
#endif
        }
#if COOP_DEBUG_TOOLS
        _cadence.Report(now);
#endif

        if (Executor)
            UniversalProjectileSync.SendImpactFrames();

        if (Time.unscaledTime < _nextRefresh)
            return;
        _nextRefresh = Time.unscaledTime + 0.75f;
        RefreshEnemies();
        if (PendingRewards.Count > 0 && Core.Logic?.Penitent is Penitent recipient && Core.GuiltManager != null)
        {
            float multiplier = recipient.Stats.PurgeStrength.Final * Core.GuiltManager.GetPurgeGainFactor();
            foreach (float amount in PendingRewards)
                recipient.Stats.Purge.Current += amount * multiplier;
            PendingRewards.Clear();
        }
        if (Executor)
            SendRoomLife();
    }

    private static void CaptureRoomEnemies(string leavingRoom = null, bool refreshTargets = false)
    {
        foreach (var pair in Enemies)
        {
            var enemy = pair.Value;
            if (enemy == null)
                continue;

            float life = enemy.Dead || HiddenEnemies.Contains(enemy) ? 0f : EnemyScaling.Capture(enemy);
            RoomLife[pair.Key] = life;
            if (life <= 0f || !enemy.gameObject.activeInHierarchy)
                continue;
            if (refreshTargets)
                EnemyTargeting.UpdateTarget(enemy);
            SendMotion(pair.Key, enemy, leavingRoom);
        }
    }

    private static void SendRoomLife(string scene = null)
    {
        foreach (var state in RoomLife)
            Send("life", state.Key, state.Value, scene);
    }

    private static void RefreshEnemies(string missingKey = null)
    {
        foreach (var spawn in Object.FindObjectsOfType<EnemySpawnPoint>())
        {
            // An initially inactive point was absent from the room's spawn index.
            // Reuse the normal lookup for an unknown actor, only on confirmed life.
            if (missingKey != null && spawn.SpawnedEnemy == null && IsOrdinarySpawn(spawn) &&
                SpawnKey(spawn) == missingKey)
            {
                MissingSpawns[missingKey] = spawn;
                RecoverMissingSpawn(missingKey, spawn);
                missingKey = null;
            }
            RegisterSpawn(spawn);
        }
    }

    private static bool IsOrdinarySpawn(EnemySpawnPoint spawn) =>
        spawn != null && spawn.isActiveAndEnabled && spawn.EnablePersistence &&
        !spawn.SpawnOnArena && !spawn.EnemySpawnDisabled && spawn.SelectedEnemy != null &&
        (spawn.SpawnEnabledEnemy || IsProximityStandby(spawn)) &&
        !IsScriptedWaveSpawn(spawn) && IsRoomSpawn(spawn);

    // Single-trigger ambushes have no shared gates or wave counter. Unlike
    // REGULAR variants, the unnamed standby actors here are selected by
    // EnableStandByEnemies. Only a visible executor pose can wake a replica.
    private static bool IsProximityStandby(EnemySpawnPoint spawn) =>
        string.IsNullOrEmpty(spawn.EntityName) && Room is
            "D05Z01S02" or "D05Z01S08" or "D05Z02S01" or "D05Z02S03" or
            "D05Z02S05" or "D05Z02S06" or "D05Z02S11" or "D09Z01S07";

    // Only a positive life message from this room's executor can reopen a
    // locally consumed point. Cached motion alone must never resurrect an actor.
    private static void RecoverMissingSpawn(string key, EnemySpawnPoint spawn)
    {
        if (_reopeningSpawn != null || Core.LevelManager?.InsideChangeLevel != false ||
            !IsOrdinarySpawn(spawn) || SpawnKey(spawn) != key)
            return;
        var enemy = spawn.SpawnedEnemy;
        if (enemy != null && (!enemy.Dead || EnemyExecutionSync.OwnsTarget(enemy) ||
            EnemyDeathVisuals.IsPresenting(enemy) || EnemyExecutionSync.HasPrompt(enemy)))
            return;

        ReopenMissingRoomSpawn(spawn);
#if COOP_DEBUG_TOOLS
        if (spawn.SpawnedEnemy != null && spawn.SpawnedEnemy != enemy)
            ModLog.Info($"[CoopEnemyVisibility] room={Room} key={key} recovered={spawn.SpawnedEnemy.name} reason=late-life");
#endif
    }

    // The riposte tutorial selects one of two identical prefabs at each position.
    // EnemySpawner consumes the position for both. Never register the reserve copy.
    private static bool IsRiposteVariant(EnemySpawnPoint spawn) =>
        !spawn.SpawnEnabledEnemy && spawn.EnablePersistence && !spawn.SpawnOnArena &&
        (spawn.EntityName == "Tutorial" || spawn.EntityName == "Regular") &&
        spawn.gameObject.scene.name == "D01Z01S01_LOGIC";

    internal static void ObserveRiposteSelection(Tools.PlayMaker.Action.EnableStandByEnemies action)
    {
        if (action.Fsm?.Name != "TutorialTrigger" || action.EnemySpawnPoint?.Values == null)
            return;
        foreach (var value in action.EnemySpawnPoint.Values)
            if (value is GameObject point && point != null && point.activeInHierarchy &&
                point.GetComponentInChildren<EnemySpawnPoint>() is EnemySpawnPoint spawn &&
                IsRiposteVariant(spawn))
            {
                RiposteSpawns.Add(spawn);
                if (IsRoomSyncActive && spawn.SpawnedEnemy == null)
                    ReopenMissingRoomSpawn(spawn);
                RegisterSpawn(spawn);
            }
    }

    private static bool IsSelectedRiposteSpawn(EnemySpawnPoint spawn)
    {
        if (!IsRiposteVariant(spawn) || RiposteSpawns.Contains(spawn))
            return true;
        // A session may start after the native selection has already run.
        if (spawn.SpawnedEnemy == null || !spawn.SpawnedEnemy.gameObject.activeInHierarchy)
            return false;
        RiposteSpawns.Add(spawn);
        return true;
    }

    private static bool IsRoomSpawn(EnemySpawnPoint spawn) =>
        BreakableSyncManager.IsRoomLayer(Room, spawn.gameObject.scene.name) &&
        IsSelectedRiposteSpawn(spawn) &&
        ((!spawn.SpawnOnArena && !spawn.EnemySpawnDisabled &&
          (spawn.SpawnEnabledEnemy || !IsManagedArenaPoint(spawn)) &&
          spawn.GetComponent<CherubCaptorSpawnConfigurator>() == null) || IsScriptedWaveSpawn(spawn));

    private static bool IsScriptedWaveSpawn(EnemySpawnPoint spawn) =>
        AdmittedArenaPoints.Contains(spawn) || SpecialEncounterSync.IsAmbushSpawn(spawn) || WorldEventSync.IsWaveSpawn(spawn);

    internal static bool IsManagedArenaPoint(EnemySpawnPoint spawn) =>
        spawn != null && !spawn.SpawnEnabledEnemy && !spawn.EnemySpawnDisabled && spawn.SelectedEnemy != null &&
        BreakableSyncManager.IsRoomLayer(Room, spawn.gameObject.scene.name) &&
        (WorldEventSync.ArenaFor(spawn) != null || SpecialEncounterSync.IsAmbushSpawn(spawn));

    // Restore missing objects before the native squad lookup by name. Do not
    // admit future waves or another fight in the same room to life replication.
    internal static void PrepareArenaStandby(WorldEvent definition)
    {
        if (!IsRoomSyncActive || _reopeningSpawn != null)
            return;
        foreach (var pair in ArenaPoints)
        {
            var spawn = pair.Value;
            if (spawn != null && spawn.isActiveAndEnabled && spawn.SpawnedEnemy == null &&
                !IsEncounterEnemyDefeated(pair.Key) && WorldEventSync.ArenaFor(spawn) == definition)
                ReopenMissingRoomSpawn(spawn, prepareStandby: true);
        }
    }

    // EnableStandByEnemies only activates pre-existing objects. Recover a missing
    // standby actor through its own spawn point before the native iterator runs.
    internal static void PrepareArenaEnemy(EnemySpawnPoint spawn, string key = null)
    {
        if (!CanSyncEncounters || !IsManagedArenaPoint(spawn) || !spawn.isActiveAndEnabled)
            return;
        key ??= SpawnKey(spawn);
        ArenaPoints[key] = spawn;
        bool first = AdmittedArenaPoints.Add(spawn);
        var actor = spawn.SpawnedEnemy;
        if (_reopeningSpawn == null && !IsEncounterEnemyDefeated(key) &&
            (actor == null || (actor.Dead && RoomLife.TryGetValue(key, out float life) && life > 0f &&
                !EnemyExecutionSync.OwnsTarget(actor) && !EnemyDeathVisuals.IsPresenting(actor) &&
                !EnemyExecutionSync.HasPrompt(actor))))
            ReopenMissingRoomSpawn(spawn, prepareStandby: true);
        RegisterSpawn(spawn);
#if COOP_DEBUG_TOOLS
        if (first)
        {
            string tag = WorldEvent.Find(Room, "confessor") != null ? "CoopConfessor" : "CoopTrapArena";
            ModLog.Info($"[{tag}] room={Room} version={_roomVersion} executor={IsEncounterExecutor} key={key} point={spawn.name} wave={spawn.EntityName} actor={spawn.SpawnedEnemy != null} defeated={IsEncounterEnemyDefeated(key)}");
        }
#endif
    }

    // Independent of local PlayMaker progress. Only call for a validated event
    // from the current executor, never for an arbitrary key supplied by a peer.
    private static void ResolveArenaEnemy(string key)
    {
        // During a handoff the incoming executor also consumes the room snapshot
        // before _roomReady turns on local AI.
        if (!Executor && ArenaPoints.TryGetValue(key, out var point) &&
            !IsEncounterEnemyDefeated(key) && !WorldEventSync.ArenaFinished(point))
            PrepareArenaEnemy(point, key);
    }

    internal static void RegisterSpawn(EnemySpawnPoint spawn, bool newlyCreated = false)
    {
        Enemy enemy = spawn.SpawnedEnemy;
        if (!Active || Core.LevelManager?.InsideChangeLevel != false || string.IsNullOrEmpty(Room) ||
            !IsRoomSpawn(spawn) || enemy == null || Keys.ContainsKey(enemy) ||
            Main.Multiplayer.BossSyncManager.IsCurrentBoss(enemy))
            return;

        string key = SpawnKey(spawn);
#if COOP_DEBUG_TOOLS
        if (RiposteSpawns.Contains(spawn))
            ModLog.Info($"[CoopRiposte] room={Room} version={_roomVersion} point={spawn.name} variant={spawn.EntityName} key={key} defeated={IsEncounterEnemyDefeated(key)}");
#endif
        RegisterEnemy(enemy, key, spawn, newlyCreated);
    }

    internal static void RegisterEncounterEnemy(Enemy enemy, string key)
    {
        if (CanSyncEncounters && enemy != null && !Keys.ContainsKey(enemy))
            RegisterEnemy(enemy, key, null, newlyCreated: false);
    }

    private static void RegisterEnemy(Enemy enemy, string key, EnemySpawnPoint spawn, bool newlyCreated)
    {
        if (Enemies.TryGetValue(key, out var previous) && !ReferenceEquals(previous, null))
        {
            if (previous != null && !previous.Dead && previous.gameObject.activeSelf)
            {
                if (Spawners.TryGetValue(key, out var originalSpawn) && originalSpawn != null && originalSpawn != spawn)
                    return;
                EnemyShadowVisibility.Hide(previous);
                previous.gameObject.SetActive(false);
            }
            EnemyExecutionSync.RetirePrompt(previous);
            EnemyDeathVisuals.EndReplica(previous);
            LastSent.Remove(key);
            Keys.Remove(previous);
            HiddenEnemies.Remove(previous);
            GuestLife.Remove(previous);
            RemotePositions.Remove(previous);
            if (Replicas.TryGetValue(previous, out var retired))
            {
                RestoreReplica(retired);
                Replicas.Remove(previous);
            }
        }
        MissingSpawns.Remove(key);
        Enemies[key] = enemy;
        Keys[enemy] = key;
        if (spawn != null)
        {
            Spawners[key] = spawn;
            if (Room == WorldEvent.CounterRoom)
                WorldEventSync.RegisterCounterActor(spawn);
        }
        if (newlyCreated)
        {
            NewRoomSpawns.Add(enemy);
            _initializeSpawnsAfterFrame = Time.frameCount + 2;
        }
        if (!_roomReady)
            return;
        if (Executor)
        {
            if (RoomLife.TryGetValue(key, out float life))
            {
                if (life <= 0f)
                    HideReplicatedEnemy(enemy);
                else if (!enemy.Dead)
                    EnemyScaling.SetLife(enemy, life);
            }
            else
                RoomLife[key] = enemy.Dead ? 0f : EnemyScaling.Capture(enemy);
        }
        else
        {
            PauseGuestEnemy(enemy);
            if (RoomLife.TryGetValue(key, out float life))
                ApplyReplicaLife(enemy, life);
        }
    }

    private static void InitializeNewSpawns()
    {
        var player = Core.Logic?.Penitent;
        var spawn = Core.SpawnManager;
        if (player == null || spawn == null)
            return;
        if (PlayerSpawnListeners?.GetValue(spawn) is SpawnManager.SpawnEvent listeners)
        {
            foreach (var listener in listeners.GetInvocationList())
            {
                if (listener.Target is not Component component || component == null)
                    continue;
                foreach (var enemy in NewRoomSpawns)
                    if (enemy != null && enemy.gameObject.activeInHierarchy && component.transform.IsChildOf(enemy.transform))
                    {
                        // Initialize only the enemy that was reconstructed after the player spawned.
                        try
                        {
                            ((SpawnManager.SpawnEvent)listener)(player);
                        }
                        catch (Exception error)
                        {
                            ModLog.Warn($"[CoopEnemy] Native initialization of {enemy.name} failed: {error.GetBaseException().Message}");
                        }
                        break;
                    }
            }
        }
        NewRoomSpawns.Clear();
    }

    private static string SpawnKey(EnemySpawnPoint spawn)
    {
        Transform point = spawn.transform;
        Vector3 position = point.position;
        string key = point.gameObject.scene.name + "@" + string.Format(CultureInfo.InvariantCulture,
            "{0:0.00},{1:0.00},{2:0.00}", position.x, position.y, position.z);
        // Both variants share the same parent and world position. Keep the
        // full path for all other spawns, including overlapping encounter waves.
        if (IsRiposteVariant(spawn))
        {
            key = "riposte:" + key;
            point = point.parent;
        }
        for (Transform node = point; node != null; node = node.parent)
            key = node.name.Length.ToString(CultureInfo.InvariantCulture) + ":" + node.name + key;
        uint hash = 2166136261;
        foreach (char value in key)
            hash = unchecked((hash ^ value) * 16777619);
        return hash.ToString("x8", CultureInfo.InvariantCulture);
    }

    // NewFlagellant calls TakeDamage first. Hold only this synchronous relay until
    // the native KO decision, so both outcomes still produce a single hit packet.
    [HarmonyPatch(typeof(Gameplay.GameControllers.Enemies.NewFlagellant.NewFlagellant), "Damage", new[] { typeof(Hit) })]
    private static class EarlyDamageArea
    {
        internal struct Scope
        {
            internal Enemy Target;
            internal bool Deferred;
        }

        internal static Scope Current;

        private static void Prefix(Enemy __instance, out Scope __state)
        {
            __state = Current;
            Current = new Scope { Target = __instance };
        }

        private static void Finalizer(Scope __state) => Current = __state;
    }

    // Enemy.Execution applies scalar damage before EnemyDamageArea.TakeDamage.
    // Preserve the local decision (riposte, charged attack etc.) on that path only.
    [HarmonyPatch(typeof(Enemy), nameof(Enemy.Execution), new[] { typeof(Hit) })]
    private static class KnockdownHit
    {
        internal struct Scope
        {
            internal Enemy Target;
            internal Hit Hit;
            internal bool Applied;
        }

        internal static Scope Current;

        private static void Prefix(Enemy __instance, Hit __0, out Scope __state)
        {
            __state = Current;
            Current = default;
            if (!_roomReady || !IsMirroredEnemy(__instance) || !__instance.IsExecutable ||
                !(__0.DamageAmount > 0f) || float.IsInfinity(__0.DamageAmount) ||
                __0.AttackingEntity == null || Core.Logic?.Penitent == null ||
                (__0.AttackingEntity.GetComponentInParent<Penitent>() != Core.Logic.Penitent &&
                 !PenitentSkillVisualSync.IsLocalAttackEffect(__0.AttackingEntity)))
                return;
            Current = new Scope { Target = __instance, Hit = __0 };
        }

        private static void Postfix(Enemy __instance, bool __result)
        {
            // The native floor test comes *after* Damage. A rejected KO continues
            // into TakeDamage, which already relays the normal hit.
            if (!ReferenceEquals(Current.Target, __instance))
                return;
            bool knockdown = __result && Current.Applied;
            bool deferred = EarlyDamageArea.Current.Deferred && ReferenceEquals(EarlyDamageArea.Current.Target, __instance);
            if (!knockdown && !deferred)
                return;
            Hit hit = Current.Hit;
            if (knockdown)
            {
                ReplicaStun.Target = __instance;
                ReplicaStun.Frame = Time.frameCount;
                hit.DamageType = DamageArea.DamageType.Stunt;
            }
            if (!Keys.TryGetValue(__instance, out string key) || !ConfirmedEnemies.Contains(key) ||
                EnemyDeathVisuals.IsPresenting(__instance))
                return;
            Main.Multiplayer.NetworkManager.SendBossPlayerDamage(_authority, Room, RoomDamageId(key), hit,
                SwordImpactSync.IsSwordAttack);
        }

        private static void Finalizer(Scope __state) => Current = __state;
    }

    // All native Damage(Hit) implementations that accept Execution(hit) immediately
    // call their own GetStun(hit). Only the room executor should transition the AI.
    [HarmonyPatch]
    private static class ReplicaStun
    {
        internal static Enemy Target;
        internal static int Frame;

        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            foreach (var type in AccessTools.GetTypesFromAssembly(typeof(Enemy).Assembly))
            {
                if (!type.IsSubclassOf(typeof(Enemy)))
                    continue;
                var method = AccessTools.DeclaredMethod(type, nameof(Enemy.GetStun), new[] { typeof(Hit) });
                if (method != null && !method.IsAbstract)
                    yield return method;
            }
        }

        private static bool Prefix(Enemy __instance)
        {
            if (Time.frameCount != Frame || !ReferenceEquals(__instance, Target))
                return true;
            Target = null;
            return false;
        }
    }

    private static bool Prefix(Entity __instance, float amount, string __1, out float __state)
    {
        __state = __instance != null ? __instance.CurrentLife : 0f;
        if (!Active || Executor ||
            !(__instance is Enemy enemy) || !Keys.TryGetValue(enemy, out string key))
            return true;

        // Even at 1 HP the native damage is zero but the hit still causes a KO.
        if (ReferenceEquals(KnockdownHit.Current.Target, enemy) && string.IsNullOrEmpty(__1))
        {
            KnockdownHit.Current.Applied = true;
            return false;
        }
        if (!(amount > 0f) || float.IsInfinity(amount))
            return true;

        if (_roomReady && ConfirmedEnemies.Contains(key) && !IsEncounterEnemyDefeated(key))
        {
            // Execution.OnUse calls KillEntity, which reaches this same damage hook.
            // Send only one request and let the room owner calculate lethal damage.
            if (EnemyExecutionSync.OwnsTarget(enemy))
            {
                Send("execute", key, 0f);
                return false;
            }
#if COOP_DEBUG_TOOLS
            LogInvisibleHit(enemy, key);
#endif
            Send("hit", key, amount);
            if (!PenitentSkillVisualSync.InNativeSkillImpact && !string.IsNullOrEmpty(__1) && __1.Trim().Length != 0)
            {
                var point = enemy.transform.position;
                PlayerAudioSyncManager.PlayEnemySpatialKey(__1, point, eventPath: true);
                UniversalProjectileSync.SendSound(__1, point);
            }
        }
        return false;
    }

    private static void Postfix(Entity __instance, float __state)
    {
        if (Active && Executor && __instance is Enemy enemy && Keys.TryGetValue(enemy, out string key) &&
            enemy.CurrentLife < __state)
        {
            float life = EnemyScaling.Capture(enemy);
            RoomLife[key] = life;
            if (life == 0f)
            {
#if COOP_DEBUG_TOOLS
                if (Spawners.TryGetValue(key, out var point) && RiposteSpawns.Contains(point))
                    ModLog.Info($"[CoopRiposte] room={Room} version={_roomVersion} key={key} defeated=true");
#endif
                EnemyExecutionSync.RetirePrompt(enemy);
                EnemyDeathVisuals.TrackDeath(key, enemy);
            }
            bool skillImpact = PenitentSkillVisualSync.InNativeSkillImpact;
            // Native damage audio is captured when its FMOD instance starts.
            SendRoomEvent("impact/" + key + (skillImpact ? "//skill" : "/"));
            Send("life", key, life);
        }
    }

    internal static bool RelayEnemyHit(EnemyDamageArea area, Hit hit)
    {
        if (!Active || Executor || !(area.OwnerEntity is Enemy enemy) || !Keys.TryGetValue(enemy, out string key))
            return false;
        if (!_roomReady || !ConfirmedEnemies.Contains(key) || IsEncounterEnemyDefeated(key) ||
            EnemyDeathVisuals.IsPresenting(enemy))
            return true;
        if (hit.AttackingEntity == null || Core.Logic?.Penitent == null ||
            (hit.AttackingEntity.GetComponentInParent<Penitent>() != Core.Logic.Penitent &&
             !PenitentSkillVisualSync.IsLocalAttackEffect(hit.AttackingEntity)) ||
            !(hit.DamageAmount > 0f) || float.IsInfinity(hit.DamageAmount))
            return false;

#if COOP_DEBUG_TOOLS
        LogInvisibleHit(enemy, key);
#endif
        if (ReferenceEquals(EarlyDamageArea.Current.Target, enemy) && enemy.IsExecutable && !enemy.Dead)
            EarlyDamageArea.Current.Deferred = true;
        else
            Main.Multiplayer.NetworkManager.SendBossPlayerDamage(_authority, Room, RoomDamageId(key), hit, SwordImpactSync.IsSwordAttack);
        return true;
    }

#if COOP_DEBUG_TOOLS
    private static void LogInvisibleHit(Enemy enemy, string key)
    {
        if (!Replicas.TryGetValue(enemy, out var replica) || replica.LoggedInvisibleHit)
            return;
        var renderer = replica.Renderer;
        if (renderer == null || (renderer.enabled && renderer.sprite != null &&
            renderer.gameObject.activeInHierarchy && renderer.color.a > 0.01f && renderer.isVisible))
            return;
        replica.LoggedInvisibleHit = true;
        ModLog.Warn($"[CoopEnemyVisibility] room={Room} enemy={enemy.name} key={key} pos={enemy.transform.position} " +
            $"pose={replica.PresentedOrder} enabled={renderer.enabled} active={renderer.gameObject.activeInHierarchy} " +
            $"sprite={renderer.sprite != null} alpha={renderer.color.a:F3} visible={renderer.isVisible}");
    }
#endif

    internal static void Receive(string sender, string message)
    {
        if (!Connected)
            return;
        int roomEnd = message.IndexOf('/', EventPrefix.Length);
        int versionEnd = roomEnd >= 0 ? message.IndexOf('/', roomEnd + 1) : -1;
        if (versionEnd <= roomEnd || !int.TryParse(message.Substring(roomEnd + 1, versionEnd - roomEnd - 1), out int version))
            return;
        string scene = message.Substring(EventPrefix.Length, roomEnd - EventPrefix.Length);
        string[] parts = (scene + message.Substring(versionEnd)).Split('/');
        if (parts.Length == 4 && parts[1] == "reward")
        {
            if (version > 0 && int.TryParse(parts[2], out _) && InteractableSoundSync.TryNumber(parts[3], out float tears) &&
                tears > 0f && ReceivedRewards.Add(sender + "/" + version.ToString(CultureInfo.InvariantCulture) + "/" + parts[2]))
                PendingRewards.Add(tears);
            return;
        }
        if (scene != Room || parts.Length < 2)
            return;
        if (parts.Length == 3 && parts[1] == "authority")
        {
            AcceptRoomAuthority(sender, version, parts[2] == "1");
            return;
        }
        if (!Active || version != _roomVersion)
            return;
        if (parts[1] == "ready")
        {
            if (sender == _authority)
                _snapshotReceived = true;
            return;
        }
        var roomEvent = new RoomEvent(sender, parts, ++_receivedEventOrder);
        if (parts[1] == "motion")
        {
            if (!Executor && sender == _authority && (parts.Length == 11 || parts.Length == 12 ||
                    parts.Length == 14 || parts.Length == 15) &&
                InteractableSoundSync.TryNumber(parts[10], out float stamp) && stamp >= 0f &&
                (!PendingMotions.TryGetValue(parts[2], out var pending) ||
                    !InteractableSoundSync.TryNumber(pending.Parts[10], out float previous) || stamp >= previous) &&
                (PendingMotions.Count < 512 || PendingMotions.ContainsKey(parts[2])))
            {
#if COOP_DEBUG_TOOLS
                _cadence.Received++;
                if (PendingMotions.ContainsKey(parts[2]))
                    _cadence.Replaced++;
#endif
                PendingMotions[parts[2]] = roomEvent;
            }
            return;
        }
        if (!_roomReady)
        {
            if (PendingRoomEvents.Count < 2048)
                PendingRoomEvents.Add(roomEvent);
            return;
        }
        ApplyRoomEvent(roomEvent);
    }

    internal static void ReceiveProjectile(ProjectilePacket packet)
    {
        if (packet == null || !Active || packet.Room != Room || packet.Version != _roomVersion ||
            packet.Sender.Length == 0 || (packet.FromObserver ? !IsEncounterExecutor || packet.Sender == _authority :
                IsEncounterExecutor || packet.Sender != _authority)) return;
        UniversalProjectileSync.ReceivePacket(packet, ++_receivedEventOrder,
            !_roomReady || Core.LevelManager.InsideChangeLevel);
    }

    private static void AcceptRoomAuthority(string sender, int version, bool reset)
    {
        if (version == 0)
        {
            WorldEventSync.ReleaseHeldTransitions();
            ClearRoom(clearAudio: false);
            Enabled = false;
            if (!Main.Multiplayer.SteamSessionManager.IsHost)
                foreach (var player in Main.Multiplayer.OtherPlayerManager.AllActivePlayers)
                    player?.SetBossTargetEnabled(false);
            return;
        }
        if (version <= _roomVersion)
            return;

        if (reset && Executor)
            UniversalProjectileSync.ResetNativeEffects();
        Enabled = true;
        _roomVersion = version;
        if (_authority != sender) BossReadiness.ClearSpecial();
        _authority = sender;
        MissingSpawns.Clear();
        _roomReady = false;
        _snapshotReceived = false;
        _resetRoom |= reset;
        _spawnsReconciled = false;
        PendingRoomEvents.Clear();
        PendingMotions.Clear();
        foreach (var replica in Replicas.Values)
            ClearReplicaMotion(replica);
        EnemyTargeting.Clear();
        if (reset)
            EnemyExecutionSync.Clear();
        EnemyDeathVisuals.ClearDeaths();
        UniversalProjectileSync.Clear();
        ExpositoWurmSync.Clear();
        BurntFaceSync.ClearMotion();
        ThreeAnguishesSync.ClearMotion();
        EnemyTrapSync.Clear(reset);
        _nextRefresh = 0f;
        _nextMotion = 0f;
        _nextEffectFrames = 0f;
        BossPlayback.ResetRoomStream();
        EnemyTimeline.Reset();
        LastSent.Clear();
#if COOP_DEBUG_TOOLS
        _cadence = default;
#endif
        _nextTargeting = 0f;
    }

    private static void ResumeRoom()
    {
        if (!_spawnsReconciled)
        {
            if (_resetRoom)
            {
                SpecialEncounterSync.ResetAttempt();
                ResetNativeSpawns();
                WorldEventSync.ResetAttempt();
                _resetRoom = false;
            }

            foreach (var message in PendingRoomEvents)
            {
                var parts = message.Parts;
                if (message.Sender == _authority && parts.Length == 4 && parts[1] == "life" &&
                    InteractableSoundSync.TryNumber(parts[3], out float life) && life >= 0f)
                    RoomLife[parts[2]] = life;
            }
            ReopenMissingRoomSpawns();
            _spawnsReconciled = true;
        }
        // Give rebuilt components their native Start before changing which player runs them.
        if (NewRoomSpawns.Count != 0 && Time.frameCount < _initializeSpawnsAfterFrame)
            return;

        RefreshEnemies();
        if (NewRoomSpawns.Count != 0)
            InitializeNewSpawns();
        foreach (var message in PendingRoomEvents)
            if (message.Sender == _authority && message.Parts[1] == RoomEncounter.StateMessage)
                SpecialEncounterSync.ReceivePhase(message.Parts, snapshot: true);
        SpecialEncounterSync.Apply(Room);

        foreach (var message in PendingRoomEvents)
            if (message.Parts[1] != RoomEncounter.StateMessage &&
                (message.Sender == _authority || IsRoomAudioEvent(message.Parts)))
                ApplyRoomEvent(message);

        ApplyPendingMotions();
        _roomReady = true;
        if (Executor)
        {
            foreach (var entry in RoomLife)
                if (entry.Value <= 0f && Enemies.TryGetValue(entry.Key, out var dead))
                    HideReplicatedEnemy(dead);

            foreach (var entry in RemotePositions)
                if (entry.Key != null)
                {
                    if (Replicas.TryGetValue(entry.Key, out var replica))
                        replica.MotionSmoother?.Snap(entry.Value, entry.Key.transform.rotation,
                            entry.Key.transform.localScale, localPosition: false);
                    else
                        entry.Key.transform.position = entry.Value;
                    entry.Key.Controller?.ResetPreviousPosition();
                }
            ReleaseGuestState(keepEnemyState: true);
            PendingMotions.Clear();
            foreach (var message in PendingRoomEvents)
                if (message.Sender != _authority && !IsRoomAudioEvent(message.Parts))
                    ApplyRoomEvent(message);
        }
        else
        {
            foreach (var enemy in Enemies.Values)
                if (enemy != null && !enemy.Dead)
                    PauseGuestEnemy(enemy);
        }
        PendingRoomEvents.Clear();
        UniversalProjectileSync.ResumeFlights();
        ModLog.Info($"[CoopEnemy] scene={Room} roomVersion={_roomVersion} executor={_authority}");
    }

    private static void ReopenMissingRoomSpawns()
    {
        ArenaPoints.Clear();
        foreach (var spawn in Object.FindObjectsOfType<EnemySpawnPoint>())
        {
            if (IsManagedArenaPoint(spawn))
                ArenaPoints[SpawnKey(spawn)] = spawn;
            ReopenMissingRoomSpawn(spawn);
        }
    }

    private static void ReopenMissingRoomSpawn(EnemySpawnPoint spawn, bool prepareStandby = false)
    {
        if (!IsRoomSpawn(spawn) && !(prepareStandby && IsManagedArenaPoint(spawn)))
            return;

        var enemy = spawn.SpawnedEnemy;
        if (enemy != null && (!enemy.Dead || Main.Multiplayer.BossSyncManager.IsCurrentBoss(enemy)))
            return;
        string key = SpawnKey(spawn);
        if (IsOrdinarySpawn(spawn))
            MissingSpawns[key] = spawn;
        bool hasSharedLife = RoomLife.TryGetValue(key, out float life);
        if (!hasSharedLife && !prepareStandby && IsScriptedWaveSpawn(spawn))
            return;
        if (hasSharedLife && life <= 0f)
            return;
        if (!hasSharedLife && !prepareStandby && (spawn.Consumed || enemy != null) && !ConsumedInSession.Contains(key))
            return;

        if (spawn.HasEnemySpawned)
            ReleaseDeadSpawn?.Invoke(spawn, null);
        if (enemy != null)
        {
            EnemyShadowVisibility.Hide(enemy);
            enemy.gameObject.SetActive(false);
            if (!EnemyExecutionSync.OwnsTarget(enemy))
                Object.Destroy(enemy.gameObject);
#if COOP_DEBUG_TOOLS
            else
                EnemyExecutionDiagnostics.Removing(enemy, "retained-reopen");
#endif
        }

        try
        {
            _reopeningSpawn = spawn;
            spawn.CreateEnemy();
        }
        finally
        {
            _reopeningSpawn = null;
        }
        if (spawn.SpawnedEnemy != null && spawn.SpawnedEnemy != enemy)
        {
            if (RiposteSpawns.Contains(spawn))
                spawn.SpawnedEnemy.gameObject.SetActive(true);
            ModLog.Info($"[CoopEnemy] Restored spawn {key} in {Room}, roomVersion={_roomVersion}");
        }
    }

    [HarmonyPatch(typeof(EnemySpawner), nameof(EnemySpawner.AddConsumedSpawner))]
    private static class RecordConsumedSpawnPatch
    {
        private static void Prefix(EnemySpawnPoint __0)
        {
            if (__0 != null && IsAuthoritativeEnemy(__0.SpawnedEnemy))
                ConsumedInSession.Add(SpawnKey(__0));
        }
    }

    // Keep the game's local consumed-spawn history. Override it only for the
    // native CreateEnemy call that restores a living enemy in the shared room.
    [HarmonyPatch(typeof(EnemySpawner), nameof(EnemySpawner.IsSpawnerConsumed), new[] { typeof(EnemySpawnPoint) })]
    private static class ReopenConsumedSpawnPatch
    {
        private static bool Prefix(EnemySpawnPoint __0, ref bool __result)
        {
            if (_reopeningSpawn == null || _reopeningSpawn != __0)
                return true;
            __result = false;
            return false;
        }
    }

    private static void ResetNativeSpawns()
    {
        // OnDestroyEntity only unregisters native listeners. A destroyed replica
        // can still occupy its spawn slot without ever having fired OnDeath.
        foreach (var spawn in Object.FindObjectsOfType<EnemySpawnPoint>())
        {
            if (!IsRoomSpawn(spawn))
                continue;
            var enemy = spawn.SpawnedEnemy;
            if (enemy == null)
            {
                if (spawn.HasEnemySpawned)
                    ReleaseDeadSpawn?.Invoke(spawn, null);
                continue;
            }
            if (!Keys.TryGetValue(enemy, out string key))
                continue;
            bool sharedDeath = RoomLife.TryGetValue(key, out float life) && life <= 0f;
            if (!enemy.Dead && !sharedDeath && !HiddenEnemies.Contains(enemy) && !EnemyDeathVisuals.IsPresenting(enemy) &&
                !WorldEventSync.IsUnfinishedWaveSpawn(spawn) && !AdmittedArenaPoints.Contains(spawn))
                continue;
            // Dispose the actor so its spawner can rebuild it for the next attempt.
            if (spawn.HasEnemySpawned)
                ReleaseDeadSpawn?.Invoke(spawn, null);
            EnemyShadowVisibility.Hide(enemy);
            enemy.gameObject.SetActive(false);
            if (!EnemyExecutionSync.OwnsTarget(enemy))
                Object.Destroy(enemy.gameObject);
#if COOP_DEBUG_TOOLS
            else
                EnemyExecutionDiagnostics.Removing(enemy, "retained-reset");
#endif
        }
        ReleaseGuestState(keepEnemyState: true);
        HiddenEnemies.Clear();
        GuestLife.Clear();
        ClearActors();
        Core.Logic?.EnemySpawner?.RespawnDeadEnemies();
        // A rest recreates disabled standby actors without rerunning ON LEVEL READY.
        foreach (var spawn in RiposteSpawns)
            if (spawn != null && spawn.gameObject.activeInHierarchy && spawn.SpawnedEnemy != null &&
                !spawn.SpawnedEnemy.Dead && !spawn.SpawnedEnemy.gameObject.activeSelf)
                spawn.SpawnedEnemy.gameObject.SetActive(true);
#if COOP_DEBUG_TOOLS
        ModLog.Info($"[CoopRest] room={Room} version={_roomVersion} recreated={NewRoomSpawns.Count}");
#endif
    }

    private static bool IsRoomAudioEvent(string[] parts) =>
        parts != null && parts.Length >= 2 &&
        (parts[1] == "shot-sound" || parts[1] == "audio-loop" ||
         parts[1] == Protocol.EnemyAudioRefresh || parts[1] == "audio-loop-end");

    internal static bool TrySendAudio(string payload)
    {
        if (!CanShareAudio)
            return false;

        string message = Protocol.RoomEnemyAudioPrefix + Room + "/" + payload;
        if (System.Text.Encoding.UTF8.GetByteCount(message) > byte.MaxValue)
            return false;

        Main.Multiplayer.NetworkManager.SendPlayerAudio(message);
        return true;
    }

    internal static void ReceiveAudio(string sender, string message)
    {
        if (!CanShareAudio || sender == Main.Multiplayer.PlayerName)
            return;

        string[] parts = message.Substring(Protocol.RoomEnemyAudioPrefix.Length).Split('/');
        if (IsRoomAudioEvent(parts) && parts[0] == Room)
            ApplyAudioEvent(sender, parts);
    }

    private static void ApplyAudioEvent(string sender, string[] parts)
    {
        if (parts[1] == "shot-sound")
            UniversalProjectileSync.ReceiveSound(sender, parts);
        else
            EnemyLoopAudioSync.Receive(sender, parts);
    }

    private static void ApplyRoomEvent(RoomEvent message)
    {
        string sender = message.Sender;
        string[] parts = message.Parts;
        switch (parts[1])
        {
            case WorldEvent.RequestMessage:
                if (Executor && sender != _authority)
                    WorldEventSync.Request(sender, parts);
                return;
            case WorldEvent.StateMessage:
                if (sender == _authority)
                    WorldEventSync.Receive(parts);
                return;
            case WorldEvent.ConfessorReadyMessage:
                if (Executor && sender != _authority)
                    WorldEventSync.ReceiveConfessorReady(sender, parts);
                return;
            case WorldEvent.ConfessorSideMessage:
                if (sender == _authority)
                    WorldEventSync.ReceiveConfessorSide(parts);
                return;
            case RoomEncounter.WaitMessage:
                if (sender == _authority)
                    SpecialEncounterSync.ReceiveWait(parts);
                return;
            case RoomEncounter.RequestMessage:
                if (Executor && sender != _authority)
                    SpecialEncounterSync.RequestStart(sender);
                return;
            case RoomEncounter.StateMessage:
                if (sender == _authority)
                {
                    SpecialEncounterSync.ReceivePhase(parts, snapshot: false);
                    SpecialEncounterSync.Apply(Room);
                }
                return;
            case RoomEncounter.LightningMessage:
                if (!IsEncounterExecutor && sender == _authority)
                    SpecialEncounterSync.ReceiveLightning(parts);
                return;
        }
        if (parts[1] == "trap-use")
        {
            if (Executor && sender != _authority && parts.Length == 4)
                EnemyTrapSync.ApplyRequest(sender, parts[2], parts[3] == "1");
            return;
        }
        if (sender == _authority &&
            EnemyTrapSync.Receive(parts, executor: _authority == Main.Multiplayer.PlayerName))
            return;

        if (parts.Length < 3)
            return;
        if (IsRoomAudioEvent(parts))
        {
            ApplyAudioEvent(sender, parts);
            return;
        }
        if (!Executor && sender == _authority && sender != Main.Multiplayer.PlayerName && parts[1] == "native-particle")
        {
            var player = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(sender);
            if (player != null)
            {
                bool fastParticles = parts.Length > 2 && parts[2] == "fast";
                int start = fastParticles ? 3 : 2;
                if (parts.Length <= start + 1 ||
                    !InteractableSoundSync.TryNumber(parts[parts.Length - 1], out float stamp) || stamp < 0f)
                    return;
                if (_roomReady) EnemyTimeline.Observe(stamp);
                PenitentParticleSync.ReceiveRoom(player, parts, fastParticles, _roomReady ? stamp : (float?)null);
            }
            return;
        }
        if (!Executor && _authority == sender && parts[1] == Protocol.ExpositoPoseMessage)
        {
            ExpositoWurmSync.Receive(parts);
            return;
        }
        if (!Executor && _authority == sender &&
            (parts[1] == Protocol.BurntFacePoseMessage || parts[1] == Protocol.BurntFaceActionMessage))
        {
            BurntFaceSync.Receive(parts);
            return;
        }
        if (!Executor && _authority == sender &&
            (parts[1] == Protocol.ThreeAnguishesPoseMessage || parts[1] == Protocol.ThreeAnguishesSummonMessage ||
             parts[1] == Protocol.ThreeAnguishesTrapMessage || parts[1] == Protocol.ThreeAnguishesAttackMessage))
        {
            ThreeAnguishesSync.Receive(parts);
            return;
        }
        if (!Executor && sender == _authority && parts[1] == "death-frame" && parts.Length == 10)
        {
            if (Enemies.TryGetValue(parts[2], out var dying))
                EnemyDeathVisuals.ApplyFrame(dying, parts);
            return;
        }
        if (!Executor && sender == _authority && parts[1] == "death-end" && parts.Length == 3)
        {
            if (Enemies.TryGetValue(parts[2], out var dead) && EnemyDeathVisuals.IsPresenting(dead))
                HideReplicatedEnemy(dead);
            return;
        }
        if (!Executor && sender == _authority && parts[1] == "impact" &&
            (parts.Length == 4 || (parts.Length == 5 && parts[4] == "skill")))
        {
            PlayImpact(parts[2], parts[3], parts.Length == 5);
            return;
        }
        if (parts.Length != 4 ||
            !InteractableSoundSync.TryNumber(parts[3], out float amount) || amount < 0f)
            return;

        string missingKey = null;
        if (!Executor && sender == _authority && parts[1] == "life")
        {
            RoomLife[parts[2]] = amount;
            ConfirmedEnemies.Add(parts[2]);
            if (amount > 0f && (!Enemies.TryGetValue(parts[2], out var current) || current == null || current.Dead))
            {
                if (ArenaPoints.ContainsKey(parts[2]))
                    ResolveArenaEnemy(parts[2]);
                else if (!IsEncounterExecutor)
                {
                    if (!MissingSpawns.TryGetValue(parts[2], out var point) || point == null)
                        Spawners.TryGetValue(parts[2], out point);
                    if (point != null && point.isActiveAndEnabled)
                        RecoverMissingSpawn(parts[2], point);
                    else
                        missingKey = parts[2];
                }
            }
        }
        if (!Enemies.TryGetValue(parts[2], out var enemy) || enemy == null)
        {
            // A death may arrive before this PC reaches the wave. Keep it in
            // RoomLife for the native death checks without scanning the scene.
            if (ArenaPoints.ContainsKey(parts[2]))
                return;
            RefreshEnemies(missingKey);
            if (!Enemies.TryGetValue(parts[2], out enemy) || enemy == null)
                return;
        }

        if (Executor && parts[1] == "execute")
        {
            var player = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(sender);
            if (amount == 0f && player != null && !player.IsDead && !enemy.Dead &&
                enemy.IsExecutable && enemy.gameObject.activeInHierarchy && EnemyExecutionSync.HasPrompt(enemy))
            {
                enemy.KillEntity();
#if COOP_DEBUG_TOOLS
                ModLog.Info($"[CoopExecution] room={Room} key={parts[2]} nativeKill={enemy.Dead}");
#endif
                // Only the initiating PC runs Execution.InteractionEnd, which
                // destroys the target. Retire the authority's copy after OnDeath.
                if (enemy != null && enemy.Dead && !EnemyExecutionSync.OwnsTarget(enemy))
                {
                    EnemyShadowVisibility.Hide(enemy);
                    enemy.gameObject.SetActive(false);
                    Object.Destroy(enemy.gameObject);
                }
            }
            return;
        }

        if (Executor && parts[1] == "hit" && amount > 0f && !enemy.Dead && !_applyingDamage)
        {
            try
            {
                _applyingDamage = true;
                float before = enemy.CurrentLife;
                enemy.Damage(amount, string.Empty);
                if (!enemy.Dead && enemy.CurrentLife < before)
                    EnemyTargeting.RecordHit(enemy, Main.Multiplayer.OtherPlayerManager.FindActivePlayer(sender)?.gameObject);
            }
            finally
            {
                _applyingDamage = false;
            }
        }
        else if (!Executor && parts[1] == "life" && _authority == sender)
            ApplyReplicaLife(enemy, amount);
    }

    private static void ApplyReplicaLife(Enemy enemy, float amount)
    {
        if (amount <= 0f)
        {
            EnemyExecutionSync.RetirePrompt(enemy);
            if (!enemy.Dead && (!_roomReady || !enemy.gameObject.activeSelf) &&
                !EnemyExecutionSync.OwnsTarget(enemy))
            {
                HideReplicatedEnemy(enemy);
                return;
            }
            EnemyShadowVisibility.Hide(enemy);
            if (!enemy.Dead && enemy.gameObject.activeSelf)
            {
                if (GuestLife.ContainsKey(enemy))
                {
                    RemotePositions.Remove(enemy);
                    PauseGuestEnemy(enemy);
                    if (Replicas.TryGetValue(enemy, out var replica))
                    {
                        ClearReplicaMotion(replica);
                        if (replica.GhostHurtbox != null)
                            replica.GhostHurtbox.enabled = false;
                    }
                    EnemyDeathVisuals.TrackReplica(enemy);
                }
                else
                    HideReplicatedEnemy(enemy);
            }
        }
        else if (!enemy.Dead)
        {
            // Life may arrive before motion. Keep the native pose until the executor
            // supplies visibility, since this enemy can already receive hits.
            PauseGuestEnemy(enemy);
            if (!GuestLife.ContainsKey(enemy))
                GuestLife.Add(enemy, EnemyScaling.Capture(enemy));
            EnemyDeathVisuals.EndReplica(enemy);
            EnemyScaling.SetLife(enemy, amount);
            if (HiddenEnemies.Remove(enemy) || (enemy is WallEnemy && !enemy.gameObject.activeSelf &&
                Keys.TryGetValue(enemy, out string key) && Spawners.TryGetValue(key, out var spawn) &&
                IsOrdinarySpawn(spawn)))
                enemy.gameObject.SetActive(true);
            if (enemy is WallEnemy && Replicas.TryGetValue(enemy, out var alcove))
                EnsureAlcoveVisible(alcove);
            if (enemy is BellCarrier && Replicas.TryGetValue(enemy, out var carrier))
                EnsureCarrierVisible(carrier);
        }
    }

    private static void HideReplicatedEnemy(Enemy enemy)
    {
        if (enemy != null)
        {
            if (HiddenEnemies.Add(enemy) && Keys.TryGetValue(enemy, out var key) &&
                Spawners.TryGetValue(key, out var spawn) && spawn != null &&
                !spawn.SpawnOnArena && !spawn.SpawnEnabledEnemy &&
                (RiposteSpawns.Contains(spawn) || AdmittedArenaPoints.Contains(spawn) || IsProximityStandby(spawn)))
                HiddenStandbyPoints.Add(spawn);
            EnemyShadowVisibility.Hide(enemy);
            enemy.gameObject.SetActive(false);
            // WallEnemyDeathBehaviour destroys the native actor on animation exit.
            // A hidden replica is only deactivated, so WallEnemy.OnDestroy cannot release
            // its climbable surface here. Only release the wall captured by this actor.
            if (enemy is WallEnemy alcove && alcove.ClimbableWall != null && !alcove.ClimbableWall.activeSelf)
            {
                alcove.ClimbableWall.SetActive(true);
#if COOP_DEBUG_TOOLS
                ModLog.Info($"[CoopEnemyVisibility] room={Room} alcove={enemy.name} released={alcove.ClimbableWall.name}");
#endif
            }
        }
        EnemyDeathVisuals.EndReplica(enemy);
    }

    internal static bool ShouldHideEnemyShadow(Enemy enemy) =>
        enemy.Dead || !enemy.gameObject.activeInHierarchy ||
        HiddenEnemies.Contains(enemy) || EnemyDeathVisuals.IsPresenting(enemy);

    private static void PlayImpact(string key, string encodedSound, bool skillImpact)
    {
        if (!Enemies.TryGetValue(key, out var enemy) || enemy == null || !enemy.gameObject.activeInHierarchy)
            return;

        if (Core.Audio != null && encodedSound.Length > 0)
        {
            try
            {
                string sound = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encodedSound.Replace('_', '/')));
                if (!string.IsNullOrEmpty(sound))
                    PlayerAudioSyncManager.PlayEnemySpatialKey(sound, enemy.transform.position, eventPath: true);
            }
            catch (FormatException) { }
        }
        var flash = skillImpact ? enemy.GetComponentInChildren<ColorFlash>() : null;
        if (flash != null && flash.isActiveAndEnabled)
            flash.TriggerColorFlash();
        else
            enemy.GetComponentInChildren<DamageEffect.DamageEffectScript>()?.Blink(0.15f, 0.05f);
    }

    private static readonly int CarrierHiddenClip = Animator.StringToHash("bellcarrier_hidden_in_bell_anim");
    private static readonly int CarrierRunning = Animator.StringToHash("Base Layer.Movement.Running");
    private static readonly Dictionary<string, SentPose> LastSent = new();
    private struct SentPose
    {
        internal Vector3 Position, Velocity;
        internal float Time, Angle, Phase, Rate;
        internal int State, Clip;
        internal Sprite Sprite;
        internal bool FlipX, FlipY, Visible, KnockedDown;
        internal byte Alpha;
        internal string Transform;

        internal bool Redundant(SentPose last)
        {
            float dt = Time - last.Time;
            if (dt <= 0f || dt >= 0.049f || State != last.State || Clip != last.Clip ||
                KnockedDown != last.KnockedDown || Rate != last.Rate || Sprite != last.Sprite || Visible != last.Visible || Alpha != last.Alpha ||
                FlipX != last.FlipX || FlipY != last.FlipY || Transform != last.Transform ||
                Mathf.Abs(Mathf.DeltaAngle(Angle, last.Angle)) > 0.01f ||
                Phase < last.Phase || (Clip != 0 && Mathf.Abs(Phase - last.Phase - Rate * dt) > 0.01f))
                return false;
            // Always send accelerations, stops and turns. At most one frame
            // between corrections while moving, two when completely still.
            if (Position == last.Position && last.Velocity == Vector3.zero) return true;
            if (dt >= 0.032f || last.Velocity.sqrMagnitude < 0.001f) return false;
            return (Position - last.Position - last.Velocity * dt).sqrMagnitude < 0.000004f;
        }
    }

    private static void SendMotion(string key, Enemy enemy, string scene)
    {
        var root = enemy.transform;
        Vector3 position = root.position;
        Vector3 rotation = root.eulerAngles;
        var renderer = enemy.SpriteRenderer;
        string spriteTransform = string.Empty;
        if (renderer != null && renderer.transform != root)
        {
            var visual = renderer.transform;
            Vector3 offset = Quaternion.Inverse(root.rotation) * (visual.position - position);
            Vector3 scale = visual.localScale;
            spriteTransform = string.Format(CultureInfo.InvariantCulture,
                "/{0:0.###},{1:0.###},{2:0.###},{3:0.##},{4:0.###},{5:0.###},{6:0.###}",
                offset.x, offset.y, offset.z, Mathf.DeltaAngle(rotation.z, visual.eulerAngles.z),
                scale.x, scale.y, scale.z);
        }
        int stateHash = 0, clipKey = 0;
        float normalizedTime = 0f, rate = 0f;
        var animator = enemy.Animator;
        if (animator != null && animator.isActiveAndEnabled && animator.runtimeAnimatorController != null &&
            animator.layerCount > 0)
        {
            var state = animator.GetCurrentAnimatorStateInfo(0);
            if (state.fullPathHash != 0 && !float.IsNaN(state.normalizedTime) && !float.IsInfinity(state.normalizedTime) &&
                !float.IsNaN(animator.speed) && !float.IsInfinity(animator.speed))
            {
                stateHash = state.fullPathHash;
                normalizedTime = state.normalizedTime;
                if (renderer != null && renderer.transform == animator.transform && renderer.enabled)
                    clipKey = EnemySpritePlayback.Capture(animator, state, out rate);
            }
        }
        var sample = new SentPose
        {
            Time = Time.unscaledTime, Position = position, Angle = rotation.z, Transform = spriteTransform,
            State = stateHash, Phase = normalizedTime, Rate = rate, Clip = clipKey,
            KnockedDown = EnemyExecutionSync.HasPrompt(enemy),
            Visible = renderer != null && renderer.enabled, Sprite = renderer != null ? renderer.sprite : null,
            Alpha = renderer != null ? (byte)Mathf.RoundToInt(Mathf.Clamp01(renderer.color.a) * 255f) : byte.MaxValue,
            FlipX = renderer != null && renderer.flipX, FlipY = renderer != null && renderer.flipY
        };
        if (scene == null && LastSent.TryGetValue(key, out var last))
        {
            if (sample.Redundant(last))
            {
#if COOP_DEBUG_TOOLS
                _cadence.Skipped++;
#endif
                return;
            }
            float elapsed = sample.Time - last.Time;
            if (elapsed > 0.001f && elapsed < 0.1f)
                sample.Velocity = (position - last.Position) / elapsed;
        }
        // A disabled renderer alone is ambiguous. The reserved marker is outside the sprite base64 alphabet.
        string sprite = sample.KnockedDown ? EnemyExecutionSync.Marker :
            sample.Visible ? EnemyDeathVisuals.EncodeSprite(sample.Sprite) : string.Empty;
        string payload = "motion/" + key + "/" + string.Format(CultureInfo.InvariantCulture,
            "{0:0.###}/{1:0.###}/{2:0.###}/{3:0.##}/{4}/{5}/", position.x, position.y, position.z, rotation.z,
            renderer != null && renderer.flipX ? 1 : 0, renderer != null && renderer.flipY ? 1 : 0);
        string animatorPose = stateHash != 0
            ? string.Format(CultureInfo.InvariantCulture, "/{0}/{1:R}/{2:R},{3}", stateHash, normalizedTime, rate, clipKey)
            : string.Empty;
        string prefix = EventPrefix + (scene ?? Room) + "/" + _roomVersion.ToString(CultureInfo.InvariantCulture) + "/" + payload;
        string stamp = "/" + Time.unscaledTime.ToString("R", CultureInfo.InvariantCulture);
        int remaining = byte.MaxValue - System.Text.Encoding.UTF8.GetByteCount(prefix) - stamp.Length;
        // Keep the motion field count unchanged. Opaque poses use the original encoding.
        // A root renderer (or a packet too small for the transform) can carry alpha alone.
        string opacity = sample.Alpha == byte.MaxValue ? string.Empty : sample.Alpha.ToString(CultureInfo.InvariantCulture);
        int alphaBytes = opacity.Length == 0 ? 0 : opacity.Length + 1;
        if (sprite.Length + alphaBytes > remaining)
            sprite = "*";
        if (sprite.Length + spriteTransform.Length + alphaBytes > remaining)
            spriteTransform = string.Empty;
        if (alphaBytes != 0)
            spriteTransform += (spriteTransform.Length == 0 ? "/" : ",") + opacity;
        if (sprite.Length + spriteTransform.Length + animatorPose.Length > remaining)
            animatorPose = string.Empty;
        if (TrySendRoomEvent(payload + sprite + stamp + animatorPose + spriteTransform, scene))
        {
            LastSent[key] = sample;
#if COOP_DEBUG_TOOLS
            _cadence.Sent++;
#endif
        }
    }

    private static void ApplyPendingMotions()
    {
        // Only seed each actor with the newest frame received during loading or a packet burst.
        foreach (var motion in PendingMotions)
        {
            if (ArenaPoints.Count != 0 && ArenaPoints.TryGetValue(motion.Key, out var arenaPoint) &&
                (IsEncounterEnemyDefeated(motion.Key) || WorldEventSync.ArenaFinished(arenaPoint)))
            {
                AppliedMotions.Add(motion.Key);
                continue;
            }
            if (!Enemies.TryGetValue(motion.Key, out var enemy) || enemy == null)
            {
                ResolveArenaEnemy(motion.Key);
                if (!Enemies.TryGetValue(motion.Key, out enemy) || enemy == null)
                    continue;
            }
            if (Time.frameCount < _initializeSpawnsAfterFrame && NewRoomSpawns.Contains(enemy))
                continue;
            if (!enemy.gameObject.activeSelf && !enemy.Dead && !HiddenEnemies.Contains(enemy) &&
                !EnemyDeathVisuals.IsPresenting(enemy) && !EnemyExecutionSync.OwnsTarget(enemy) &&
                Spawners.TryGetValue(motion.Key, out var spawn) && spawn != null)
            {
                if (IsScriptedWaveSpawn(spawn))
                    enemy.gameObject.SetActive(true);
                else if (IsOrdinarySpawn(spawn) && motion.Value.Parts[9].Length != 0 &&
                    motion.Value.Parts[9] != EnemyExecutionSync.Marker)
                {
                    // Keep the newest pose if it arrived before the life message.
                    if (!RoomLife.TryGetValue(motion.Key, out float life))
                        continue;
                    if (life > 0f)
                        enemy.gameObject.SetActive(true);
                }
            }
            ApplyMotion(enemy, motion.Value);
            AppliedMotions.Add(motion.Key);
        }
        foreach (string key in AppliedMotions)
            PendingMotions.Remove(key);
        AppliedMotions.Clear();
    }

    private static void ApplyMotion(Enemy enemy, RoomEvent message)
    {
        string[] parts = message.Parts;
        if (enemy.Dead || EnemyDeathVisuals.IsPresenting(enemy) || HiddenEnemies.Contains(enemy) ||
            !InteractableSoundSync.TryNumber(parts[3], out float x) ||
            !InteractableSoundSync.TryNumber(parts[4], out float y) ||
            !InteractableSoundSync.TryNumber(parts[5], out float z) ||
            !InteractableSoundSync.TryNumber(parts[6], out float angle))
            return;

        ConfirmedEnemies.Add(parts[2]);
        PauseGuestEnemy(enemy);

        var replica = Replicas[enemy];
        // Cached room seeds may belong to the previous executor's time domain.
        if (!InteractableSoundSync.TryNumber(parts[10], out float stamp) ||
            (_roomReady && stamp <= replica.LastStamp))
            return;
        if (_roomReady)
        {
            if (replica.LastStamp < 0f)
                replica.MotionSmoother.Stop();
            replica.LastStamp = stamp;
            EnemyTimeline.Observe(stamp);
        }
        Vector3 point = new Vector3(x, y, z);
        RemotePositions[enemy] = point;
        bool knockedDown = parts[9] == EnemyExecutionSync.Marker;
        if (knockedDown)
            EnemyExecutionSync.ReceivePrompt(enemy, point);
        else
            EnemyExecutionSync.ClearConfirmedPrompt(enemy);
        Quaternion rotation = Quaternion.Euler(0f, 0f, angle);
        bool started = replica.MotionSmoother.SetSnapshotTarget(point, rotation, enemy.transform.localScale,
            localPosition: false, sampleInterval: SnapshotInterval,
            interpolationDelay: EnemyTimeline.Delay, snapDistance: 6f, receivedAt: stamp,
            extrapolate: false, sourceTime: true);

        var pose = new VisualSnapshot
        {
            Time = replica.MotionSmoother.LatestSampleTime,
            Order = message.Order,
            Sprite = knockedDown ? string.Empty : parts[9],
            Alpha = byte.MaxValue,
            FlipX = parts[7] == "1",
            FlipY = parts[8] == "1"
        };
        if (parts.Length >= 14 &&
            (!int.TryParse(parts[11], NumberStyles.Integer, CultureInfo.InvariantCulture, out pose.StateHash) ||
             !InteractableSoundSync.TryNumber(parts[12], out pose.Phase)))
            pose.StateHash = 0;
        if (parts.Length >= 14 && pose.StateHash != 0)
        {
            string[] clip = parts[13].Split(',');
            if (clip.Length == 2 && InteractableSoundSync.TryNumber(clip[0], out pose.Rate))
                int.TryParse(clip[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out pose.ClipKey);
        }
        if (parts.Length == 12 || parts.Length == 15)
            ReadSpriteTransform(parts[parts.Length - 1], ref pose);
        if (started)
        {
            replica.Visuals.Clear();
            ApplyReplicaPose(replica, pose);
            replica.MotionSmoother.AdvanceTo(stamp);
        }
        replica.Visuals.Enqueue(pose);
        if (replica.Visuals.Count > 12)
            replica.Visuals.Dequeue();
    }

    private static void ReadSpriteTransform(string value, ref VisualSnapshot pose)
    {
        string[] fields = value.Split(',');
        if ((fields.Length == 1 || fields.Length == 8) &&
            byte.TryParse(fields[fields.Length - 1], NumberStyles.None, CultureInfo.InvariantCulture, out byte alpha))
            pose.Alpha = alpha;
        if ((fields.Length != 7 && fields.Length != 8) ||
            !InteractableSoundSync.TryNumber(fields[0], out float x) ||
            !InteractableSoundSync.TryNumber(fields[1], out float y) ||
            !InteractableSoundSync.TryNumber(fields[2], out float z) ||
            !InteractableSoundSync.TryNumber(fields[3], out float angle) ||
            !InteractableSoundSync.TryNumber(fields[4], out float sx) ||
            !InteractableSoundSync.TryNumber(fields[5], out float sy) ||
            !InteractableSoundSync.TryNumber(fields[6], out float sz))
            return;
        pose.SpriteOffset = new Vector3(x, y, z);
        pose.SpriteScale = new Vector3(sx, sy, sz);
        pose.SpriteAngle = angle;
        pose.HasSpriteTransform = true;
    }

    private static void AdvanceReplica(Replica replica)
    {
        var smoother = replica.MotionSmoother;
        if (smoother == null)
            return;
        if (replica.LastStamp < 0f)
            return;
        float renderTime = EnemyTimeline.RenderTime;
#if COOP_DEBUG_TOOLS
        _cadence.Samples++;
        if (renderTime > smoother.LatestSampleTime)
            _cadence.Starved++;
#endif
        VisualSnapshot? current = null;
        while (replica.Visuals.Count != 0 && replica.Visuals.Peek().Time <= renderTime)
            current = replica.Visuals.Dequeue();
        if (current.HasValue)
            ApplyReplicaPose(replica, current.Value);
        smoother.AdvanceTo(renderTime);
        if (replica.UsesReceivedSprite)
            replica.Clip.Render(replica.Renderer, renderTime);
    }

    private static void ClearReplicaMotion(Replica replica)
    {
        if (replica.MotionSmoother != null)
            replica.MotionSmoother.Stop();
        replica.Visuals.Clear();
        replica.UsesReceivedSprite = false;
        replica.PresentedOrder = 0;
        replica.LastStamp = -1f;
        replica.Clip.Stop();
    }

    private static void ApplyReplicaPose(Replica replica, VisualSnapshot pose)
    {
        if (pose.Order <= replica.PresentedOrder)
            return;
        replica.PresentedOrder = pose.Order;

        var renderer = replica.Renderer;
        var sprite = renderer != null && pose.Sprite.Length != 0 && pose.Sprite != "*"
            ? EnemyDeathVisuals.ResolveSprite(pose.Sprite) : null;
        // The sprite index can lag behind a newly loaded prefab. Only sample a
        // visible frame from the matching local controller, never a hidden pose.
        if (sprite == null && renderer != null && pose.Sprite.Length != 0 && pose.ClipKey != 0)
            sprite = replica.Clip.SampleLocal(replica.Animator, pose.ClipKey, pose.Phase);
        // The rendered frame and displacement already came from the same executor sample.
        replica.UsesReceivedSprite = sprite != null;
        bool native = replica.Clip.Anchor(sprite, pose.ClipKey, pose.Phase, pose.Rate, pose.Time);
#if COOP_DEBUG_TOOLS
        if (native) _cadence.NativePoses++;
#endif
        if (!replica.UsesReceivedSprite && (renderer == null || pose.Sprite.Length != 0) && pose.StateHash != 0)
            ApplyAnimatorSnapshot(replica, pose.StateHash, pose.Phase);
        if (replica.Animator != null)
            replica.Animator.enabled = false;
        if (renderer == null)
            return;

        if (sprite != null)
            renderer.sprite = sprite;
        renderer.flipX = pose.FlipX;
        renderer.flipY = pose.FlipY;
        renderer.enabled = pose.Sprite.Length != 0;
        SetSpriteAlpha(renderer, pose.Alpha / 255f);
        // Replica playback skips BellGhost.OnUpdate and GhostKnight's fade
        // callbacks. Both native paths enable the receiving collider above 0.5.
        if (replica.GhostHurtbox != null)
        {
            bool vulnerable = renderer.enabled && renderer.sprite != null && pose.Alpha > 127;
            if (replica.GhostHurtbox.enabled != vulnerable)
                replica.GhostHurtbox.enabled = vulnerable;
        }
        if (replica.Alcove != null)
            EnsureAlcoveVisible(replica);
        if (replica.Carrier != null)
        {
            EnsureCarrierVisible(replica);
            // A received sprite skips BellCarrierRunningBehaviour. Use the same
            // collider calls as its native enter/exit, without starting local AI.
            var barrier = replica.Carrier.BodyBarrier;
            if (barrier != null && barrier.BossBodyBarrierCollider != null && pose.StateHash != 0)
            {
                if (pose.StateHash == CarrierRunning)
                    barrier.DisableCollider();
                else
                    barrier.EnableCollider();
            }
        }
        if (pose.HasSpriteTransform && replica.Root != null && renderer.transform != replica.Root)
        {
            var visual = renderer.transform;
            visual.position = replica.Root.position + replica.Root.rotation * pose.SpriteOffset;
            visual.rotation = replica.Root.rotation * Quaternion.Euler(0f, 0f, pose.SpriteAngle);
            visual.localScale = pose.SpriteScale;
        }
    }

    private static void EnsureCarrierVisible(Replica replica)
    {
        var renderer = replica.Renderer;
        if (renderer == null || replica.Carrier == null || replica.Carrier.Dead ||
            !replica.Carrier.gameObject.activeInHierarchy || EnemyDeathVisuals.IsPresenting(replica.Carrier) ||
            IsEncounterEnemyDefeated(replica.Carrier))
            return;
        // Unlike the turret's empty Default state, BellHidden shows the bell.
        if (renderer.sprite == null)
            renderer.sprite = replica.Clip.SampleLocal(replica.Animator, CarrierHiddenClip, 0f);
        if (renderer.sprite != null && !renderer.enabled)
            renderer.enabled = true;
    }

    // EN11 and EV15 are solid wall fixtures. A blank motion sample must not
    // hide an active obstacle. Death uses the separate death-frame playback.
    private static void EnsureAlcoveVisible(Replica replica)
    {
        var alcove = replica.Alcove;
        var renderer = replica.Renderer;
        if (alcove == null || renderer == null || alcove.Dead || !alcove.gameObject.activeInHierarchy ||
            HiddenEnemies.Contains(alcove) || EnemyDeathVisuals.IsPresenting(alcove) ||
            IsEncounterEnemyDefeated(alcove))
            return;
        if (renderer.enabled && renderer.sprite != null && renderer.color.a > 0.01f)
            return;
        if (renderer.sprite == null)
            renderer.sprite = replica.OriginalSprite;
        if (renderer.sprite == null)
            return;
#if COOP_DEBUG_TOOLS
        if (!replica.LoggedAlcoveRepair)
        {
            replica.LoggedAlcoveRepair = true;
            ModLog.Info($"[CoopEnemyVisibility] room={Room} alcove={alcove.name} pose={replica.PresentedOrder} restored={renderer.sprite.name}");
        }
#endif
        renderer.enabled = true;
        if (renderer.color.a <= 0.01f)
            SetSpriteAlpha(renderer, 1f);
    }

    private static void SetSpriteAlpha(SpriteRenderer renderer, float alpha)
    {
        var tint = renderer.color;
        if (Mathf.Abs(tint.a - alpha) < 0.5f / 255f)
            return;
        tint.a = alpha;
        renderer.color = tint;
    }

    private static bool ApplyAnimatorSnapshot(Replica replica, int stateHash, float normalizedTime)
    {
        var animator = replica.Animator;
        if (animator == null || animator.runtimeAnimatorController == null || animator.layerCount == 0 ||
            float.IsNaN(normalizedTime) || float.IsInfinity(normalizedTime) || !animator.HasState(0, stateHash))
            return false;

        // Older or incomplete frames can still display the pose without advancing the local Animator.
        animator.fireEvents = false;
        animator.applyRootMotion = false;
        animator.speed = 0f;
        animator.enabled = true;
        animator.Play(stateHash, 0, normalizedTime);
        animator.Update(0f);
        animator.enabled = false;
        return true;
    }

    // These two native OnDisable handlers only call Fade(0, 0). Don't queue
    // that tween over the first received pose when we pause the replica.
    [HarmonyPatch]
    private static class PauseFadePatch
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(Gameplay.GameControllers.Enemies.BellGhost.Animator.BellGhostAnimatorInyector), "OnDisable");
            yield return AccessTools.DeclaredMethod(typeof(Gameplay.GameControllers.Enemies.PontiffHusk.Animator.PontiffHuskAnimatorInyector), "OnDisable");
        }

        private static EnemyAnimatorInyector _pausing;

        internal static void Pause(EnemyAnimatorInyector part)
        {
            var previous = _pausing;
            _pausing = part;
            try { part.enabled = false; }
            finally { _pausing = previous; }
        }

        private static bool Prefix(EnemyAnimatorInyector __instance) => !ReferenceEquals(_pausing, __instance);
    }

    private static void PauseGuestEnemy(Enemy enemy)
    {
        if (Replicas.ContainsKey(enemy))
            return;
        var renderer = enemy.SpriteRenderer;
        var ghostHurtbox = enemy is Gameplay.GameControllers.Enemies.BellGhost.BellGhost ||
            enemy is Gameplay.GameControllers.Enemies.GhostKnight.GhostKnight
            ? enemy.EntityDamageArea?.DamageAreaCollider : null;
        var replica = new Replica
        {
            Renderer = renderer,
            GhostHurtbox = ghostHurtbox,
            OriginalGhostHurtbox = ghostHurtbox != null && ghostHurtbox.enabled,
            Alcove = enemy as WallEnemy,
            Carrier = enemy as BellCarrier,
            OriginalCarrierBlock = enemy is BellCarrier carrier && carrier.BodyBarrier?.BossBodyBarrierCollider?.enabled == true,
            OriginalSprite = renderer != null ? renderer.sprite : null,
            OriginalVisibility = renderer != null && renderer.enabled,
            OriginalAlpha = renderer != null ? renderer.color.a : 1f,
            OriginalSpritePosition = renderer != null ? renderer.transform.localPosition : Vector3.zero,
            OriginalSpriteRotation = renderer != null ? renderer.transform.localRotation : Quaternion.identity,
            OriginalSpriteScale = renderer != null ? renderer.transform.localScale : Vector3.one,
            Root = enemy.transform,
            Animator = enemy.Animator,
            OriginalAnimatorEnabled = enemy.Animator != null && enemy.Animator.enabled,
            OriginalAnimatorSpeed = enemy.Animator != null ? enemy.Animator.speed : 1f,
            OriginalAnimatorFireEvents = enemy.Animator != null && enemy.Animator.fireEvents,
            OriginalAnimatorRootMotion = enemy.Animator != null && enemy.Animator.applyRootMotion,
            MotionSmoother = enemy.GetComponent<RemoteTransformSmoother>() ?? enemy.gameObject.AddComponent<RemoteTransformSmoother>()
        };
        Replicas.Add(enemy, replica);
        replica.MotionSmoother.enabled = true;
        replica.MotionSmoother.SetManualUpdate(true);

        foreach (var tree in enemy.GetComponentsInChildren<BehaviourTreeOwner>(true))
            if (tree.isRunning)
            {
                tree.PauseBehaviour();
                replica.Trees.Add(tree);
            }
        foreach (var part in enemy.GetComponentsInChildren<Behaviour>(true))
        {
            // A late CreateEnemy runs before Start. Let the native sensor subscribe
            // before pausing AI so OnDestroy and a later handoff both have a sensor.
            if (part is WallEnemyBehaviour wallAI && wallAI.CollisionSensor == null)
                continue;
            if (part is Animator || part is EnemyBehaviour || part is StateMachine ||
                part is EnemyAnimatorInyector || part is MotionLerper || part == enemy.Controller)
                Pause(part);
        }
        foreach (var area in enemy.GetComponentsInChildren<AttackArea>(true))
            if (area.WeaponCollider != enemy.EntityDamageArea?.DamageAreaCollider)
                Pause(area.WeaponCollider);
        foreach (var body in enemy.GetComponentsInChildren<Rigidbody2D>(true))
            if (body.bodyType == RigidbodyType2D.Dynamic)
            {
                body.velocity = Vector2.zero;
                body.angularVelocity = 0f;
                body.bodyType = RigidbodyType2D.Kinematic;
                replica.Bodies.Add(body);
            }

        void Pause(Behaviour behaviour)
        {
            if (behaviour != null && behaviour.enabled)
            {
                replica.Paused.Add(behaviour);
                if (behaviour is EnemyAnimatorInyector inyector)
                    PauseFadePatch.Pause(inyector);
                else
                    behaviour.enabled = false;
            }
        }
    }

    // These OnStart implementations explicitly enable AI after Awake. A late
    // CreateEnemy can have been registered and paused in that interval.
    [HarmonyPatch]
    private static class PauseLateAi
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(BellCarrier), "OnStart");
            yield return AccessTools.DeclaredMethod(typeof(Gameplay.GameControllers.Enemies.RangedBoomerang.RangedBoomerang), "OnStart");
        }

        private static void Postfix(Enemy __instance)
        {
            if (!Replicas.TryGetValue(__instance, out var replica))
                return;
            var ai = __instance.GetComponentInChildren<EnemyBehaviour>(true);
            if (ai == null || !ai.enabled)
                return;
            if (!replica.Paused.Contains(ai))
                replica.Paused.Add(ai);
            ai.enabled = false;
        }
    }

    [HarmonyPatch(typeof(WallEnemyBehaviour), nameof(WallEnemyBehaviour.OnStart))]
    private static class PauseNewAlcove
    {
        private static void Postfix(WallEnemyBehaviour __instance)
        {
            var enemy = __instance.GetComponent<WallEnemy>();
            if (enemy == null || !__instance.enabled || !Replicas.TryGetValue(enemy, out var replica))
                return;
            replica.Paused.Add(__instance);
            __instance.enabled = false;
        }
    }

    private static void RestoreReplica(Replica replica)
    {
        if (replica.GhostHurtbox != null)
            replica.GhostHurtbox.enabled = replica.OriginalGhostHurtbox;
        if (replica.Carrier != null && replica.Carrier.BodyBarrier != null &&
            replica.Carrier.BodyBarrier.BossBodyBarrierCollider != null)
        {
            if (replica.OriginalCarrierBlock)
                replica.Carrier.BodyBarrier.EnableCollider();
            else
                replica.Carrier.BodyBarrier.DisableCollider();
        }
        if (replica.Renderer != null)
        {
            replica.Renderer.sprite = replica.OriginalSprite;
            replica.Renderer.enabled = replica.OriginalVisibility;
            SetSpriteAlpha(replica.Renderer, replica.OriginalAlpha);
            var visual = replica.Renderer.transform;
            if (visual != replica.Root)
            {
                visual.localPosition = replica.OriginalSpritePosition;
                visual.localRotation = replica.OriginalSpriteRotation;
                visual.localScale = replica.OriginalSpriteScale;
            }
        }
        if (replica.MotionSmoother != null)
            replica.MotionSmoother.Stop();
        foreach (var body in replica.Bodies)
            if (body != null)
                body.bodyType = RigidbodyType2D.Dynamic;
        foreach (var behaviour in replica.Paused)
            if (behaviour != null)
                behaviour.enabled = true;
        if (replica.Animator != null)
        {
            replica.Animator.speed = replica.OriginalAnimatorSpeed;
            replica.Animator.fireEvents = replica.OriginalAnimatorFireEvents;
            replica.Animator.applyRootMotion = replica.OriginalAnimatorRootMotion;
            replica.Animator.enabled = replica.OriginalAnimatorEnabled;
        }
        foreach (var tree in replica.Trees)
            if (tree != null && tree.isActiveAndEnabled && !tree.isRunning)
                tree.StartBehaviour();
    }

    internal static bool IsMirroredEnemy(Entity entity) =>
        Active && !Executor && entity is Enemy enemy && Keys.ContainsKey(enemy);

    internal static bool IsReplicatedProjectileOwner(Entity entity) =>
        IsMirroredEnemy(entity);

    internal static bool IsAuthoritativeEnemy(Entity entity) =>
        Active && Executor && entity is Enemy enemy && Keys.ContainsKey(enemy);

    internal static bool CanRecoverIdleAudio(Enemy enemy) =>
        !Active || (_roomReady && !IsMirroredEnemy(enemy));

    internal static bool TryGetEnemyKey(Enemy enemy, out string key) => Keys.TryGetValue(enemy, out key);

    internal static void ApplyProjectileLaunchAnimation(string key, int stateHash, float normalizedTime, long order)
    {
        if (Executor || !Enemies.TryGetValue(key, out var enemy) || enemy == null ||
            !Replicas.TryGetValue(enemy, out var replica) || replica.UsesReceivedSprite ||
            (replica.Renderer != null && !replica.Renderer.enabled) ||
            replica.PresentedOrder == 0 || order <= replica.PresentedOrder ||
            EnemyDeathVisuals.IsPresenting(enemy) || HiddenEnemies.Contains(enemy))
            return;
        if (ApplyAnimatorSnapshot(replica, stateHash, normalizedTime))
        {
            replica.PresentedOrder = order;
            replica.MotionSmoother?.AdvanceTo(EnemyTimeline.RenderTime);
        }
    }

    internal static Enemy FindRoomEnemy(string key) => Enemies.TryGetValue(key, out var enemy) ? enemy : null;

    internal static bool IsEncounterEnemyDefeated(string key) =>
        RoomLife.TryGetValue(key, out float life) && life <= 0f;

    internal static bool IsEncounterEnemyDefeated(Enemy enemy) =>
        enemy != null && Keys.TryGetValue(enemy, out string key) && IsEncounterEnemyDefeated(key);

    internal static bool RunsReplicaLocally(Entity entity) =>
        !_roomReady || !IsMirroredEnemy(entity);

    internal static void RelayPlayerHit(string target, Entity attacker, Hit hit)
    {
        if (attacker is Enemy enemy && Keys.TryGetValue(enemy, out string key))
            Main.Multiplayer.NetworkManager.SendBossPlayerDamage(target, Room, RoomDamageId(key), hit);
    }

    internal static void ApplyPlayerHit(string sender, string target, string scene, string id, Hit hit, bool swordImpact = false)
    {
        if (!Active || !_roomReady || target != Main.Multiplayer.PlayerName || scene != Room ||
            !Protocol.TryReadEnemyDamageId(id, out int version, out string key) || version != _roomVersion ||
            Core.Logic?.Penitent == null ||
            !(hit.DamageAmount > 0f) || float.IsInfinity(hit.DamageAmount) ||
            float.IsInfinity(hit.Force) || float.IsNaN(hit.Force))
            return;

        if (!Enemies.TryGetValue(key, out var enemy) || enemy == null)
        {
            if (sender != _authority || Executor)
                return;
            ResolveArenaEnemy(key);
            if (!Enemies.TryGetValue(key, out enemy) || enemy == null)
                return;
        }

        if (Executor)
        {
            var attacker = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(sender);
            if (attacker == null || attacker.IsDead || enemy.Dead || _applyingDamage ||
                !(enemy.EntityDamageArea is EnemyDamageArea area) || !area.isActiveAndEnabled)
                return;

            Vector3? previousPoint = SwordImpactSync.AudioPoint;
            if (swordImpact)
                SwordImpactSync.AudioPoint = SwordImpactSync.ImpactPoint(enemy);
            try
            {
                _applyingDamage = true;
                hit.AttackingEntity = attacker.gameObject;
                if (enemy is IDamageable nativeTarget)
                    nativeTarget.Damage(hit);
                else
                    area.TakeDamage(hit, false);
            }
            finally
            {
                _applyingDamage = false;
                SwordImpactSync.AudioPoint = previousPoint;
            }
            return;
        }
        if (sender != _authority)
            return;
        ApplyRemotePlayerDamage(enemy, hit);
    }

    private static void ApplyRemotePlayerDamage(Enemy enemy, Hit hit)
    {
        var player = Core.Logic?.Penitent;
        if (player == null)
            return;
        hit.AttackingEntity = enemy.gameObject;
        try
        {
            _applyingPlayerHit = true;
            player.Damage(hit);
        }
        finally
        {
            _applyingPlayerHit = false;
        }
    }

    internal static bool ShouldIgnoreLocalHit(Hit hit) =>
        Active && !Executor && !_applyingPlayerHit && hit.AttackingEntity != null &&
        IsMirroredEnemy((Entity)hit.AttackingEntity.GetComponentInParent<Enemy>() ??
            UniversalProjectileSync.GetHitOwner(hit.AttackingEntity));

    private static string RoomDamageId(string key) =>
        DamageIdPrefix + _roomVersion.ToString(CultureInfo.InvariantCulture) + ":" + key;

    internal static void SendRoomEvent(string payload, string scene = null) => TrySendRoomEvent(payload, scene);

    internal static bool TrySendRoomEvent(string payload, string scene = null)
    {
        if (!IsRoomSyncActive)
            return false;

        string message = EventPrefix + (scene ?? Room) + "/" +
            _roomVersion.ToString(CultureInfo.InvariantCulture) + "/" + payload;
        if (System.Text.Encoding.UTF8.GetByteCount(message) > byte.MaxValue)
            return false;

        Main.Multiplayer.NetworkManager.SendPlayerAudio(message);
        return true;
    }

    private static void Send(string action, string key, float amount, string scene = null) =>
        SendRoomEvent(action + "/" + key + "/" + amount.ToString("R", CultureInfo.InvariantCulture), scene);
}

[HarmonyPatch(typeof(Penitent), "GetPurge")]
internal static class EnemyNativeRewardPatch
{
    private static void Postfix(Penitent __instance, Enemy __0) =>
        EnemySync.ShareNativeReward(__0, __instance.IsOnExecution);
}

[HarmonyPatch(typeof(EnemyDamageArea), nameof(EnemyDamageArea.TakeDamage))]
internal static class GuestEnemyDamageAreaPatch
{
    private static bool Prefix(EnemyDamageArea __instance, Hit __0, out float __state)
    {
        __state = __instance.OwnerEntity?.CurrentLife ?? 0f;
        return !EnemySync.RelayEnemyHit(__instance, __0);
    }

    private static void Postfix(EnemyDamageArea __instance, Hit __0, float __state, bool __runOriginal)
    {
        if (__runOriginal && __instance.OwnerEntity is Enemy enemy && !enemy.Dead && enemy.CurrentLife < __state)
            EnemyTargeting.RecordHit(enemy, __0.AttackingEntity);
    }
}

[HarmonyPatch]
internal static class GuestEnemyEntityUpdatePatch
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.DeclaredMethod(typeof(Entity), "Update");
        yield return AccessTools.DeclaredMethod(typeof(Entity), "FixedUpdate");
    }

    private static bool Prefix(Entity __instance) => EnemySync.RunsReplicaLocally(__instance);
}

[HarmonyPatch(typeof(EnemySpawnPoint), nameof(EnemySpawnPoint.CreateEnemy))]
internal static class EnemyNativeSpawnPatch
{
    private static void Prefix(EnemySpawnPoint __instance, out Enemy __state) => __state = __instance.SpawnedEnemy;

    private static void Postfix(EnemySpawnPoint __instance, Enemy __state) =>
        EnemySync.RegisterSpawn(__instance, newlyCreated: __instance.SpawnedEnemy != __state);
}
