using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.BossSync;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Environment.MovingPlatforms;
using Gameplay.GameControllers.Penitent;
using HarmonyLib;
using HutongGames.PlayMaker;
using Tools.Level.Actionables;
using Tools.Level.Layout;
using Tools.PlayMaker.Action;
using Tools.Playmaker2.Action;
using Tools.Playmaker2.Condition;
using Tools.Playmaker2.Events;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Blasphemous.Multiplayer.Client;

internal static class WorldEventSync
{
    private sealed class Attempt
    {
        internal readonly WorldEvent Definition;
        internal PlayMakerFSM Machine;
        internal Transform Anchor;
        internal Gate CounterExit;
        internal readonly Dictionary<Gate, bool> Gates = new();
        internal readonly HashSet<EnemySpawnPoint> Wave = new();
        internal readonly HashSet<Enemy> ReportedDeaths = new();
        internal readonly HashSet<string> ConfessorsReady = new();
        internal BossSyncManager.ArenaReadiness Readiness;
        internal FsmState HeldFrom;
        internal bool Requested, Started, Completed;
        internal bool RestoreConfessorAfterFade, PendingFirstWave, HeldEnd;
        internal int WaveRevision, InitialWave;
        internal byte Phase, ConfessorSide, RequestedConfessorSide;
        internal float NextSend, FinishedAt, NextSideSend;

        internal Attempt(WorldEvent definition) => Definition = definition;
    }

    private static readonly Dictionary<string, Attempt> Attempts = new();
    private static readonly MethodInfo SetGate = AccessTools.DeclaredMethod(typeof(Gate), "Open");
    private static readonly MethodInfo ReportDeath = AccessTools.DeclaredMethod(typeof(EntityDead), "Dead");
    private static PlayMakerFSM _counter;
    private static readonly HashSet<EnemySpawnPoint> CounterActors = new();
    private static readonly HashSet<Enemy> CounterDeaths = new();
    private static FsmState _replaying;
    private static bool _releasingLocally;
    private static string Room => Core.LevelManager?.currentLevel?.LevelName;
    private static bool Connected => !_releasingLocally && EnemySync.Enabled &&
        Main.Multiplayer?.NetworkManager.IsConnected == true && Main.Multiplayer.SteamSessionManager.IsInLobby &&
        !Main.Multiplayer.SpectatorCameraManager.IsViewingOtherRoom;

    internal static bool IsWaiting
    {
        get
        {
            if (!Connected) return false;
            foreach (var attempt in Attempts.Values)
                if (attempt.Phase == WorldEvent.Waiting && (attempt.Requested || attempt.Readiness != null) &&
                    attempt.Machine != null && ReadyToStart(attempt))
                    return true;
            return false;
        }
    }

    internal static void RegisterCounterActor(EnemySpawnPoint spawn) => CounterActors.Add(spawn);

    internal static void ClearRoom()
    {
        Attempts.Clear();
        _counter = null;
        CounterActors.Clear();
        CounterDeaths.Clear();
    }

    internal static void ReleaseHeldTransitions()
    {
        if (Core.LevelManager?.InsideChangeLevel != false)
            return;

        _releasingLocally = true;
        try
        {
            foreach (var attempt in Attempts.Values)
            {
                if (attempt.Machine == null)
                    continue;
                if (attempt.RestoreConfessorAfterFade)
                    ReplayConfessorEnd(attempt);
                else if (attempt.PendingFirstWave)
                    Replay(attempt, "Activate Wave 1");
                else if (attempt.RequestedConfessorSide != 0)
                    Replay(attempt, attempt.RequestedConfessorSide == 1 ? "Activate Wave 6 (Left)" : "Activate Wave 6 (Right)");
                else if (attempt.HeldEnd)
                    Replay(attempt, attempt.Definition.End);
                else if (!attempt.Started && attempt.HeldFrom != null &&
                    attempt.Machine.Fsm.ActiveState == attempt.HeldFrom)
                {
                    bool resume = attempt.Definition.ResumeFlag != null && Core.Events.GetFlag(attempt.Definition.ResumeFlag);
                    Replay(attempt, resume ? attempt.Definition.Resume : attempt.Definition.Start);
                }
            }
        }
        finally
        {
            _releasingLocally = false;
        }
    }

