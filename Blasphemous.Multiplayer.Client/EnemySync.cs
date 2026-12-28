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
using Gameplay.GameControllers.Enemies.Framework.IA;
using Gameplay.GameControllers.Enemies.Framework.Damage;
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
    private static readonly Dictionary<string, float> RoomLife = new();
    private static readonly HashSet<string> ConfirmedEnemies = new();
    private static readonly HashSet<Enemy> HiddenEnemies = new();
    private static readonly Dictionary<Enemy, float> GuestLife = new();
    private static readonly Dictionary<Enemy, Vector3> RemotePositions = new();
    private static readonly Dictionary<Enemy, Replica> Replicas = new();
    private static readonly HashSet<string> ReceivedRewards = new();
    private static readonly HashSet<Enemy> RewardedEnemies = new();
    private static readonly HashSet<string> ConsumedInSession = new();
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
    private static float _nextRefresh, _nextMotion, _nextEffectFrames, _nextTargeting;
    private static int _rewardSequence, _roomVersion, _initializeSpawnsAfterFrame;
    private static long _receivedEventOrder;
    private static bool _roomReady, _snapshotReceived, _resetRoom, _spawnsReconciled, _applyingDamage, _applyingPlayerHit;

    private sealed class Replica
    {
        internal readonly List<Behaviour> Paused = new();
        internal readonly List<BehaviourTreeOwner> Trees = new();
        internal readonly List<Rigidbody2D> Bodies = new();
        internal SpriteRenderer Renderer;
        internal Sprite OriginalSprite;
        internal bool OriginalVisibility, UsesReceivedSprite;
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
        internal float Phase;
        internal int StateHash;
        internal Vector3 SpriteOffset, SpriteScale;
        internal float SpriteAngle;
        internal bool HasSpriteTransform;
        internal long Order;
        internal string Sprite;
        internal bool FlipX;
        internal bool FlipY;
    }

    internal static bool HasAuthoritativeTargets => Active && Executor;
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
        Enemies.Clear();
        Keys.Clear();
        Spawners.Clear();
        NewRoomSpawns.Clear();
        RoomLife.Clear();
        ConfirmedEnemies.Clear();
        EnemyDeathVisuals.ClearDeaths();
        EnemyProjectileSync.Clear();
        ExpositoWurmSync.Clear();
        BurntFaceSync.ClearMotion();
        ThreeAnguishesSync.ClearMotion();
        EnemyTrapSync.Clear();
        RewardedEnemies.Clear();
        _nextRefresh = 0f;
        _nextMotion = 0f;
        _nextEffectFrames = 0f;
        _nextTargeting = 0f;
    }

    internal static void OnPeerEnteredRoom(string playerName)
    {
        WorldMovementSync.OnPeerEnteredRoom(playerName);
        if (HasAuthoritativeTargets)
            _nextRefresh = 0f;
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
                    original.Key.CurrentLife = original.Value;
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
            CaptureRoomEnemies(refreshTargets: refreshTargets);
            EnemyProjectileSync.SendFrames();
            EnemyDeathVisuals.SendFrames();
        }
        else if (!Executor)
        {
            ApplyPendingMotions();
            EnemyDeathVisuals.CompleteExpired(HideReplicatedEnemy);
            foreach (var remote in RemotePositions)
                if (remote.Key != null && remote.Key.gameObject.activeInHierarchy && !EnemyDeathVisuals.IsPresenting(remote.Key) &&
                    Replicas.TryGetValue(remote.Key, out var replica))
                    AdvanceReplica(replica);
            EnemyProjectileSync.UpdateGuest();
        }

        if (Executor && Time.unscaledTime >= _nextEffectFrames)
        {
            _nextEffectFrames = Time.unscaledTime + 1f / 30f;
            EnemyProjectileSync.SendNativeEffectFrames();
        }

        if (Executor)
            EnemyProjectileSync.SendImpactFrames();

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

            float life = enemy.Dead || HiddenEnemies.Contains(enemy) ? 0f : Mathf.Max(0f, enemy.CurrentLife);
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

    private static void RefreshEnemies()
    {
        foreach (var spawn in Object.FindObjectsOfType<EnemySpawnPoint>())
            RegisterSpawn(spawn);
    }

    private static bool IsRoomSpawn(EnemySpawnPoint spawn) =>
        BreakableSyncManager.IsRoomLayer(Room, spawn.gameObject.scene.name) &&
        ((!spawn.SpawnOnArena && !spawn.EnemySpawnDisabled &&
          spawn.GetComponent<CherubCaptorSpawnConfigurator>() == null) || IsScriptedWaveSpawn(spawn));

    private static bool IsScriptedWaveSpawn(EnemySpawnPoint spawn) =>
        SpecialEncounterSync.IsAmbushSpawn(spawn) || WorldEventSync.IsWaveSpawn(spawn);

    internal static void RegisterSpawn(EnemySpawnPoint spawn, bool newlyCreated = false)
    {
        Enemy enemy = spawn.SpawnedEnemy;
        if (!Active || Core.LevelManager?.InsideChangeLevel != false || string.IsNullOrEmpty(Room) ||
            !IsRoomSpawn(spawn) || enemy == null || Keys.ContainsKey(enemy) ||
            Main.Multiplayer.BossSyncManager.IsCurrentBoss(enemy))
            return;

        string key = SpawnKey(spawn.transform);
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
            EnemyDeathVisuals.EndReplica(previous);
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
        Enemies[key] = enemy;
        Keys[enemy] = key;
        if (spawn != null)
            Spawners[key] = spawn;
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
                    enemy.CurrentLife = life;
            }
            else
                RoomLife[key] = enemy.Dead ? 0f : Mathf.Max(0f, enemy.CurrentLife);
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

    private static string SpawnKey(Transform point)
    {
        Vector3 position = point.position;
        string key = point.gameObject.scene.name + "@" + string.Format(CultureInfo.InvariantCulture,
            "{0:0.00},{1:0.00},{2:0.00}", position.x, position.y, position.z);
        for (Transform node = point; node != null; node = node.parent)
            key = node.name.Length.ToString(CultureInfo.InvariantCulture) + ":" + node.name + key;
        uint hash = 2166136261;
        foreach (char value in key)
            hash = unchecked((hash ^ value) * 16777619);
        return hash.ToString("x8", CultureInfo.InvariantCulture);
    }

    private static bool Prefix(Entity __instance, float amount, string __1, out float __state)
    {
        __state = __instance != null ? __instance.CurrentLife : 0f;
        if (!Active || Executor ||
            !(__instance is Enemy enemy) || !Keys.TryGetValue(enemy, out string key) ||
            !(amount > 0f) || float.IsInfinity(amount))
            return true;

        if (_roomReady && ConfirmedEnemies.Contains(key))
        {
            Send("hit", key, amount);
            if (!PenitentSkillVisualSync.InNativeSkillImpact && !string.IsNullOrEmpty(__1) && __1.Trim().Length != 0)
            {
                var point = enemy.transform.position;
                PlayerAudioSyncManager.PlayEnemySpatialKey(__1, point, eventPath: true);
                EnemyProjectileSync.SendSound(__1, point);
            }
        }
        return false;
    }

    private static void Postfix(Entity __instance, float __state)
    {
        if (Active && Executor && __instance is Enemy enemy && Keys.TryGetValue(enemy, out string key) &&
            enemy.CurrentLife < __state)
        {
            float life = Mathf.Max(0f, enemy.CurrentLife);
            RoomLife[key] = life;
            if (life == 0f)
                EnemyDeathVisuals.TrackDeath(key, enemy);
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
        if (!_roomReady || !ConfirmedEnemies.Contains(key) || EnemyDeathVisuals.IsPresenting(enemy))
            return true;
        if (hit.AttackingEntity == null || Core.Logic?.Penitent == null ||
            (hit.AttackingEntity.GetComponentInParent<Penitent>() != Core.Logic.Penitent &&
             !PenitentSkillVisualSync.IsLocalAttackEffect(hit.AttackingEntity)) ||
            !(hit.DamageAmount > 0f) || float.IsInfinity(hit.DamageAmount))
            return false;

        Main.Multiplayer.NetworkManager.SendBossPlayerDamage(_authority, Room, RoomDamageId(key), hit, SwordImpactSync.IsSwordAttack);
        return true;
    }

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
            if (!Executor && sender == _authority && (parts.Length == 10 || parts.Length == 11 ||
                    parts.Length == 13 || parts.Length == 14) &&
                (PendingMotions.Count < 512 || PendingMotions.ContainsKey(parts[2])))
                PendingMotions[parts[2]] = roomEvent;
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
            EnemyProjectileSync.ResetNativeEffects();
        Enabled = true;
        _roomVersion = version;
        _authority = sender;
        _roomReady = false;
        _snapshotReceived = false;
        _resetRoom |= reset;
        _spawnsReconciled = false;
        PendingRoomEvents.Clear();
        PendingMotions.Clear();
        foreach (var replica in Replicas.Values)
            ClearReplicaMotion(replica);
        EnemyTargeting.Clear();
        EnemyDeathVisuals.ClearDeaths();
        EnemyProjectileSync.Clear();
        ExpositoWurmSync.Clear();
        BurntFaceSync.ClearMotion();
        ThreeAnguishesSync.ClearMotion();
        EnemyTrapSync.Clear(reset);
        _nextRefresh = 0f;
        _nextMotion = 0f;
        _nextEffectFrames = 0f;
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
        ModLog.Info($"[CoopEnemy] scene={Room} roomVersion={_roomVersion} executor={_authority}");
    }

    private static void ReopenMissingRoomSpawns()
    {
        foreach (var spawn in Object.FindObjectsOfType<EnemySpawnPoint>())
        {
            if (!IsRoomSpawn(spawn))
                continue;

            var enemy = spawn.SpawnedEnemy;
            if (enemy != null && (!enemy.Dead || Main.Multiplayer.BossSyncManager.IsCurrentBoss(enemy)))
                continue;
            string key = SpawnKey(spawn.transform);
            bool hasSharedLife = RoomLife.TryGetValue(key, out float life);
            if (!hasSharedLife && IsScriptedWaveSpawn(spawn))
                continue;
            if (hasSharedLife && life <= 0f)
                continue;
            if (!hasSharedLife && (spawn.Consumed || enemy != null) && !ConsumedInSession.Contains(key))
                continue;

            if (enemy != null)
            {
                if (spawn.HasEnemySpawned)
                    ReleaseDeadSpawn?.Invoke(spawn, null);
                EnemyShadowVisibility.Hide(enemy);
                enemy.gameObject.SetActive(false);
                Object.Destroy(enemy.gameObject);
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
                ModLog.Info($"[CoopEnemy] Restored spawn {key} in {Room}, roomVersion={_roomVersion}");
        }
    }

    [HarmonyPatch(typeof(EnemySpawner), nameof(EnemySpawner.AddConsumedSpawner))]
    private static class RecordConsumedSpawnPatch
    {
        private static void Prefix(EnemySpawnPoint __0)
        {
            if (__0 != null && IsAuthoritativeEnemy(__0.SpawnedEnemy))
                ConsumedInSession.Add(SpawnKey(__0.transform));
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
        foreach (var entry in Spawners)
        {
            var spawn = entry.Value;
            if (spawn == null || !Enemies.TryGetValue(entry.Key, out var enemy) ||
                enemy == null || spawn.SpawnedEnemy != enemy)
                continue;
            bool sharedDeath = RoomLife.TryGetValue(entry.Key, out float life) && life <= 0f;
            if (!enemy.Dead && !sharedDeath && !HiddenEnemies.Contains(enemy) && !EnemyDeathVisuals.IsPresenting(enemy) &&
                !WorldEventSync.IsUnfinishedWaveSpawn(spawn))
                continue;
            // Dispose the actor so its spawner can rebuild it for the next attempt.
            ReleaseDeadSpawn?.Invoke(spawn, null);
            EnemyShadowVisibility.Hide(enemy);
            enemy.gameObject.SetActive(false);
            Object.Destroy(enemy.gameObject);
        }
        ReleaseGuestState(keepEnemyState: true);
        HiddenEnemies.Clear();
        GuestLife.Clear();
        ClearActors();
        Core.Logic?.EnemySpawner?.RespawnDeadEnemies();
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
            EnemyProjectileSync.ReceiveSound(sender, parts);
        else
            EnemyLoopAudioSync.Receive(sender, parts);
    }

    private static void ApplyRoomEvent(RoomEvent message)
    {
        string sender = message.Sender;
        string[] parts = message.Parts;
        switch (parts[1])
        {
            case "shot-claim":
                if (Executor && sender != _authority && Protocol.TryReadProjectileContact(parts, 2, out int sample,
                    out float contactX, out float contactY))
                    EnemyProjectileSync.ReceiveClaim(sender, parts[2], sample, new Vector2(contactX, contactY));
                return;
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
                PenitentParticleSync.Receive(player, PenitentParticleSync.Prefix +
                    (fastParticles ? "fast/" : string.Empty) +
                    string.Join("/", parts, start, parts.Length - start));
            }
            return;
        }
        if (!Executor && _authority == sender && EnemyProjectileSync.Receive(sender, parts, message.Order))
            return;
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

        if (!Executor && sender == _authority && parts[1] == "life")
        {
            RoomLife[parts[2]] = amount;
            ConfirmedEnemies.Add(parts[2]);
        }
        if (!Enemies.TryGetValue(parts[2], out var enemy) || enemy == null)
        {
            RefreshEnemies();
            if (!Enemies.TryGetValue(parts[2], out enemy) || enemy == null)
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
            EnemyShadowVisibility.Hide(enemy);
            if (!enemy.Dead && enemy.gameObject.activeSelf)
            {
                if (GuestLife.ContainsKey(enemy))
                {
                    RemotePositions.Remove(enemy);
                    if (Replicas.TryGetValue(enemy, out var replica))
                        ClearReplicaMotion(replica);
                    PauseGuestEnemy(enemy);
                    EnemyDeathVisuals.TrackReplica(enemy);
                }
                else
                    HideReplicatedEnemy(enemy);
            }
        }
        else if (!enemy.Dead)
        {
            PauseGuestEnemy(enemy);
            if (!GuestLife.ContainsKey(enemy))
                GuestLife.Add(enemy, enemy.CurrentLife);
            EnemyDeathVisuals.EndReplica(enemy);
            enemy.CurrentLife = amount;
            if (HiddenEnemies.Remove(enemy))
                enemy.gameObject.SetActive(true);
            var replica = Replicas[enemy];
            if (replica.PresentedOrder == 0 && replica.Renderer != null)
                replica.Renderer.enabled = false;
        }
    }

    private static void HideReplicatedEnemy(Enemy enemy)
    {
        if (enemy != null)
        {
            HiddenEnemies.Add(enemy);
            EnemyShadowVisibility.Hide(enemy);
            enemy.gameObject.SetActive(false);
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

    private static void SendMotion(string key, Enemy enemy, string scene)
    {
        var root = enemy.transform;
        Vector3 position = root.position;
        Vector3 rotation = root.eulerAngles;
        var renderer = enemy.SpriteRenderer;
        string sprite = renderer != null && renderer.enabled ? EnemyDeathVisuals.EncodeSprite(renderer.sprite) : string.Empty;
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
        int stateHash = 0;
        float normalizedTime = 0f, animatorSpeed = 0f;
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
                animatorSpeed = animator.speed;
            }
        }
        string payload = "motion/" + key + "/" + string.Format(CultureInfo.InvariantCulture,
            "{0:0.###}/{1:0.###}/{2:0.###}/{3:0.##}/{4}/{5}/", position.x, position.y, position.z, rotation.z,
            renderer != null && renderer.flipX ? 1 : 0, renderer != null && renderer.flipY ? 1 : 0);
        string animatorPose = stateHash != 0
            ? string.Format(CultureInfo.InvariantCulture, "/{0}/{1:R}/{2:R}", stateHash, normalizedTime, animatorSpeed)
            : string.Empty;
        string prefix = EventPrefix + (scene ?? Room) + "/" + _roomVersion.ToString(CultureInfo.InvariantCulture) + "/" + payload;
        int remaining = byte.MaxValue - System.Text.Encoding.UTF8.GetByteCount(prefix);
        if (sprite.Length > remaining)
            sprite = "*";
        if (sprite.Length + spriteTransform.Length > remaining)
            spriteTransform = string.Empty;
        if (sprite.Length + spriteTransform.Length + animatorPose.Length > remaining)
            animatorPose = string.Empty;
        SendRoomEvent(payload + sprite + animatorPose + spriteTransform, scene);
    }

    private static void ApplyPendingMotions()
    {
        // Only seed each actor with the newest frame received during loading or a packet burst.
        foreach (var motion in PendingMotions)
        {
            if (!Enemies.TryGetValue(motion.Key, out var enemy) || enemy == null ||
                (Time.frameCount < _initializeSpawnsAfterFrame && NewRoomSpawns.Contains(enemy)))
                continue;
            if (!enemy.gameObject.activeSelf && !enemy.Dead && !HiddenEnemies.Contains(enemy) &&
                !EnemyDeathVisuals.IsPresenting(enemy) && Spawners.TryGetValue(motion.Key, out var spawn) && spawn != null && IsScriptedWaveSpawn(spawn))
                enemy.gameObject.SetActive(true);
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

        Vector3 point = new Vector3(x, y, z);
        RemotePositions[enemy] = point;
        Quaternion rotation = Quaternion.Euler(0f, 0f, angle);
        var replica = Replicas[enemy];
        bool started = replica.MotionSmoother.SetSnapshotTarget(point, rotation, enemy.transform.localScale,
            localPosition: false, sampleInterval: SnapshotInterval,
            interpolationDelay: RemoteTransformSmoother.MaxInterpolationDelay, snapDistance: 6f, extrapolate: false);

        var pose = new VisualSnapshot
        {
            Time = replica.MotionSmoother.LatestSampleTime,
            Order = message.Order,
            Sprite = parts[9],
            FlipX = parts[7] == "1",
            FlipY = parts[8] == "1"
        };
        if (parts.Length >= 13 &&
            (!int.TryParse(parts[10], NumberStyles.Integer, CultureInfo.InvariantCulture, out pose.StateHash) ||
             !InteractableSoundSync.TryNumber(parts[11], out pose.Phase)))
            pose.StateHash = 0;
        if (parts.Length == 11 || parts.Length == 14)
            ReadSpriteTransform(parts[parts.Length - 1], ref pose);
        if (started)
        {
            replica.Visuals.Clear();
            ApplyReplicaPose(replica, pose);
            replica.MotionSmoother.Advance();
        }
        replica.Visuals.Enqueue(pose);
        if (replica.Visuals.Count > 12)
            replica.Visuals.Dequeue();
    }

    private static void ReadSpriteTransform(string value, ref VisualSnapshot pose)
    {
        string[] fields = value.Split(',');
        if (fields.Length != 7 ||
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
        float renderTime = smoother.RenderTime;
        VisualSnapshot? current = null;
        while (replica.Visuals.Count != 0 && replica.Visuals.Peek().Time <= renderTime)
            current = replica.Visuals.Dequeue();
        if (current.HasValue)
            ApplyReplicaPose(replica, current.Value);
        smoother.AdvanceTo(renderTime);
    }

    private static void ClearReplicaMotion(Replica replica)
    {
        if (replica.MotionSmoother != null)
            replica.MotionSmoother.Stop();
        replica.Visuals.Clear();
        replica.UsesReceivedSprite = false;
        replica.PresentedOrder = 0;
    }

    private static void ApplyReplicaPose(Replica replica, VisualSnapshot pose)
    {
        if (pose.Order <= replica.PresentedOrder)
            return;
        replica.PresentedOrder = pose.Order;

        var renderer = replica.Renderer;
        var sprite = renderer != null && pose.Sprite.Length != 0 && pose.Sprite != "*"
            ? EnemyDeathVisuals.ResolveSprite(pose.Sprite) : null;
        // The rendered frame and displacement already came from the same executor sample.
        replica.UsesReceivedSprite = sprite != null;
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
        if (pose.HasSpriteTransform && replica.Root != null && renderer.transform != replica.Root)
        {
            var visual = renderer.transform;
            visual.position = replica.Root.position + replica.Root.rotation * pose.SpriteOffset;
            visual.rotation = replica.Root.rotation * Quaternion.Euler(0f, 0f, pose.SpriteAngle);
            visual.localScale = pose.SpriteScale;
        }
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

    private static void PauseGuestEnemy(Enemy enemy)
    {
        if (Replicas.ContainsKey(enemy))
            return;
        var renderer = enemy.SpriteRenderer;
        var replica = new Replica
        {
            Renderer = renderer,
            OriginalSprite = renderer != null ? renderer.sprite : null,
            OriginalVisibility = renderer != null && renderer.enabled,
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
            if (part is Animator || part is EnemyBehaviour || part is StateMachine ||
                part is EnemyAnimatorInyector || part is MotionLerper || part == enemy.Controller)
                Pause(part);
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
                behaviour.enabled = false;
            }
        }
    }

    private static void RestoreReplica(Replica replica)
    {
        if (replica.Renderer != null)
        {
            replica.Renderer.sprite = replica.OriginalSprite;
            replica.Renderer.enabled = replica.OriginalVisibility;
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
            replica.MotionSmoother?.Advance();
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
            return;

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
            EnemyProjectileSync.GetHitOwner(hit.AttackingEntity));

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
