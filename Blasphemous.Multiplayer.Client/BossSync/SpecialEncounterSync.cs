using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Common;
using Framework.FrameworkCore.Attributes.Logic;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.EcclesiaBros.Perpetua;
using Gameplay.GameControllers.Bosses.ElderBrother;
using Gameplay.GameControllers.Bosses.Quirce.Attack;
using Gameplay.GameControllers.Camera;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Entities.Audio;
using Gameplay.GameControllers.Enemies.Framework.Damage;
using Gameplay.GameControllers.Penitent;
using HarmonyLib;
using System.Reflection;
using System.Reflection.Emit;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using Tools.Level.Actionables;
using Tools.Level.Layout;
using Tools.PlayMaker.Action;
using Tools.Playmaker2.Action;
using Tools.Playmaker2.Condition;
using Tools.Playmaker2.Events;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Blasphemous.Multiplayer.Client.BossSync;

internal static class SpecialEncounterSync
{
    private const string PerpetvaActor = "enc-perpetva";
    private const string LeftActor = "enc-elder-left";
    private const string RightActor = "enc-elder-right";
    private const string PerpetvaStart = "Set parameter";
    private const string BrothersStart = "StartCombat";
    private const string AmbushStart = "Close Gates and call elevator";
    private const string OpenFirstGate = "Open Gate 1";
    private const string AmbushWon = "SET FLAG and WAIT";
    private const string PerpetvaWon = "Grant AC38";
    private const string PerpetvaLost = "Penitent died (SET FLAG)";
    private const string PerpetvaBreakRock = "Break rock";
    private const string BrothersWon = "SET FLAG";

    private static readonly AccessTools.FieldRef<PerpetuaBehaviour, Collider2D> PerpetvaCollider =
        AccessTools.FieldRefAccess<PerpetuaBehaviour, Collider2D>("collider");
    private static readonly AccessTools.FieldRef<PerpetuaFightSpawner, Perpetua> SpawnedPerpetva =
        AccessTools.FieldRefAccess<PerpetuaFightSpawner, Perpetua>("perpetua");
    private static readonly System.Reflection.MethodInfo LoadPerpetva =
        AccessTools.DeclaredMethod(typeof(PerpetuaFightSpawner), "LoadPerpetua");
    private static readonly System.Reflection.MethodInfo WaitPerpetva =
        AccessTools.DeclaredMethod(typeof(PerpetuaBehaviour), "StartWaitingPeriod");
    private static readonly System.Reflection.MethodInfo WaitBrother =
        AccessTools.DeclaredMethod(typeof(ElderBrotherBehaviour), "StartWaitingPeriod");
    private static readonly MethodInfo OpenGate = AccessTools.DeclaredMethod(typeof(Gate), "Open");
    private static readonly MethodInfo ActivateStandby =
        AccessTools.DeclaredMethod(typeof(EnableStandByEnemies), "SetActiveStandByEnemies");

    private sealed class Arena
    {
        internal RoomEncounterKind Kind;
        internal PlayMakerFSM Machine;
        internal string Start;
        internal string Wait;
        internal string Won;
        internal GameObject Barrier;
        internal PerpetuaFightSpawner PerpetvaSpawner;
        internal CameraNumericBoundaries PerpetvaCamera;
        internal ElderBrotherBehaviour Left, Right;
        internal EnableStandByEnemies WaveAction;
        internal Coroutine WaveRoutine;
        internal readonly HashSet<EnemySpawnPoint> Wave = new();
        internal readonly HashSet<Enemy> ReportedDeaths = new();
        internal readonly Dictionary<Gate, bool> InitialGates = new();
    }

    private static Arena _arena;
    private static byte _phase, _applied;
    private static FsmState _replaying;
    private static bool _startRequested, _waitSent, _catchingUp, _snapshotPhase, _needsTakeover, _playingLightning;
    private static BossSyncManager.ArenaReadiness _readiness;
    private static int _actorsReadyAfterFrame;
    private static float _nextRequest;
    private static PerpetuaBehaviour _perpetva;
    private struct LightningCue
    {
        internal Vector2 Point;
        internal float Stamp, Arrival;
    }

    private static readonly Queue<LightningCue> PendingLightning = new();

    internal static bool AmbushFinished => RoomEncounter.IsFinished(_phase);

    internal static bool IsWaiting => _phase == RoomEncounter.Waiting && (_startRequested || _readiness != null);