    internal static void ResetAttempt()
    {
        CounterDeaths.Clear();
        foreach (var attempt in Attempts.Values)
        {
            if (attempt.Completed || attempt.Phase == WorldEvent.Finished || attempt.Machine == null)
                continue;

            bool entered = attempt.Started || attempt.Requested;
            if (attempt.Started && attempt.Definition.IsBell)
                Core.Input?.SetBlocker("block_bellpuzzle", false);
            attempt.WaveRevision++;
            attempt.Wave.Clear();
            attempt.ReportedDeaths.Clear();
            attempt.Phase = WorldEvent.Waiting;
            attempt.Started = attempt.Requested = false;
            attempt.ConfessorSide = attempt.RequestedConfessorSide = 0;
            attempt.RestoreConfessorAfterFade = attempt.PendingFirstWave = attempt.HeldEnd = false;
            attempt.ConfessorsReady.Clear();
            attempt.HeldFrom = null;
            if (attempt.Definition.IsConfessor && entered)
            {
                var nextWave = attempt.Machine.Fsm.Variables.FindFsmInt("NextWave");
                if (nextWave != null)
                    nextWave.Value = attempt.InitialWave;
                attempt.Requested = true;
            }
            attempt.Readiness = null;
            attempt.NextSend = 0f;
            foreach (var gate in attempt.Gates)
                SetGateOpen(gate.Key, gate.Value, silent: true);
            if (entered)
                Replay(attempt, attempt.Definition.Wait);
        }
    }

    internal static void Request(string sender, string[] fields)
    {
        if (fields.Length != 3 || WorldEvent.Find(Room, fields[2]) is not WorldEvent definition ||
            !Connected || !EnemySync.IsEncounterExecutor)
            return;

        var player = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(sender);
        if (player == null || player.IsDead || player.Team != Main.Multiplayer.PlayerTeam)
            return;

        var attempt = GetAttempt(definition);
        if (attempt.Phase == WorldEvent.Waiting && Bind(attempt) && ReadyToStart(attempt) &&
            BossSyncManager.IsAtArenaEntrance(CreateEntrance(attempt), player.transform.position, player.ArenaBody))
            PrepareReadiness(attempt);
    }

    internal static void Receive(string[] fields)
    {
        if (fields.Length != 4 || WorldEvent.Find(Room, fields[2]) is not WorldEvent definition ||
            !byte.TryParse(fields[3], out byte phase) || phase == WorldEvent.Waiting || phase > WorldEvent.Finished ||
            (phase == WorldEvent.Resumed && definition.Resume == null && !definition.IsConfessor))
            return;

        var attempt = GetAttempt(definition);
        if (phase <= attempt.Phase)
            return;
        attempt.Phase = phase;
        attempt.Requested = false;
        attempt.Readiness = null;
        attempt.NextSend = 0f;
        if (phase == WorldEvent.Finished)
            attempt.FinishedAt = Time.unscaledTime;

        ModLog.Info($"[CoopWorldEvent] {definition.Room}/{definition.Id} phase={phase}");
    }

    internal static void ReceiveConfessorReady(string sender, string[] fields)
    {
        if (fields.Length != 3 || fields[2] != "1" || !Connected ||
            !Attempts.TryGetValue("confessor", out var attempt) || attempt.Phase != WorldEvent.Started)
            return;

        var multiplayer = Main.Multiplayer;
        var player = multiplayer.OtherPlayerManager.FindConnectedPlayer(sender);
        if (player != null && player.Team == multiplayer.PlayerTeam &&
            player.CurrentScene == Room && !player.IsWatchingOtherRoom)
            attempt.ConfessorsReady.Add(sender);
    }

    internal static void ReceiveConfessorSide(string[] fields)
    {
        if (Room != WorldEvent.ConfessorSideRoom || fields.Length != 3 ||
            !byte.TryParse(fields[2], out byte side) || side < 1 || side > 2)
            return;
        var attempt = GetAttempt(WorldEvent.Find(Room, "confessor"));
        attempt.ConfessorSide = side;
        ModLog.Info($"[CoopWorldEvent] {Room}/confessor wave 6 side={side}");
    }