    internal static void ClearRoom()
    {
        BossReadiness.ClearSpecial();
        _arena = null;
        _phase = _applied = RoomEncounter.Waiting;
        _replaying = null;
        _startRequested = _waitSent = _catchingUp = _snapshotPhase = _needsTakeover = _playingLightning = false;
        _readiness = null;
        _perpetva = null;
        _nextRequest = 0f;
        _actorsReadyAfterFrame = 0;
        PendingLightning.Clear();
    }

    internal static void ResetAttempt()
    {
        if (RoomEncounter.IsFinished(_phase))
            return;
        BossReadiness.ClearSpecial();
        if (_applied != RoomEncounter.Waiting && _arena?.Machine != null)
        {
            StopWave(_arena);
            if (_arena.Barrier != null)
                _arena.Barrier.SetActive(false);
            foreach (var gate in _arena.InitialGates)
                if (gate.Key != null)
                    OpenGate.Invoke(gate.Key, new object[] { gate.Value, false, true });

            if (_arena.Kind == RoomEncounterKind.Perpetva)
            {
                var owner = _arena.PerpetvaSpawner;
                if (owner != null && SpawnedPerpetva(owner) != null)
                {
                    var old = SpawnedPerpetva(owner).gameObject;
                    old.SetActive(false);
                    Object.Destroy(old);
                    LoadPerpetva.Invoke(owner, null);
                }
                EndPerpetvaPresentation(_arena);
            }
            else if (_arena.Kind == RoomEncounterKind.ElderBrothers)
            {
                // The native cleanup also removes the additional camera target.
                _arena.Machine.Fsm.SetState("Remove boundaries and remove camera influence");
            }
            _arena.Machine.Fsm.SetState(_arena.Wait);
        }
        ClearRoom();
    }

    internal static void ReceivePhase(string[] parts, bool snapshot)
    {
        if (parts.Length != 3 || !byte.TryParse(parts[2], out byte phase) ||
            phase <= _phase || RoomEncounter.IsFinished(_phase))
            return;

        var kind = RoomEncounter.Find(parts[0]);
        if (!RoomEncounter.CanAdvance(kind, _phase, phase) &&
            (!snapshot || !IsSnapshotPhase(kind, phase)))
            return;
        _phase = phase;
        _snapshotPhase = snapshot;
        _startRequested = false;
        _readiness = null;
    }

    private static bool IsSnapshotPhase(RoomEncounterKind kind, byte phase) =>
        kind != RoomEncounterKind.None &&
        (phase == RoomEncounter.Won ||
         (phase == RoomEncounter.LayoutChanged &&
            (kind == RoomEncounterKind.PrisonAmbush || kind == RoomEncounterKind.Perpetva)) ||
         (phase == RoomEncounter.Lost && kind == RoomEncounterKind.Perpetva));

    internal static void RequestStart(string sender)
    {
        if (_phase != RoomEncounter.Waiting || _readiness != null)
            return;
        string room = Core.LevelManager?.currentLevel?.LevelName;
        var status = Main.Multiplayer.OtherPlayerManager.FindConnectedPlayer(sender);
        if (status == null || status.Team != Main.Multiplayer.PlayerTeam || status.IsWatchingOtherRoom ||
            status.CurrentScene != room || Main.Multiplayer.WorldResetManager.IsTeammateDead(sender))
            return;

        var player = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(sender);
        if (player != null && !player.IsDead && FindArena(room) is Arena arena)
            SetEntrance(arena, player.transform.position);
    }

    internal static void Update(string room)
    {
        var arena = FindArena(room);
        if (arena == null)
            return;
        UpdatePartyGather(room, arena);

        Apply(room);
        if (arena.Kind == RoomEncounterKind.PrisonAmbush && _applied == RoomEncounter.LayoutChanged &&
            EnemySync.IsEncounterExecutor && EnemySync.IsRoomSyncActive)
            WorldEventSync.ReportReplicatedDeaths(arena.Machine, arena.Wave, arena.ReportedDeaths);

        if (_needsTakeover && _applied != RoomEncounter.Waiting && !RoomEncounter.IsFinished(_applied) &&
            EnemySync.IsEncounterExecutor && Time.frameCount >= _actorsReadyAfterFrame)
            ResumeActors(arena);

        if (_perpetva != null && _perpetva.gameObject.activeInHierarchy && !EnemySync.IsEncounterExecutor &&
            Time.frameCount >= _actorsReadyAfterFrame)
        {
            // Start can run a frame after the scripted activation and resets this collider.
            if (PerpetvaCollider(_perpetva) is Collider2D collider && collider != null)
                collider.enabled = true;
            while (PendingLightning.Count != 0)
            {
                var next = PendingLightning.Peek();
                if (EnemyTimeline.Ready && EnemyTimeline.RenderTime < next.Stamp &&
                    Time.unscaledTime - next.Arrival < 0.18f) break;
                PlayLightning(_perpetva, PendingLightning.Dequeue().Point);
            }
        }
    }

    internal static void ReceiveWait(string[] parts)
    {
        if (_phase != RoomEncounter.Waiting || parts.Length != 4 ||
            !InteractableSoundSync.TryNumber(parts[2], out float x) ||
            !InteractableSoundSync.TryNumber(parts[3], out float y) ||
            FindArena(parts[0]) is not Arena arena)
            return;

        if (_readiness == null || !EnemySync.IsEncounterExecutor)
            SetEntrance(arena, new Vector2(x, y));
        _waitSent = true;
    }

    private static void SetEntrance(Arena arena, Vector2 point)
    {
        _readiness = new BossSyncManager.ArenaReadiness { Entrance = point };
        if (arena.Kind == RoomEncounterKind.PrisonAmbush)
        {
            _readiness.RequiredTrigger = arena.Machine.GetComponent<BoxCollider2D>();
            WorldEventSync.SetGateBounds(_readiness, arena.InitialGates.Keys);
            if (_readiness.GatherArea.HasValue)
                return;
        }
        foreach (var trigger in arena.Machine.GetComponents<Collider2D>())
        {
            if (!trigger.enabled || !trigger.isTrigger ||
                (!trigger.OverlapPoint(point) && !trigger.OverlapPoint(point + Vector2.up * 0.55f)))
                continue;
            _readiness.NativeArea = trigger;
            break;
        }
    }

    private static void UpdatePartyGather(string room, Arena arena)
    {
        if (_phase != RoomEncounter.Waiting)
            return;

        bool executor = EnemySync.IsEncounterExecutor;
        if (executor && _readiness == null && _startRequested && Core.Logic?.Penitent != null)
            SetEntrance(arena, Core.Logic.Penitent.transform.position);

        if (executor && _readiness != null && !_waitSent)
        {
            Vector2 entrance = _readiness.Entrance;
            _waitSent = EnemySync.TrySendRoomEvent(string.Format(CultureInfo.InvariantCulture,
                RoomEncounter.WaitMessage + "/{0:0.###}/{1:0.###}", entrance.x, entrance.y));
        }

        bool ready = executor && _waitSent && _readiness != null && CanStart(arena) &&
            BossSyncManager.PartyIsAtArena(room, _readiness);
        if (executor && _readiness != null && _readiness.ReadySince >= 0f &&
            !BossReadiness.CheckSpecialEntrance()) ready = false;
        if (Time.unscaledTime < _nextRequest ||
            (!ready && (executor || !_startRequested || _waitSent)))
            return;

        _nextRequest = Time.unscaledTime + 0.4f;
        EnemySync.SendRoomEvent(ready ? RoomEncounter.StateMessage + "/" + RoomEncounter.Started :
            RoomEncounter.RequestMessage + "/1");
    }

    internal static void Apply(string room)
    {
        if (_phase == _applied)
            return;
        var arena = FindArena(room);
        if (arena == null)
            return;

        byte previous = _applied;
        if (RoomEncounter.IsFinished(_phase))
        {
            _applied = _phase;
            ApplyFinish(arena, previous);
        }
        else
        {
            if (previous == RoomEncounter.Waiting)
            {
                if (!CanStart(arena))
                    return;
                _applied = RoomEncounter.Started;
                _catchingUp = _snapshotPhase && (EnemySync.IsEncounterExecutor || _phase == RoomEncounter.LayoutChanged);
                try
                {
                    bool hasLivingWave = false;
                    if (arena.Kind == RoomEncounterKind.PrisonAmbush)
                    {
                        foreach (var spawn in arena.Wave)
                        {
                            EnemySync.PrepareArenaEnemy(spawn);
                            if (spawn != null && spawn.SpawnedEnemy != null && !spawn.SpawnedEnemy.Dead &&
                                !EnemySync.IsEncounterEnemyDefeated(spawn.SpawnedEnemy))
                                hasLivingWave = true;
                        }
                    }
                    Replay(arena, arena.Start);
                    if (hasLivingWave && arena.WaveAction != null && (!_snapshotPhase || EnemySync.IsEncounterExecutor) &&
                        ActivateStandby.Invoke(arena.WaveAction, null) is IEnumerator routine)
                        arena.WaveRoutine = arena.Machine.StartCoroutine(routine);
                }
                finally
                {
                    _catchingUp = false;
                }
            }
            if (_phase == RoomEncounter.LayoutChanged)
            {
                if (arena.Kind == RoomEncounterKind.Perpetva && (_perpetva == null || !arena.Barrier.activeSelf))
                    return;
                _applied = _phase;
                _catchingUp = _snapshotPhase;
                try
                {
                    Replay(arena, arena.Kind == RoomEncounterKind.PrisonAmbush ? OpenFirstGate : PerpetvaBreakRock);
                }
                finally
                {
                    _catchingUp = false;
                    _snapshotPhase = false;
                }
            }
        }
        ModLog.Info($"[CoopEncounter] room={room} fsm={arena.Machine.FsmName} phase={_applied}");
    }