    internal static void Update()
    {
        if (Attempts.Count == 0 || !Connected)
            return;

        if (_counter != null && _counter.isActiveAndEnabled)
            ReportReplicatedDeaths(_counter, CounterActors, CounterDeaths);

        foreach (var attempt in new List<Attempt>(Attempts.Values))
        {
            if (!Bind(attempt))
                continue;
            var definition = attempt.Definition;
            if (attempt.Phase == WorldEvent.Waiting)
            {
                UpdateWaiting(attempt);
                continue;
            }

            if (definition.IsConfessor)
                UpdateConfessor(attempt);

            if (WorldEvent.IsRunning(attempt.Phase) && !attempt.Completed && EnemySync.IsEncounterExecutor &&
                definition.Flag != null && Core.Events.GetFlag(definition.Flag))
            {
                // The previous executor can leave after the native flag was saved but before its final phase was published.
                attempt.Completed = true;
                attempt.WaveRevision++;
                if (attempt.Started)
                    Replay(attempt, definition.End);
                else
                    RestoreCompleted(attempt);
            }

            if (WorldEvent.IsRunning(attempt.Phase) && !attempt.Started && !attempt.Completed)
            {
                if (!ReadyToStart(attempt))
                    continue;
                if (UsesNamedWaves(definition))
                    EnemySync.PrepareArenaStandby(definition);
                attempt.Started = true;
                string entry = attempt.Phase == WorldEvent.Resumed && definition.Resume != null ? definition.Resume : definition.Start;
                Replay(attempt, entry);
            }

            if (attempt.Started && !attempt.Completed && !definition.IsBell &&
                (!EnemySync.IsEncounterExecutor || UsesNamedWaves(definition)))
                ReportReplicatedDeaths(attempt.Machine, attempt.Wave, attempt.ReportedDeaths);

            if (attempt.Phase == WorldEvent.Finished && !attempt.Completed)
            {
                if (attempt.Started && Time.unscaledTime - attempt.FinishedAt < 1f)
                    continue; // Let the local native wave or presentation finish first.
                attempt.Completed = true;
                attempt.HeldEnd = false;
                attempt.WaveRevision++;
                if (definition.CounterExitGate != null)
                    SetGateOpen(attempt.CounterExit, open: true, silent: true);
                else if (definition.IsConfessor)
                    FinishConfessor(attempt);
                else if (attempt.Started)
                    Replay(attempt, definition.End);
                else
                    RestoreCompleted(attempt);
            }
            else if (WorldEvent.IsRunning(attempt.Phase) && attempt.Completed &&
                EnemySync.IsEncounterExecutor && Time.unscaledTime >= attempt.NextSend)
                Send(attempt, WorldEvent.Finished);
        }
    }

    private static void UpdateConfessor(Attempt attempt)
    {
        if (attempt.RestoreConfessorAfterFade)
        {
            attempt.RestoreConfessorAfterFade = false;
            ReplayConfessorEnd(attempt);
            return;
        }

        if (attempt.Completed)
            return;
        if (attempt.PendingFirstWave)
        {
            UpdateFirstConfessorWave(attempt);
            return;
        }
        if (attempt.RequestedConfessorSide == 0)
            return;
        if (attempt.ConfessorSide != 0)
        {
            attempt.RequestedConfessorSide = 0;
            Replay(attempt, attempt.ConfessorSide == 1 ? "Activate Wave 6 (Left)" : "Activate Wave 6 (Right)");
        }
        else if (EnemySync.IsEncounterExecutor && Time.unscaledTime >= attempt.NextSideSend)
        {
            attempt.NextSideSend = Time.unscaledTime + 0.45f;
            EnemySync.TrySendRoomEvent(WorldEvent.ConfessorSideMessage + "/" + attempt.RequestedConfessorSide);
        }
    }

    private static void UpdateFirstConfessorWave(Attempt attempt)
    {
        if (attempt.Phase == WorldEvent.Resumed)
        {
            attempt.PendingFirstWave = false;
            Replay(attempt, "Activate Wave 1");
            return;
        }
        if (attempt.Phase != WorldEvent.Started || Time.unscaledTime < attempt.NextSend)
            return;

        if (!EnemySync.IsEncounterExecutor)
        {
            attempt.NextSend = Time.unscaledTime + 0.45f;
            EnemySync.TrySendRoomEvent(WorldEvent.ConfessorReadyMessage + "/1");
            return;
        }

        var multiplayer = Main.Multiplayer;
        foreach (var player in multiplayer.OtherPlayerManager.AllConnectedPlayers)
        {
            if (player == null || player.Team != multiplayer.PlayerTeam ||
                multiplayer.WorldResetManager.IsTeammateDead(player.Name))
                continue;
            if (player.CurrentScene != Room || player.IsWatchingOtherRoom || !attempt.ConfessorsReady.Contains(player.Name))
                return;
        }
        Send(attempt, WorldEvent.Resumed);
    }

    private static void FinishConfessor(Attempt attempt)
    {
        if (attempt.Started)
            ReplayConfessorEnd(attempt);
        else
        {
            attempt.Started = true;
            Replay(attempt, attempt.Definition.Start);
        }
    }

    private static void ReplayConfessorEnd(Attempt attempt)
    {
        if (attempt.Definition.Room == WorldEvent.ConfessorSideRoom)
        {
            // This room disables its traps before advancing beyond the sixth wave.
            var nextWave = attempt.Machine.Fsm.Variables.FindFsmInt("NextWave");
            if (nextWave != null)
                nextWave.Value = 6;
        }
        Replay(attempt, attempt.Definition.Quiet ?? attempt.Definition.End);
    }

    private static void UpdateWaiting(Attempt attempt)
    {
        if ((!attempt.Requested && attempt.Readiness == null) || Time.unscaledTime < attempt.NextSend ||
            !ReadyToStart(attempt))
            return;

        if (EnemySync.IsEncounterExecutor)
        {
            PrepareReadiness(attempt);
            if (!BossSyncManager.PartyIsAtArena(Room, attempt.Readiness))
                return;
            bool resume = attempt.Definition.ResumeFlag != null && Core.Events.GetFlag(attempt.Definition.ResumeFlag);
            Send(attempt, resume ? WorldEvent.Resumed : WorldEvent.Started);
        }
        else if (attempt.Requested)
        {
            attempt.NextSend = Time.unscaledTime + 0.45f;
            EnemySync.TrySendRoomEvent(WorldEvent.RequestMessage + "/" + attempt.Definition.Id);
        }
    }

    private static void Send(Attempt attempt, byte phase)
    {
        attempt.NextSend = Time.unscaledTime + 0.45f;
        EnemySync.TrySendRoomEvent(WorldEvent.StateMessage + "/" + attempt.Definition.Id + "/" + phase);
    }

    private static Attempt GetAttempt(WorldEvent definition)
    {
        if (!Attempts.TryGetValue(definition.Id, out var attempt))
            Attempts.Add(definition.Id, attempt = new Attempt(definition));
        return attempt;
    }

    private static bool Bind(Attempt attempt)
    {
        if (attempt.Machine != null && attempt.Machine.isActiveAndEnabled)
            return true;
        var definition = attempt.Definition;
        foreach (var machine in Object.FindObjectsOfType<PlayMakerFSM>())
        {
            if (machine.name == definition.ObjectName && machine.FsmName == definition.Machine &&
                BreakableSyncManager.IsRoomLayer(definition.Room, machine.gameObject.scene.name) && Bind(attempt, machine))
                return true;
        }
        return false;
    }

    private static bool Bind(Attempt attempt, PlayMakerFSM machine)
    {
        var definition = attempt.Definition;
        if (machine.Fsm?.GetState(definition.Start) == null ||
            (definition.End != null && machine.Fsm.GetState(definition.End) == null))
            return false;
        if (attempt.Machine == machine)
            return true;

        if (definition.CounterExitGate != null)
        {
            if (_counter == null)
                foreach (var candidate in Object.FindObjectsOfType<PlayMakerFSM>())
                    if (candidate.name == "DeadCount" && candidate.FsmName == "DeadCount" &&
                        candidate.gameObject.scene == machine.gameObject.scene)
                    {
                        _counter = candidate;
                        break;
                    }
            if (_counter == null)
                return false;
            foreach (var gate in Object.FindObjectsOfType<Gate>())
                if (gate.name == definition.CounterExitGate && gate.gameObject.scene == machine.gameObject.scene)
                {
                    attempt.CounterExit = gate;
                    break;
                }
            if (attempt.CounterExit == null)
                return false;
        }

        Transform anchor = machine.transform;
        if (definition.Anchor != null)
        {
            anchor = null;
            foreach (var collider in Resources.FindObjectsOfTypeAll<Collider2D>())
                if (collider != null && collider.name == definition.Anchor && collider.gameObject.scene.isLoaded &&
                    BreakableSyncManager.IsRoomLayer(definition.Room, collider.gameObject.scene.name))
                {
                    anchor = collider.transform;
                    break;
                }
            if (anchor == null)
                return false;
        }

        attempt.Machine = machine;
        attempt.Anchor = anchor;
        if (definition.IsConfessor)
            attempt.InitialWave = machine.Fsm.Variables.FindFsmInt("NextWave")?.Value ?? 1;
        attempt.Gates.Clear();
        CaptureGates(attempt, definition.Start);
        CaptureGates(attempt, definition.Resume);
        CaptureGates(attempt, definition.OpenGates);
        if (attempt.CounterExit != null)
            attempt.Gates[attempt.CounterExit] = attempt.CounterExit.IsOpenOrActivated();
        return true;
    }

    private static void CaptureGates(Attempt attempt, string state)
    {
        if (state == null)
            return;
        var actions = attempt.Machine.Fsm.GetState(state)?.Actions;
        if (actions == null)
            return;
        foreach (var action in actions)
            if (action is ActionableActivation activate && GetGate(activate) is Gate gate && gate != null)
                attempt.Gates[gate] = gate.IsOpenOrActivated();
    }

    private static Gate GetGate(ActionableActivation action) => action.target?.Value != null
        ? action.target.Value.GetComponent<Gate>() : null;

    private static void SetGateOpen(Gate gate, bool open, bool silent)
    {
        if (gate != null && gate.IsOpenOrActivated() != open)
            SetGate.Invoke(gate, new object[] { open, !silent, silent });
    }