    private static void ApplyFinish(Arena arena, byte previous)
    {
        if (arena.Kind == RoomEncounterKind.Perpetva)
        {
            PendingLightning.Clear();
            if (_phase == RoomEncounter.Won)
            {
                // The game owns the bead, achievement, tree and input unlock.
                foreach (var bead in Core.InventoryManager.GetRosaryBeadOwned())
                    if (bead.id == "RB13")
                    {
                        Core.Events.SetFlag("BROTHERS_EVENTPERPETVA_COMPLETED", true, false);
                        Core.Events.SetFlag("BROTHERS_PERPETUA_DEFEATED", true, false);
                        Replay(arena, "Return control and set camera boundaries");
                        return;
                    }
                Replay(arena, arena.Won);
            }
            else
            {
                if (_perpetva != null)
                    _perpetva.gameObject.SetActive(false);
                EndPerpetvaPresentation(arena);
                Replay(arena, PerpetvaLost);
            }
            return;
        }

        if (arena.Kind == RoomEncounterKind.ElderBrothers)
        {
            if (previous != RoomEncounter.Waiting)
                Replay(arena, arena.Won);
            else
            {
                Core.Events.SetFlag("D09Z01S01_BROSDEAD", true, false);
                Replay(arena, "Remove Bros");
            }
            return;
        }

        StopWave(arena);
        if (previous != RoomEncounter.Waiting)
            Replay(arena, arena.Won);
        else
        {
            Core.Events.SetFlag("D09Z01S08_AMBUSHOVER", true, false);
            Replay(arena, "Switch doors");
            foreach (var spawn in arena.Wave)
                if (spawn != null && spawn.SpawnedEnemy != null)
                    spawn.SpawnedEnemy.gameObject.SetActive(false);
        }
    }

    private static void StopWave(Arena arena)
    {
        if (arena.WaveRoutine == null)
            return;
        arena.Machine.StopCoroutine(arena.WaveRoutine);
        arena.WaveRoutine = null;
    }

    private static void EndPerpetvaPresentation(Arena arena)
    {
        if (arena.Barrier != null)
            arena.Barrier.SetActive(false);
        arena.PerpetvaCamera?.SetBoundaries();
        arena.PerpetvaSpawner?.GetComponent<MiniBossMusic>()?.StopEvent();
        Core.Audio?.Ambient?.SetSceneParam("BossActive", 0f);
    }

    private static void Replay(Arena arena, string name)
    {
        var fsm = arena.Machine.Fsm;
        var previous = _replaying;
        _replaying = fsm.GetState(name);
        try
        {
            if (_replaying != null && fsm.ActiveState != _replaying)
                fsm.SwitchState(_replaying);
        }
        finally
        {
            _replaying = previous;
        }
    }

    private static bool CanStart(Arena arena)
    {
        string state = arena.Machine.Fsm.ActiveStateName;
        if (state != arena.Wait && state != "Is penitent? 2" && state != "Is Penitent?")
            return false;
        return arena.Kind != RoomEncounterKind.Perpetva ||
            (arena.PerpetvaSpawner != null && SpawnedPerpetva(arena.PerpetvaSpawner) != null);
    }

    private static Arena FindArena(string room)
    {
        if (_arena?.Machine != null)
            return _arena;
        var kind = RoomEncounter.Find(room);
        if (kind == RoomEncounterKind.None)
            return null;

        foreach (var machine in Object.FindObjectsOfType<PlayMakerFSM>())
            if (BreakableSyncManager.IsRoomLayer(room, machine.gameObject.scene.name) &&
                TryBind(machine, kind, out var arena))
                return _arena = arena;
        return null;
    }

    private static bool TryBind(PlayMakerFSM machine, RoomEncounterKind kind, out Arena arena)
    {
        arena = null;
        if (machine == null || machine.Fsm == null)
            return false;
        var result = new Arena { Kind = kind, Machine = machine };
        var fsm = machine.Fsm;
        switch (kind)
        {
            case RoomEncounterKind.Perpetva when machine.FsmName == "PERPETUA FIGHT":
                result.Start = PerpetvaStart;
                result.Wait = "Wait for player";
                result.Won = PerpetvaWon;
                result.PerpetvaSpawner = machine.GetComponent<PerpetuaFightSpawner>();
                result.Barrier = FindSolidBarrier(fsm, "Spawn Perpetva and change boundaries");
                var restore = fsm.GetState("Return control and set camera boundaries");
                if (restore?.Actions != null)
                    foreach (var action in restore.Actions)
                        if (action is CallMethod call && call.behaviour?.Value is CameraNumericBoundaries camera)
                            result.PerpetvaCamera = camera;
                if (result.PerpetvaSpawner == null || result.Barrier == null)
                    return false;
                break;
            case RoomEncounterKind.ElderBrothers when machine.FsmName == "ElderBrosCombatWallTrigger":
                result.Start = BrothersStart;
                result.Wait = "Wait for player to trigger";
                result.Won = BrothersWon;
                result.Barrier = FindSolidBarrier(fsm, BrothersStart);
                foreach (var action in fsm.GetState(BrothersStart)?.Actions ?? new FsmStateAction[0])
                    if (action is CallMethod call && call.behaviour?.Value is ElderBrotherBehaviour brother)
                    {
                        if (brother.name == "ElderBrotherWallLeft")
                            result.Left = brother;
                        else if (brother.name == "ElderBrotherWallRight")
                            result.Right = brother;
                    }
                if (result.Barrier == null || result.Left == null || result.Right == null)
                    return false;
                break;
            case RoomEncounterKind.PrisonAmbush when machine.FsmName == "AmbushScript":
                result.Start = AmbushStart;
                result.Wait = "Wait for player";
                result.Won = AmbushWon;
                foreach (var action in fsm.GetState(AmbushStart)?.Actions ?? new FsmStateAction[0])
                    if (action is ActionableActivation use && use.target?.Value != null &&
                        use.target.Value.GetComponent<Gate>() is Gate gate && gate != null &&
                        Array.Exists(gate.GetComponentsInChildren<Collider2D>(true), collider => !collider.isTrigger))
                        result.InitialGates[gate] = gate.IsOpenOrActivated();

                foreach (var action in fsm.GetState("Spawn Lionhead")?.Actions ?? new FsmStateAction[0])
                    if (action is EnableStandByEnemies enable && enable.EnemySpawnPoint?.Values != null)
                    {
                        result.WaveAction = enable;
                        foreach (var value in enable.EnemySpawnPoint.Values)
                            if (value is GameObject point && point.GetComponentInChildren<EnemySpawnPoint>() is EnemySpawnPoint spawn)
                                result.Wave.Add(spawn);
                    }
                if (result.InitialGates.Count < 2 || result.Wave.Count == 0)
                    return false;
                break;
            default:
                return false;
        }

        if (fsm.GetState(result.Start) == null || fsm.GetState(result.Wait) == null ||
            fsm.GetState(result.Won) == null)
            return false;
        arena = result;
        return true;
    }

    private static GameObject FindSolidBarrier(Fsm fsm, string state)
    {
        foreach (var action in fsm.GetState(state)?.Actions ?? new FsmStateAction[0])
            if (action is ActivateGameObject activate && activate.activate?.Value == true)
            {
                var target = fsm.GetOwnerDefaultTarget(activate.gameObject);
                if (target != null && Array.Exists(target.GetComponentsInChildren<Collider2D>(true),
                        collider => collider.enabled && !collider.isTrigger))
                    return target;
            }
        return null;
    }

    internal static bool IsAmbushSpawn(EnemySpawnPoint spawn)
    {
        string room = Core.LevelManager?.currentLevel?.LevelName;
        return RoomEncounter.Find(room) == RoomEncounterKind.PrisonAmbush &&
            FindArena(room)?.Wave.Contains(spawn) == true;
    }