    private static bool ReadyToStart(Attempt attempt)
    {
        var definition = attempt.Definition;
        var fsm = attempt.Machine.Fsm;
        if (definition.Flag != null && Core.Events.GetFlag(definition.Flag))
            return false;
        if (definition.IsBell && attempt.Phase == WorldEvent.Waiting &&
            (!Core.Events.GetFlag("BELL_PUZZLE1_ACTIVATED") || !Core.Events.GetFlag("BELL_PUZZLE2_ACTIVATED")))
            return false;
        return (attempt.HeldFrom != null && fsm.ActiveState == attempt.HeldFrom) ||
            fsm.ActiveStateName == definition.Wait;
    }

    private static void PrepareReadiness(Attempt attempt)
    {
        if (attempt.Readiness != null)
            return;

        attempt.Readiness = CreateEntrance(attempt);
    }

    private static BossSyncManager.ArenaReadiness CreateEntrance(Attempt attempt)
    {
        var trigger = attempt.Definition.IsBell ? null : attempt.Machine.GetComponent<Collider2D>();
        // D03Z03S05 uses a solid box with PlayMakerTriggerEnter2D. Its
        // bounds still describe the fight floor. Do not change its physics.
        bool gated = (UsesNamedWaves(attempt.Definition) && !attempt.Definition.IsElevator) ||
            attempt.CounterExit != null;
        var readiness = new BossSyncManager.ArenaReadiness
        {
            Entrance = attempt.Anchor.position,
            WholeRoom = attempt.Definition.GatherInRoom,
            RequiredTrigger = trigger != null && (trigger.isTrigger || (gated && trigger is BoxCollider2D))
                ? trigger : null
        };
        if (gated)
        {
            SetGateBounds(readiness, attempt.Gates.Keys);
            if (attempt.Definition.Id == "chest" && attempt.Gates.Count == 1 && trigger == null)
            {
                // D01Z04S07 starts by touching the chest. Extend the existing
                // gathering distance towards its only door, stopping inside it.
                foreach (var gate in attempt.Gates.Keys)
                {
                    if (gate == null)
                        break;
                    var chest = readiness.Entrance;
                    float x = gate.transform.position.x;
                    const float radius = BossSyncManager.ArenaGatherRadius;
                    if (x < chest.x - radius)
                        readiness.GatherArea = Rect.MinMaxRect(x + GateInset, chest.y - radius,
                            chest.x + radius, chest.y + radius);
                }
            }
        }
        return readiness;
    }

    private const float GateInset = 1.25f;

    // The native switch still requests combat. Only the gathering check uses
    // the walkable side of the gates, at the height of this FSM's trigger.
    internal static void SetGateBounds(BossSyncManager.ArenaReadiness readiness, IEnumerable<Gate> gates)
    {
        float left = float.PositiveInfinity, right = float.NegativeInfinity;
        foreach (var gate in gates)
        {
            if (gate == null)
                return;
            left = Mathf.Min(left, gate.transform.position.x);
            right = Mathf.Max(right, gate.transform.position.x);
        }
        if (left + GateInset < right - GateInset && readiness.EntranceBox is Rect box &&
            box.center.x > left && box.center.x < right)
            readiness.GatherArea = Rect.MinMaxRect(left + GateInset, box.yMin, right - GateInset, box.yMax);
    }

    private static void Replay(Attempt attempt, string state)
    {
        if (attempt.Machine.Fsm.GetState(state) is not FsmState transition)
            return;
        var previous = _replaying;
        _replaying = transition;
        try
        {
            attempt.Machine.Fsm.SwitchState(transition);
        }
        finally
        {
            _replaying = previous;
        }
    }

    private static void RestoreCompleted(Attempt attempt)
    {
        var definition = attempt.Definition;
        var progress = Main.Multiplayer.ProgressManager;
        bool previous = progress.BeginRemoteAction();
        try
        {
            if (definition.Flag != null && !Core.Events.GetFlag(definition.Flag))
                Core.Events.SetFlag(definition.Flag, true, false);
            foreach (var gate in attempt.Gates.Keys)
                SetGateOpen(gate, open: true, silent: true);
            if (definition.IsElevator)
                StartCompletedElevator(attempt);
            if (definition.Quiet != null)
                Replay(attempt, definition.Quiet);
        }
        finally
        {
            progress.EndRemoteAction(previous);
        }
    }

    private static void StartCompletedElevator(Attempt attempt)
    {
        var actions = attempt.Machine.Fsm.GetState(attempt.Definition.End)?.Actions;
        if (actions == null)
            return;
        foreach (var action in actions)
            if (action is ActionableActivation activation && FindElevator(activation) is StraightMovingPlatform elevator &&
                elevator != null && !elevator.IsRunning)
                elevator.Use();
    }

    private static StraightMovingPlatform FindElevator(ActionableActivation activation) => activation.target?.Value != null
        ? activation.target.Value.GetComponent<StraightMovingPlatform>() : null;

    private static Attempt ForFsm(Fsm fsm)
    {
        if (!Connected || fsm?.Owner is not PlayMakerFSM machine ||
            !BreakableSyncManager.IsRoomLayer(Room, machine.gameObject.scene.name) ||
            WorldEvent.Match(Room, machine.name, machine.FsmName) is not WorldEvent definition)
            return null;

        var attempt = GetAttempt(definition);
        return Bind(attempt, machine) ? attempt : null;
    }

    [HarmonyPatch(typeof(Fsm), nameof(Fsm.SwitchState))]
    private static class NativeTransitions
    {
        private static bool Prefix(Fsm __instance, FsmState __0, ref FsmState ___switchToState)
        {
            if (__0 == null || __0 == _replaying || ForFsm(__instance) is not Attempt attempt)
                return true;

            var definition = attempt.Definition;
            if (__0.Name == definition.Start || (definition.Resume != null && __0.Name == definition.Resume))
            {
                if (attempt.Started && !attempt.Completed)
                    return true;
                if (!attempt.Completed && attempt.Phase != WorldEvent.Finished)
                {
                    attempt.HeldFrom = __instance.ActiveState;
                    attempt.Requested = true;
                }
            }
            else if (__0.Name == definition.End && attempt.Started)
            {
                if (attempt.Completed || EnemySync.IsEncounterExecutor || attempt.Phase == WorldEvent.Finished)
                {
                    attempt.Completed = true;
                    attempt.HeldEnd = false;
                    attempt.NextSend = 0f;
                    return true;
                }
                attempt.HeldEnd = true;
            }
            else if (definition.IsConfessor && attempt.Started && __0.Name == "Activate Wave 1")
            {
                if (attempt.Completed)
                    attempt.RestoreConfessorAfterFade = true;
                else if (attempt.Phase == WorldEvent.Started)
                    attempt.PendingFirstWave = true;
                else
                    return true;
            }
            else if (definition.Room == WorldEvent.ConfessorSideRoom && attempt.Started && !attempt.Completed &&
                (__0.Name == "Activate Wave 6 (Left)" || __0.Name == "Activate Wave 6 (Right)"))
            {
                byte requested = __0.Name == "Activate Wave 6 (Left)" ? (byte)1 : (byte)2;
                if (attempt.ConfessorSide == requested)
                    return true;
                attempt.RequestedConfessorSide = requested;
            }
            else
                return true;

            if (___switchToState == __0)
                ___switchToState = null;
            return false;
        }
    }

    [HarmonyPatch(typeof(ActionableActivation), nameof(ActionableActivation.OnEnter))]
    private static class ArenaActionables
    {
        private static bool Prefix(ActionableActivation __instance)
        {
            if (_counter != null && __instance.Fsm == _counter.Fsm && Connected)
            {
                var exit = GetGate(__instance);
                if (exit != null)
                    foreach (var stage in Attempts.Values)
                        if (stage.CounterExit == exit)
                        {
                            if (EnemySync.IsEncounterExecutor && stage.Started)
                            {
                                stage.Completed = true;
                                stage.NextSend = 0f;
                            }
                            // A snapshot may have opened it before the native counter caught up.
                            if (!exit.IsOpenOrActivated())
                                return true;
                            __instance.Finish();
                            return false;
                        }
                return true;
            }
            if (ForFsm(__instance.Fsm) is not Attempt attempt || !attempt.Started)
                return true;
            var definition = attempt.Definition;
            string state = __instance.State.Name;
            if (definition.IsElevator && state == definition.End && FindElevator(__instance)?.IsRunning == true)
            {
                __instance.Finish();
                return false;
            }
            var gate = GetGate(__instance);
            if (gate == null)
                return true;
            bool closing = state == definition.Start || state == definition.Resume;
            if (!closing && state != definition.OpenGates)
                return true;

            SetGateOpen(gate, open: !closing, silent: false);
            __instance.Finish();
            return false;
        }
    }

    // The west and east rooftop FSMs share a scene, but have different
    // activation arrays, completion flags and gates. REGULAR actors belong to
    // the post-combat layout and must never count towards a wave.
    internal static WorldEvent ArenaFor(EnemySpawnPoint spawn)
    {
        string room = Room;
        if (!spawn.SpawnOnArena)
            return spawn.EntityName == "WAVE1" ? WorldEvent.Find(room, "elevator") : null;

        if (room == "D06Z01S06")
            return spawn.EntityName switch
            {
                "WAVE1" => WorldEvent.Find(room, "roof-west"),
                "WAVE3" => WorldEvent.Find(room, "roof-east"),
                _ => null
            };
        return WorldEvent.Find(room, "confessor") ?? WorldEvent.Find(room, "ghosts") ??
            WorldEvent.Find(room, "mixed") ?? WorldEvent.Find(room, "chest") ?? WorldEvent.Find(room, "roof");
    }