    private static Arena ForFsm(Fsm fsm, bool includeLoading = false)
    {
        if (!(includeLoading ? EnemySync.CanSyncEncounterSetup : EnemySync.CanSyncEncounters) ||
            fsm?.Owner is not PlayMakerFSM machine)
            return null;
        string room = Core.LevelManager?.currentLevel?.LevelName;
        var kind = RoomEncounter.Find(room);
        if (kind == RoomEncounterKind.None || !BreakableSyncManager.IsRoomLayer(room, machine.gameObject.scene.name))
            return null;

        if (_arena?.Machine != null)
            return _arena.Machine == machine ? _arena : null;
        return TryBind(machine, kind, out var arena) ? _arena = arena : null;
    }

    private static bool Publish(Arena arena, byte phase)
    {
        if (!RoomEncounter.CanAdvance(arena.Kind, _phase, phase) ||
            !EnemySync.TrySendRoomEvent(RoomEncounter.StateMessage + "/" + phase))
            return false;

        _phase = _applied = phase;
        _startRequested = false;
        ModLog.Info($"[CoopEncounter] room={Core.LevelManager.currentLevel.LevelName} fsm={arena.Machine.FsmName} phase={phase}");
        return true;
    }

    private static void ResumeActors(Arena arena)
    {
        _needsTakeover = false;
        if (_perpetva != null && !EnemySync.IsEncounterEnemyDefeated(PerpetvaActor))
        {
            var collider = PerpetvaCollider(_perpetva);
            if (collider != null)
                collider.enabled = true;
            _perpetva.StartBehaviour();
            WaitPerpetva.Invoke(_perpetva, new object[] { 0.5f });
        }

        if (arena.Kind != RoomEncounterKind.ElderBrothers)
            return;
        int dead = 0;
        ResumeBrother(arena.Left, LeftActor);
        ResumeBrother(arena.Right, RightActor);
        var count = arena.Machine.Fsm.Variables.FindFsmInt("BrothersDeadcount");
        if (count != null)
            count.Value = dead;
        if (dead == 2)
            arena.Machine.Fsm.SetState(arena.Won);

        void ResumeBrother(ElderBrotherBehaviour brother, string key)
        {
            if (EnemySync.IsEncounterEnemyDefeated(key))
                dead++;
            else if (brother != null && brother.gameObject.activeInHierarchy)
            {
                brother.StartBehaviour();
                WaitBrother.Invoke(brother, new object[] { 0.5f });
            }
        }
    }

    [HarmonyPatch(typeof(Fsm), nameof(Fsm.SwitchState))]
    private static class SharedTransitions
    {
        private static bool Prefix(Fsm __instance, FsmState __0, ref FsmState ___switchToState)
        {
            if (__0 == null || __0 == _replaying)
                return true;
            var arena = ForFsm(__instance);
            if (arena == null)
                return true;

            byte phase = RoomEncounter.Waiting;
            if (__0.Name == arena.Start)
                phase = RoomEncounter.Started;
            else if ((arena.Kind == RoomEncounterKind.PrisonAmbush && __0.Name == OpenFirstGate) ||
                     (arena.Kind == RoomEncounterKind.Perpetva && __0.Name == PerpetvaBreakRock))
                phase = RoomEncounter.LayoutChanged;
            else if (__0.Name == arena.Won)
                phase = RoomEncounter.Won;
            else if (arena.Kind == RoomEncounterKind.Perpetva && __0.Name == PerpetvaLost)
                phase = RoomEncounter.Lost;
            if (phase == RoomEncounter.Waiting)
                return true;

            if (phase == RoomEncounter.Started)
            {
                if (_phase == RoomEncounter.Waiting)
                {
                    _startRequested = true;
                    if (EnemySync.IsEncounterExecutor && _readiness == null && Core.Logic?.Penitent != null)
                        SetEntrance(arena, Core.Logic.Penitent.transform.position);
                }
            }
            else if (EnemySync.IsEncounterExecutor && EnemySync.IsRoomSyncActive && Publish(arena, phase))
                return true;

            // A blocked state must be removed from PlayMaker's synchronous transition queue.
            if (___switchToState == __0)
                ___switchToState = null;
            return false;
        }
    }

    [HarmonyPatch(typeof(Tools.Playmaker.Action.AudioOneShot), "OnEnter")]
    private static class LateRockSound
    {
        private static bool Prefix(Tools.Playmaker.Action.AudioOneShot __instance)
        {
            if (!_catchingUp || __instance.State?.Name != PerpetvaBreakRock || ForFsm(__instance.Fsm)?.Kind != RoomEncounterKind.Perpetva)
                return true;

            __instance.Finish();
            return false;
        }
    }