    private static bool UsesNamedWaves(WorldEvent definition) =>
        definition.Id is "ghosts" or "mixed" or "roof" or "roof-west" or "roof-east" or "chest" or "elevator";

    internal static bool ArenaFinished(EnemySpawnPoint spawn)
    {
        if (spawn == null)
            return true;
        if (!spawn.SpawnOnArena && SpecialEncounterSync.IsAmbushSpawn(spawn))
            return SpecialEncounterSync.AmbushFinished;
        foreach (var attempt in Attempts.Values)
            if ((attempt.Completed || attempt.Phase == WorldEvent.Finished) && ArenaFor(spawn) == attempt.Definition)
                return true;
        return false;
    }

    internal static bool IsWaveSpawn(EnemySpawnPoint spawn)
    {
        foreach (var attempt in Attempts.Values)
            if (attempt.Wave.Contains(spawn))
                return true;
        return false;
    }

    internal static bool IsUnfinishedWaveSpawn(EnemySpawnPoint spawn)
    {
        foreach (var attempt in Attempts.Values)
            if (attempt.Started && !attempt.Completed && attempt.Wave.Contains(spawn))
                return true;
        return false;
    }

    [HarmonyPatch(typeof(EnableStandByEnemies), nameof(EnableStandByEnemies.OnEnter))]
    private static class RegisterWave
    {
        private static void Prefix(EnableStandByEnemies __instance)
        {
            EnemySync.ObserveRiposteSelection(__instance);
            if (ForFsm(__instance.Fsm) is not Attempt attempt || !attempt.Started || attempt.Completed ||
                __instance.EnemySpawnPoint?.Values == null)
                return;
            foreach (var value in __instance.EnemySpawnPoint.Values)
                if (value is GameObject point && point.GetComponentInChildren<EnemySpawnPoint>(true) is EnemySpawnPoint spawn &&
                    spawn != null && attempt.Wave.Add(spawn))
                {
                    if (EnemySync.IsManagedArenaPoint(spawn))
                        EnemySync.PrepareArenaEnemy(spawn);
                    else
                        EnemySync.RegisterSpawn(spawn);
                }
        }
    }

    // This is the actual activation, even when the FSM entered the wave before
    // the local attempt was bound. Do not replay a delayed local spawn over a
    // live replica, or start its effect for a death already received.
    [HarmonyPatch(typeof(EnemySpawnPoint), nameof(EnemySpawnPoint.SpawnEnemyOnArena))]
    private static class NativeArenaSpawn
    {
        private static bool Prefix(EnemySpawnPoint __instance)
        {
            if (!Connected || !EnemySync.IsRoomSyncActive || !EnemySync.IsManagedArenaPoint(__instance))
                return true;
            if (ArenaFinished(__instance))
                return false;
            EnemySync.PrepareArenaEnemy(__instance);
            var enemy = __instance.SpawnedEnemy;
            return enemy != null && !enemy.Dead && !enemy.gameObject.activeSelf &&
                !EnemySync.IsEncounterEnemyDefeated(enemy);
        }
    }

    // SpawnEnemyOnArena waits after the effect. The actor can die or be
    // replaced during that wait, especially when the guest joins mid-wave.
    [HarmonyPatch(typeof(EnemySpawnPoint), "SetEnemyActive")]
    private static class DelayedArenaSpawn
    {
        private static void Postfix(EnemySpawnPoint __instance, ref IEnumerator __result)
        {
            if (__result != null && Connected && EnemySync.IsRoomSyncActive && EnemySync.IsManagedArenaPoint(__instance))
                __result = ActivateIfAlive(__result, __instance, __instance.SpawnedEnemy);
        }

        private static IEnumerator ActivateIfAlive(IEnumerator native, EnemySpawnPoint spawn, Enemy enemy)
        {
            try
            {
                while (spawn != null && enemy != null && spawn.SpawnedEnemy == enemy && !enemy.Dead &&
                    !enemy.gameObject.activeSelf && !ArenaFinished(spawn) &&
                    !EnemySync.IsEncounterEnemyDefeated(enemy) && native.MoveNext())
                    yield return native.Current;
            }
            finally
            {
                (native as IDisposable)?.Dispose();
            }
        }
    }

    [HarmonyPatch(typeof(EnableStandByEnemies), "SetActiveStandByEnemies")]
    private static class ReplayWave
    {
        private static void Postfix(EnableStandByEnemies __instance, ref IEnumerator __result)
        {
            if (__result != null && ForFsm(__instance.Fsm) is Attempt attempt && attempt.Started)
                __result = RunSharedWave(__result, __instance.EnemySpawnPoint, attempt, attempt.WaveRevision);
        }