    [HarmonyPatch(typeof(EntityDead), "Dead")]
    private static class SharedDeath
    {
        private static bool Prefix(EntityDead __instance, Entity __0)
        {
            var arena = ForFsm(__instance.Fsm);
            if (arena == null)
                return true;
            if (!EnemySync.IsEncounterExecutor || !EnemySync.IsRoomSyncActive)
                return false;
            if (__0 is Penitent)
                return !HasLivingTeammate();
            return arena.Kind switch
            {
                RoomEncounterKind.Perpetva => __0 == _perpetva?.Perpetua,
                RoomEncounterKind.ElderBrothers => __0 == arena.Left?.ElderBrother || __0 == arena.Right?.ElderBrother,
                _ => __0 is Enemy enemy && IsWaveActor(arena, enemy)
            };
        }
    }

    private static bool HasLivingTeammate()
    {
        foreach (var player in Main.Multiplayer.OtherPlayerManager.AllActivePlayers)
            if (player != null && player.Team == Main.Multiplayer.PlayerTeam && !player.IsDead)
                return true;
        return false;
    }

    private static bool IsScriptedActor(Enemy enemy) => enemy != null &&
        (enemy == _perpetva?.Perpetua || enemy == _arena?.Left?.ElderBrother || enemy == _arena?.Right?.ElderBrother);

    [HarmonyPatch]
    private static class ScriptedDamage
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(Perpetua), nameof(Perpetua.Damage), new[] { typeof(Hit) });
            yield return AccessTools.DeclaredMethod(typeof(ElderBrother), nameof(ElderBrother.Damage), new[] { typeof(Hit) });
        }

        private static bool Prefix(Enemy __instance, Hit __0)
        {
            if (!IsScriptedActor(__instance) || !EnemySync.IsMirroredEnemy(__instance))
                return true;
            if (__instance.EntityDamageArea is EnemyDamageArea area)
                EnemySync.RelayEnemyHit(area, __0);
            return false;
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var current = AccessTools.PropertyGetter(typeof(VariableAttribute), nameof(VariableAttribute.Current));
            var shared = AccessTools.DeclaredMethod(typeof(ScriptedDamage), nameof(PartyLife));
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(current))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instruction);
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = shared;
                }
                yield return instruction;
            }
        }

        private static float PartyLife(VariableAttribute localLife, Enemy actor)
        {
            float current = localLife.Current;
            return current <= 0f && IsScriptedActor(actor) && EnemySync.IsAuthoritativeEnemy(actor) &&
                HasLivingTeammate() ? 1f : current;
        }
    }

    private static bool IsWaveActor(Arena arena, Enemy enemy)
    {
        foreach (var spawn in arena.Wave)
            if (spawn != null && spawn.SpawnedEnemy == enemy)
                return true;
        return false;
    }

    [HarmonyPatch(typeof(IsEntityDead), nameof(IsEntityDead.OnEnter))]
    private static class SharedWaveDeath
    {
        private static bool Prefix(IsEntityDead __instance)
        {
            if (ForFsm(__instance.Fsm)?.Kind != RoomEncounterKind.PrisonAmbush ||
                !EnemySync.IsEncounterExecutor || __instance.entity?.Value == null ||
                !EnemySync.IsEncounterEnemyDefeated(__instance.entity.Value.GetComponent<Enemy>()))
                return true;

            __instance.Fsm.Event(__instance.onSuccess);
            __instance.Finish();
            return false;
        }
    }

    [HarmonyPatch(typeof(BossSpawnedAreaAttack), nameof(BossSpawnedAreaAttack.SetOwner))]
    private static class SharedSummons
    {
        private static void Postfix(BossSpawnedAreaAttack __instance, Entity __0)
        {
            if (__0 is Enemy enemy && IsScriptedActor(enemy) && EnemySync.IsAuthoritativeEnemy(enemy))
                UniversalProjectileSync.ObserveNativeEffect(enemy, __instance.gameObject, null, fastParticles: true, immediate: true);
        }
    }

    [HarmonyPatch(typeof(PerpetuaBehaviour), nameof(PerpetuaBehaviour.InitIntro))]
    private static class SharedPerpetvaIntro
    {
        private static bool Prefix(PerpetuaBehaviour __instance)
        {
            var arena = _arena;
            if (!EnemySync.CanSyncEncounters || arena?.Kind != RoomEncounterKind.Perpetva ||
                _applied != RoomEncounter.Started || arena.PerpetvaSpawner == null ||
                SpawnedPerpetva(arena.PerpetvaSpawner) != __instance.Perpetua)
                return true;

            _perpetva = __instance;
            _actorsReadyAfterFrame = Time.frameCount + 2;
            EnemySync.RegisterEncounterEnemy(__instance.Perpetua, PerpetvaActor);
            if (EnemySync.IsEncounterExecutor && !_catchingUp)
                return true;
            _needsTakeover = true;
            return false;
        }
    }

    [HarmonyPatch(typeof(ElderBrotherBehaviour), nameof(ElderBrotherBehaviour.IntroJump))]
    private static class SharedBrotherIntro
    {
        private static bool Prefix(ElderBrotherBehaviour __instance)
        {
            var arena = _arena;
            if (!EnemySync.CanSyncEncounters || arena?.Kind != RoomEncounterKind.ElderBrothers ||
                _applied != RoomEncounter.Started || (__instance != arena.Left && __instance != arena.Right))
                return true;

            EnemySync.RegisterEncounterEnemy(__instance.ElderBrother, __instance == arena.Left ? LeftActor : RightActor);
            if (EnemySync.IsEncounterExecutor && !_catchingUp)
                return true;
            _needsTakeover = true;
            return false;
        }
    }

    [HarmonyPatch(typeof(EnableStandByEnemies), nameof(EnableStandByEnemies.OnEnter))]
    private static class DeferredAmbushWave
    {
        private static bool Prefix(EnableStandByEnemies __instance)
        {
            if (ForFsm(__instance.Fsm, includeLoading: true)?.WaveAction != __instance)
                return true;

            // Preparation can run while the room loads. The shared start activates the wave.
            __instance.Finish();
            return false;
        }
    }

    [HarmonyPatch(typeof(ActionableActivation), nameof(ActionableActivation.OnEnter))]
    private static class SharedAmbushAction
    {
        private static bool Prefix(ActionableActivation __instance)
        {
            var arena = ForFsm(__instance.Fsm);
            if (arena?.Kind != RoomEncounterKind.PrisonAmbush || __instance.target?.Value == null)
                return true;

            string state = __instance.State.Name;
            if (state != AmbushStart && state != OpenFirstGate && state != "Open gate")
                return true;
            if (__instance.target.Value.GetComponent<Gate>() is Gate gate && gate != null)
            {
                bool open = state != AmbushStart;
                if (gate.IsOpenOrActivated() != open)
                    OpenGate.Invoke(gate, new object[] { open, !_catchingUp, _catchingUp });
            }
            else if (EnemySync.IsEncounterExecutor && !_catchingUp)
                return true;

            __instance.Finish();
            return false;
        }
    }

    [HarmonyPatch(typeof(PerpetuaBehaviour), "LaunchLightningSpear")]
    private static class SharedLightning
    {
        private static void Prefix(PerpetuaBehaviour __instance, Vector3 __0)
        {
            if (__instance != _perpetva || !EnemySync.IsAuthoritativeEnemy(__instance.Perpetua))
                return;
            BossPlayback.SendRoomEffect(string.Format(CultureInfo.InvariantCulture,
                RoomEncounter.LightningMessage + "/{0:0.###}/{1:0.###}", __0.x, __0.y));
        }
    }

    internal static void ReceiveLightning(string[] parts)
    {
        if (parts.Length != 4) return;
        if (!BossPlayback.TakeStamp(ref parts[3], out float stamp)) stamp = 0f;
        if (RoomEncounter.Find(parts[0]) == RoomEncounterKind.Perpetva &&
            _phase != RoomEncounter.Waiting && !RoomEncounter.IsFinished(_phase) && PendingLightning.Count < 32 &&
            InteractableSoundSync.TryNumber(parts[2], out float x) && InteractableSoundSync.TryNumber(parts[3], out float y))
            PendingLightning.Enqueue(new LightningCue
            {
                Point = new Vector2(x, y), Stamp = stamp, Arrival = Time.unscaledTime
            });
    }

    private static void PlayLightning(PerpetuaBehaviour actor, Vector2 point)
    {
        var attack = actor.instantProjectileAttack;
        if (attack == null)
            return;
        _playingLightning = true;
        try
        {
            attack.Shoot(point + Vector2.up * 16f, Vector2.down);
        }
        finally
        {
            _playingLightning = false;
        }
    }

    [HarmonyPatch(typeof(BossInstantProjectileAttack), "DamageArea")]
    private static class ReplicaLightningDamage
    {
        private static bool Prefix(BossInstantProjectileAttack __instance) =>
            !_playingLightning || __instance != _perpetva?.instantProjectileAttack;
    }
}