        private static IEnumerator RunSharedWave(IEnumerator native, FsmArray spawns, Attempt attempt, int revision)
        {
            try
            {
                if (attempt.WaveRevision != revision || attempt.Completed || !StartWithLivingSpawns(native, spawns))
                    yield break;
                do
                {
                    yield return native.Current;
                }
                while (attempt.WaveRevision == revision && !attempt.Completed && native.MoveNext());
            }
            finally
            {
                (native as IDisposable)?.Dispose();
            }
        }

        private static bool StartWithLivingSpawns(IEnumerator native, FsmArray spawns)
        {
            var original = spawns?.Values;
            if (original == null)
                return native.MoveNext();

            List<object> living = null;
            for (int index = 0; index < original.Length; index++)
            {
                var value = original[index];
                if (value is GameObject point && point.GetComponentInChildren<EnemySpawnPoint>(true) is EnemySpawnPoint spawn &&
                    spawn != null && EnemySync.IsEncounterEnemyDefeated(spawn.SpawnedEnemy))
                {
                    if (living == null)
                    {
                        living = new List<object>(original.Length);
                        for (int earlier = 0; earlier < index; earlier++)
                            living.Add(original[earlier]);
                    }
                }
                else
                    living?.Add(value);
            }
            if (living == null)
                return native.MoveNext();

            // The native iterator copies and orders this array on its first step.
            // Keep the original data available for the FSM's subsequent death checks.
            spawns.Values = living.ToArray();
            try
            {
                return native.MoveNext();
            }
            finally
            {
                spawns.Values = original;
            }
        }
    }

    [HarmonyPatch(typeof(IsEntityDead), nameof(IsEntityDead.OnEnter))]
    private static class CheckSharedDeath
    {
        private static bool Prefix(IsEntityDead __instance)
        {
            if (ForFsm(__instance.Fsm) is not Attempt attempt || !attempt.Started ||
                __instance.entity?.Value == null || __instance.entity.Value.GetComponent<Enemy>() is not Enemy enemy ||
                !IsWaveActor(attempt, enemy) || !EnemySync.IsEncounterEnemyDefeated(enemy))
                return true;

            __instance.Fsm.Event(__instance.onSuccess);
            __instance.Finish();
            return false;
        }
    }

    [HarmonyPatch(typeof(EntityDead), "Dead")]
    private static class IgnoreUnrelatedDeaths
    {
        private static bool Prefix(EntityDead __instance, Entity __0)
        {
            if (_counter != null && __instance.Fsm == _counter.Fsm && __0 is Enemy counted)
            {
                CounterDeaths.Add(counted);
                return true;
            }
            if (ForFsm(__instance.Fsm) is not Attempt attempt || !attempt.Started || attempt.Completed)
                return true;
            if (__0 is Penitent)
            {
                foreach (var player in Main.Multiplayer.OtherPlayerManager.AllActivePlayers)
                    if (player != null && !player.IsDead && player.Team == Main.Multiplayer.PlayerTeam)
                        return false;
                return true;
            }
            if (__0 is not Enemy enemy || !IsWaveActor(attempt, enemy))
                return false;
            if (UsesNamedWaves(attempt.Definition))
                attempt.ReportedDeaths.Add(enemy);
            return true;
        }
    }

    private static bool IsWaveActor(Attempt attempt, Enemy enemy)
    {
        foreach (var spawn in attempt.Wave)
            if (spawn != null && spawn.SpawnedEnemy == enemy)
                return true;
        return false;
    }

    // On a handoff, a previously mirrored kill has no local OnDeath.
    // Let the native watcher recheck the squad even on the new executor.
    internal static void ReportReplicatedDeaths(PlayMakerFSM machine, HashSet<EnemySpawnPoint> wave,
        HashSet<Enemy> reportedDeaths)
    {
        bool executor = EnemySync.IsEncounterExecutor;
        foreach (var spawn in wave)
        {
            var enemy = spawn != null ? spawn.SpawnedEnemy : null;
            if (enemy == null || (executor && enemy.Dead) || reportedDeaths.Contains(enemy) ||
                !EnemySync.IsEncounterEnemyDefeated(enemy))
                continue;

            var state = machine.Fsm.ActiveState;
            if (state?.Actions == null)
                return;
            foreach (var action in state.Actions)
                if (action is EntityDead watcher && watcher.Active && !watcher.Finished)
                {
                    reportedDeaths.Add(enemy);
                    ReportDeath.Invoke(watcher, new object[] { enemy });
                    return;
                }
        }
    }
}
