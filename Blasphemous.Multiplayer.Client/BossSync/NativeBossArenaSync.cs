using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.BossFight;
using Gameplay.GameControllers.Camera;
using HarmonyLib;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

[HarmonyPatch(typeof(CallMethod), nameof(CallMethod.OnEnter))]
internal static class NativeBossArenaSync
{
    internal const string TokenPrefix = "arena|";
    internal const string PresentationTokenPrefix = "arena-intro|";
    private const string TenPiedadWaitState = "Player entered trigger";
    private const string TenPiedadTriggerState = "Is Penitent?";
    private const string TenPiedadPresentationState = "ActivateCameraBoundaries";
    private const string TenPiedadCombatState = "Activate Boss";
    private const string TenPiedadControlsState = "Activate Boss 2";
    private const string ThreeAnguishesWaitState = "Player entered boss area";
    private const string ThreeAnguishesTriggerState = "Is Penitent? 2";
    private const string ThreeAnguishesPresentationState = "Start boss";
    private const string ThreeAnguishesCombatState = "Call Viridiana";
    private const string CrisantaWaitState = "WaitingPlayerCollision";
    private const string CrisantaTriggerState = "IsPenitent";
    private const string CrisantaPresentationState = "BlockPlayerInput";
    private const string CrisantaRushPresentationState = "Wait 5";
    private const string CrisantaReduxPresentationState = "Block player";

    internal static bool UsesNativePresentation(BossFightManager fight) =>
        TenPiedadSync.IsEncounter(fight) || ExpositoGrabSync.IsEncounter(fight) ||
        ThreeAnguishesSync.IsEncounter(fight) || CrisantaSync.IsEncounter(fight) ||
        MelquiadesSync.IsEncounter(fight) || EsdrasSync.IsEncounter(fight) || IsidoraSync.IsEncounter(fight) ||
        PontiffSync.IsEncounter(fight);

    internal static bool CanReleaseIntroCombat(BossFightManager fight) =>
        EsdrasSync.CanReleaseCombat(fight) && IsidoraSync.CanReleaseCombat(fight) &&
        PontiffSync.CanReleaseCombat(fight) && AmanecidaSync.CanReleaseCombat(fight);

    private static string CurrentRoom => Core.LevelManager?.currentLevel?.LevelName;
    private static bool IsBossRushRoom => CurrentRoom is Protocol.TenPiedadBossRushRoom or Protocol.BurntFaceBossRushRoom
        or Protocol.ThreeAnguishesBossRushRoom or Protocol.ExpositoBossRushRoom;
    internal static bool TenPiedadCombatReady { get; private set; }
    private static readonly Dictionary<Fsm, HeldTransition> Held = new();
    internal static bool HasHeldTransition => Held.Count != 0;
    private static readonly Dictionary<Fsm, BossFightManager> Owners = new();
    private static readonly HashSet<Fsm> FightingMachines = new();
    private static readonly HashSet<FsmState> PlayedPresentations = new();
    private static PlayMakerFSM _groupEntranceMachine;
    private static Rect? _groupGatherArea;

    private sealed class HeldTransition
    {
        internal BossFightManager Fight;
        internal FsmState State;
        internal string Previous;
    }

    internal static void ClearRoom()
    {
        Held.Clear();
        Owners.Clear();
        FightingMachines.Clear();
        PlayedPresentations.Clear();
        _groupEntranceMachine = null;
        _groupGatherArea = null;
        TenPiedadCombatReady = false;
    }

    internal static void UpdatePending()
    {
        var sync = Main.Multiplayer.BossSyncManager;
        foreach (var fsm in new List<Fsm>(Held.Keys))
        {
            if (!Held.TryGetValue(fsm, out var pending))
                continue;
            if (pending.Fight == null || fsm.Owner == null || fsm.ActiveStateName != pending.Previous)
            {
                Held.Remove(fsm);
                continue;
            }
            if (IsTenPiedadControlsState(pending.State))
            {
                if (!TenPiedadSync.CanStartCombat(pending.Fight))
                    continue;
            }
            else if (IsCrisantaCombat(fsm, pending.State))
            {
                if (!CrisantaSync.CanReleaseCombat(pending.Fight))
                    continue;
            }
            else
            {
                bool combat = StartsCombat(fsm, pending.State);
                if ((combat && !CanReleaseIntroCombat(pending.Fight)) ||
                    WaitForPresentation(sync, pending.Fight, fsm, pending.State) ||
                    (!sync.CanStartArena(pending.Fight) && (combat || !sync.HasGuestChoreographyStart(pending.Fight))) ||
                    (combat && !sync.CanReleaseHeldCombat(pending.Fight)))
                    continue;
            }
            Held.Remove(fsm);
            fsm.SwitchState(pending.State);
        }
    }

    [HarmonyPatch(typeof(Fsm), nameof(Fsm.SwitchState))]
    private static class ArenaTransition
    {
        private static bool Prefix(Fsm __instance, FsmState __0, ref FsmState ___switchToState)
        {
            var multiplayer = Main.Multiplayer;
            if (multiplayer?.NetworkManager.IsConnected != true || __0?.Actions == null || __instance.Owner == null)
                return true;
            if (PontiffSync.HoldPhaseExit(__instance, __0, ref ___switchToState))
                return false;
            if (!TryGetTransitionFight(__instance, __0, out var fight))
                return true;

            var sync = multiplayer.BossSyncManager;
            bool crisantaCombat = IsCrisantaCombat(__instance, __0);
            bool startsCombat = StartsCombat(__instance, __0);
            bool startsPresentation = IsPresentationState(__instance, __0, fight);
            bool tracked = UsesNativePresentation(fight) || BossChoreographySync.Covers(fight.Boss);
            if (startsPresentation && tracked && PlayedPresentations.Contains(__0) &&
                (TenPiedadSync.IsEncounter(fight) || !fight.IsFightStarted))
            {
                if (___switchToState == __0)
                    ___switchToState = null;
                return false;
            }
            if (IsTenPiedadControlsState(__0))
            {
                if (!TenPiedadSync.CanStartCombat(fight))
                    return HoldTransition(__instance, __0, fight, ref ___switchToState);
                Held.Remove(__instance);
                return true;
            }
            if (fight.IsFightStarted)
                return true;
            if (IsCrisantaIntroStep(__instance, __0))
            {
                Held.Remove(__instance);
                return true;
            }

            bool host = multiplayer.SteamSessionManager.IsHost;
            if (host && startsPresentation && IsBossRushRoom)
                sync.SetNativeArenaEntrance(fight, null, wholeRoom: true);
            else if (host && __instance.Owner is PlayMakerFSM entrance &&
                (IsTenPiedadCameraState(__0) || IsThreeAnguishesIntro(__instance, __0)))
                SetGroupEntrance(sync, fight, entrance);
            else if (host && IsCrisantaPresentation(__instance, __0) && __instance.Owner is PlayMakerFSM crisantaMachine)
            {
                if (__0.Name == CrisantaPresentationState)
                    sync.SetNativeArenaEntrance(fight, crisantaMachine.GetComponent<BoxCollider2D>(),
                        FindCameraGatherArea(crisantaMachine, "BossfightBoundaries"));
                else if (__0.Name == CrisantaRushPresentationState)
                    sync.SetNativeArenaEntrance(fight, null, wholeRoom: true);
            }
            else if (host && (IsMelquiadesIntro(__instance, __0) || IsEsdrasIntro(__instance, __0) ||
                IsIsidoraIntro(__instance, __0) || PontiffSync.IsPresentation(__0)))
                sync.SetNativeArenaEntrance(fight, __instance.Owner.gameObject.GetComponent<BoxCollider2D>());
            if (host && BossChoreographySync.Covers(fight.Boss))
                BossChoreographySync.RequestRoomAuthority(Core.LevelManager.currentLevel.LevelName,
                    BossSyncManager.GetBossId(fight.Boss));

            bool canEnter = crisantaCombat
                ? CrisantaSync.CanReleaseCombat(fight)
                : (!startsCombat || CanReleaseIntroCombat(fight)) && !WaitForPresentation(sync, fight, __instance, __0) &&
                  (sync.CanStartArena(fight) || (!startsCombat && sync.HasGuestChoreographyStart(fight))) &&
                  (!startsCombat || !tracked || sync.CanReleaseHeldCombat(fight));
            if (canEnter)
            {
                Held.Remove(__instance);
                if (crisantaCombat && host && __instance.Owner is PlayMakerFSM combatMachine)
                    sync.RememberNativeArena(fight, GetStateToken(TokenPrefix, combatMachine, __0));
                if (startsPresentation && tracked)
                    PlayedPresentations.Add(__0);
                if (startsPresentation && host && __instance.Owner is PlayMakerFSM machine)
                {
                    if (ThreeAnguishesSync.IsEncounter(fight) || TenPiedadSync.IsEncounter(fight) ||
                        CrisantaSync.IsEncounter(fight) || MelquiadesSync.IsEncounter(fight) ||
                        EsdrasSync.IsEncounter(fight) || IsidoraSync.IsEncounter(fight) || PontiffSync.IsEncounter(fight) ||
                        IsBossRushRoom || fight.Boss is Gameplay.GameControllers.Bosses.Amanecidas.Amanecidas)
                        sync.CommitNativeArena(fight);
                    sync.AnnounceNativePresentation(fight, GetStateToken(PresentationTokenPrefix, machine, __0));
                }
                return true;
            }
            if (!host && tracked && !crisantaCombat)
                sync.RequestMissingPresentation(fight);
            return HoldTransition(__instance, __0, fight, ref ___switchToState, replace: crisantaCombat);
        }
    }

    private static bool HoldTransition(Fsm fsm, FsmState state, BossFightManager fight, ref FsmState queuedState,
        bool replace = false)
    {
        if (!Held.TryGetValue(fsm, out var queued) || (replace && queued.State != state))
        {
            Held[fsm] = new HeldTransition { Fight = fight, State = state, Previous = fsm.ActiveStateName };
            Blasphemous.ModdingAPI.ModLog.Info($"[CoopBoss] Held arena state {state.Name}; waiting for the party");
        }
        // PlayMaker loops until EnterState consumes this queue entry. The mod owns it while held.
        if (queuedState == state)
            queuedState = null;
        return false;
    }

    [HarmonyPatch(typeof(FsmState), nameof(FsmState.OnEnter))]
    private static class TenPiedadCombatHandoff
    {
        private static void Prefix(FsmState __instance)
        {
            if (IsTenPiedadControlsState(__instance) && Main.Multiplayer?.NetworkManager?.IsConnected == true &&
                Main.Multiplayer.SteamSessionManager?.IsHost == false)
                TenPiedadSync.PrepareGuestCombat(BossSyncManager.FindFight(CurrentRoom, Protocol.TenPiedadBossId));
        }

        private static void Postfix(FsmState __instance)
        {
            if (TenPiedadCombatReady || !IsTenPiedadControlsState(__instance) ||
                Main.Multiplayer?.NetworkManager?.IsConnected != true)
                return;

            TenPiedadCombatReady = true;
            Blasphemous.ModdingAPI.ModLog.Info("[CoopDiag][TenPiedad] Native camera and combat controls are ready");
        }
    }

    private static bool IsTenPiedadMachine(Fsm fsm) => IsTenPiedadMachine(fsm?.Owner as PlayMakerFSM);

    private static bool IsTenPiedadMachine(PlayMakerFSM machine) =>
        Protocol.IsTenPiedadRoom(CurrentRoom) &&
        machine != null && machine.FsmName == "CombatTrigger" &&
        machine.gameObject.name == (CurrentRoom == Protocol.TenPiedadBossRushRoom ? "PiertyCombat" : "PietyCombatTrigger") &&
        BreakableSyncManager.IsRoomLayer(CurrentRoom, machine.gameObject.scene.name);

    private static bool IsTenPiedadCameraState(FsmState state) =>
        IsTenPiedadMachine(state.Fsm) && (CurrentRoom == Protocol.TenPiedadBossRushRoom
            ? state.Name == "StartAnimation" || LocksBossControls(state)
            : state.Name == TenPiedadPresentationState);

    private static bool IsTenPiedadCombatState(FsmState state) =>
        IsTenPiedadMachine(state.Fsm) &&
        state.Name == (CurrentRoom == Protocol.TenPiedadBossRushRoom ? "Activate boss" : TenPiedadCombatState);

    private static bool IsTenPiedadControlsState(FsmState state) =>
        state.Name == TenPiedadControlsState && IsTenPiedadMachine(state.Fsm);

    private static bool WaitForPresentation(BossSyncManager sync, BossFightManager fight, Fsm fsm, FsmState state)
    {
        if (Main.Multiplayer.SteamSessionManager.IsHost || sync.HasGuestChoreographyStart(fight))
            return false;
        if (UsesNativePresentation(fight))
            return IsPresentationState(fsm, state, fight) || StartsCombat(fsm, state);
        return BossChoreographySync.Covers(fight.Boss) && IsPresentationState(fsm, state, fight);
    }

    private static bool IsPresentationState(Fsm fsm, FsmState state, BossFightManager fight)
    {
        if (StartsCombat(fsm, state))
            return false;
        if (TenPiedadSync.IsEncounter(fight))
            return IsTenPiedadCameraState(state);
        if (ExpositoGrabSync.IsEncounter(fight))
            return IsExpositoIntro(fsm, state);
        if (ThreeAnguishesSync.IsEncounter(fight))
            return IsThreeAnguishesIntro(fsm, state);
        if (CrisantaSync.IsEncounter(fight))
            return IsCrisantaPresentation(fsm, state);
        if (MelquiadesSync.IsEncounter(fight))
            return IsMelquiadesIntro(fsm, state);
        if (EsdrasSync.IsEncounter(fight))
            return IsEsdrasIntro(fsm, state);
        if (IsidoraSync.IsEncounter(fight))
            return IsIsidoraIntro(fsm, state);
        if (PontiffSync.IsEncounter(fight))
            return PontiffSync.IsPresentation(state);
        if (IsBurntFaceRushIntro(fsm, state))
            return true;
        return LocksBossControls(state) || (BossChoreographySync.Covers(fight.Boss) &&
            (CallsNativeIntro(state) || (FightingMachines.Contains(fsm) &&
                (SetsArenaCamera(fsm, state) || ActivatesBarrier(fsm, state) || LocksControls(state)))));
    }

    private static bool IsExpositoIntro(Fsm fsm, FsmState state) =>
        Protocol.IsExpositoRoom(CurrentRoom) && fsm.Owner is PlayMakerFSM machine && machine.FsmName == "Boss Fight Script" &&
        BreakableSyncManager.IsRoomLayer(CurrentRoom, machine.gameObject.scene.name) &&
        (CurrentRoom == Protocol.ExpositoBossRushRoom
            ? state.Name == "Activate boss intro" || LocksBossControls(state)
            : state.Name == "StartIntroSequence");

    private static bool IsThreeAnguishesMachine(PlayMakerFSM machine) =>
        machine != null && machine.gameObject.name == "BossFight" && machine.FsmName == "3 Anguishes boss fight" &&
        Protocol.IsThreeAnguishesRoom(CurrentRoom) &&
        BreakableSyncManager.IsRoomLayer(CurrentRoom, machine.gameObject.scene.name);

    private static bool IsThreeAnguishesIntro(Fsm fsm, FsmState state) =>
        IsThreeAnguishesMachine(fsm?.Owner as PlayMakerFSM) && (CurrentRoom == Protocol.ThreeAnguishesBossRushRoom
            ? state.Name == "Activate boss intro" || LocksBossControls(state)
            : state.Name == ThreeAnguishesPresentationState);

    private static bool IsThreeAnguishesCombat(FsmState state) =>
        IsThreeAnguishesMachine(state.Fsm?.Owner as PlayMakerFSM) &&
        state.Name == (CurrentRoom == Protocol.ThreeAnguishesBossRushRoom ? "Activate boss" : ThreeAnguishesCombatState);

    private static bool IsBurntFaceRushIntro(Fsm fsm, FsmState state) =>
        CurrentRoom == Protocol.BurntFaceBossRushRoom && fsm.Owner is PlayMakerFSM machine &&
        machine.FsmName == "BOSS START TRIGGER" && machine.gameObject.name == "BossStart" &&
        BreakableSyncManager.IsRoomLayer(CurrentRoom, machine.gameObject.scene.name) &&
        (state.Name == "Combat Intro" || LocksBossControls(state));

    internal static void TryStartGroupEntrance(BossSyncManager sync, BossFightManager fight)
    {
        if (IsBossRushRoom)
            return;
        // Single-player and hosts without a teammate still use the native trigger.
        bool hasTeammate = false;
        foreach (var player in Main.Multiplayer.OtherPlayerManager.AllConnectedPlayers)
            if (player != null && player.Team == Main.Multiplayer.PlayerTeam)
            {
                hasTeammate = true;
                break;
            }
        if (!hasTeammate)
            return;

        bool tenPiedad = TenPiedadSync.IsEncounter(fight);
        var scene = fight.gameObject.scene;
        var machine = _groupEntranceMachine;
        if (machine == null || machine.gameObject.scene != scene)
            machine = FindGroupEntrance(fight, tenPiedad);

        string waitingState = tenPiedad ? TenPiedadWaitState : ThreeAnguishesWaitState;
        if (machine == null || !machine.isActiveAndEnabled || machine.Fsm == null ||
            machine.Fsm.ActiveStateName != waitingState || Held.ContainsKey(machine.Fsm))
            return;

        string startState = tenPiedad ? TenPiedadPresentationState : ThreeAnguishesPresentationState;
        var start = machine.Fsm.GetState(startState);
        if (start?.Actions == null || PlayedPresentations.Contains(start))
            return;

        SetGroupEntrance(sync, fight, machine);
        if (_groupGatherArea.HasValue && sync.CanStartArena(fight))
            machine.Fsm.SwitchState(start);
    }

    private static PlayMakerFSM FindGroupEntrance(BossFightManager fight, bool tenPiedad)
    {
        if (tenPiedad)
        {
            // The combat trigger and fight manager are separate objects in this room.
            foreach (var root in fight.gameObject.scene.GetRootGameObjects())
                foreach (var machine in root.GetComponentsInChildren<PlayMakerFSM>(true))
                    if (IsTenPiedadMachine(machine))
                        return machine;
        }
        else
        {
            foreach (var machine in fight.GetComponents<PlayMakerFSM>())
                if (IsThreeAnguishesMachine(machine))
                    return machine;
        }
        return null;
    }

    private static void SetGroupEntrance(BossSyncManager sync, BossFightManager fight, PlayMakerFSM machine)
    {
        if (_groupEntranceMachine != machine)
        {
            _groupEntranceMachine = machine;
            _groupGatherArea = TenPiedadSync.IsEncounter(fight)
                ? FindCameraGatherArea(machine, "CombatCameraBoundaries") : FindThreeAnguishesGatherArea(machine);
        }
        sync.SetNativeArenaEntrance(fight, machine.GetComponent<BoxCollider2D>(), _groupGatherArea);
    }

    private static Rect? FindCameraGatherArea(PlayMakerFSM machine, string cameraName)
    {
        foreach (var root in machine.gameObject.scene.GetRootGameObjects())
            foreach (var camera in root.GetComponentsInChildren<CameraNumericBoundaries>(true))
                if (camera.gameObject.name == cameraName && camera.UseCameraBoundaries &&
                    camera.UseLeftBoundary && camera.UseRightBoundary && camera.UseBottomBoundary && camera.UseTopBoundary &&
                    camera.LeftBoundary < camera.RightBoundary && camera.BottomBoundary < camera.TopBoundary)
                    return Rect.MinMaxRect(camera.LeftBoundary, camera.BottomBoundary, camera.RightBoundary, camera.TopBoundary);
        return null;
    }

    private static Rect? FindThreeAnguishesGatherArea(PlayMakerFSM machine)
    {
        Transform leftGate = null, rightGate = null;
        CameraNumericBoundaries entranceCamera = null;
        foreach (var root in machine.gameObject.scene.GetRootGameObjects())
            foreach (var node in root.GetComponentsInChildren<Transform>(true))
                switch (node.name)
                {
                    case "LeftGate":
                        leftGate = node;
                        break;
                    case "RightGate":
                        rightGate = node;
                        break;
                    case "CAMERA BOUNDARIES":
                        entranceCamera = node.GetComponent<CameraNumericBoundaries>();
                        break;
                }

        if (leftGate == null || rightGate == null || entranceCamera == null ||
            !entranceCamera.UseBottomBoundary || !entranceCamera.UseTopBoundary ||
            leftGate.position.x >= rightGate.position.x || entranceCamera.BottomBoundary >= entranceCamera.TopBoundary)
            return null;

        return Rect.MinMaxRect(leftGate.position.x, entranceCamera.BottomBoundary,
            rightGate.position.x, entranceCamera.TopBoundary);
    }

    private static bool IsCrisantaMachine(Fsm fsm)
    {
        string room = Core.LevelManager?.currentLevel?.LevelName;
        return CrisantaSync.IsRoom(room) && fsm?.Owner is PlayMakerFSM machine && fsm.StartState == "INITIAL" &&
            machine.gameObject.name == "BossFight" && BreakableSyncManager.IsRoomLayer(room, machine.gameObject.scene.name);
    }

    private static bool IsCrisantaPresentation(Fsm fsm, FsmState state) =>
        IsCrisantaMachine(fsm) && (state.Name == CrisantaReduxPresentationState ||
            state.Name == (Core.LevelManager.currentLevel.LevelName == CrisantaSync.CampaignRoom
                ? CrisantaPresentationState : CrisantaRushPresentationState));

    // These states run after the local dialogue or the Boss Rush countdown.
    private static bool IsCrisantaIntroStep(Fsm fsm, FsmState state) =>
        (state.Name == "IntroWait" || state.Name == "IntroWait 2" || state.Name == "Activate boss intro") &&
        IsCrisantaMachine(fsm);

    private static bool IsCrisantaCombat(Fsm fsm, FsmState state) =>
        (state.Name == "StartBossfight" || state.Name == "StartBossfight 2" || state.Name == "Activate boss") &&
        IsCrisantaMachine(fsm);

    private static bool IsMelquiadesMachine(Fsm fsm)
    {
        string room = Core.LevelManager?.currentLevel?.LevelName;
        return MelquiadesSync.IsRoom(room) && fsm?.Owner is PlayMakerFSM machine &&
            machine.FsmName == "BOSS START TRIGGER" && BreakableSyncManager.IsRoomLayer(room, machine.gameObject.scene.name) &&
            machine.gameObject.name == (room == MelquiadesSync.CampaignRoom ? "BossStartTrigger" : "BossStart");
    }

    private static bool IsMelquiadesIntro(Fsm fsm, FsmState state) =>
        IsMelquiadesMachine(fsm) && state.Name ==
            (Core.LevelManager.currentLevel.LevelName == MelquiadesSync.CampaignRoom ? "Close gates" : "Wait 5");

    private static bool IsMelquiadesCombat(FsmState state) =>
        (state.Name == "Combat starts" || state.Name == "Activate boss") && IsMelquiadesMachine(state.Fsm);

    private static bool IsEsdrasMachine(Fsm fsm)
    {
        string room = Core.LevelManager?.currentLevel?.LevelName;
        return EsdrasSync.IsRoom(room) && fsm?.Owner is PlayMakerFSM machine && machine.FsmName == "INITIAL" &&
            machine.gameObject.name == "BossFight" && BreakableSyncManager.IsRoomLayer(room, machine.gameObject.scene.name);
    }

    private static bool IsEsdrasIntro(Fsm fsm, FsmState state) =>
        IsEsdrasMachine(fsm) && state.Name ==
            (Core.LevelManager.currentLevel.LevelName == EsdrasSync.CampaignRoom ? "BlockPlayerInput" : "Wait 5");

    private static bool IsEsdrasCombat(FsmState state) =>
        (state.Name == "StartBossfight" || state.Name == "Activate boss") && IsEsdrasMachine(state.Fsm);

    private static bool IsIsidoraMachine(Fsm fsm)
    {
        string room = Core.LevelManager?.currentLevel?.LevelName;
        if (!IsidoraSync.IsRoom(room) || fsm?.Owner is not PlayMakerFSM machine ||
            !BreakableSyncManager.IsRoomLayer(room, machine.gameObject.scene.name))
            return false;

        return room == IsidoraSync.CampaignRoom
            ? machine.gameObject.name == "BossTrigger" && machine.FsmName == "State 1"
            : machine.gameObject.name == "BossFight" && machine.FsmName == "INITIAL";
    }

    private static bool IsIsidoraIntro(Fsm fsm, FsmState state) =>
        IsIsidoraMachine(fsm) && state.Name ==
            (Core.LevelManager.currentLevel.LevelName == IsidoraSync.CampaignRoom ? "Activate boundaries" : "Wait 5");

    private static bool IsIsidoraCombat(FsmState state) =>
        state.Name == "Start boss fight 2" && IsIsidoraMachine(state.Fsm);

    private static bool CallsNativeIntro(FsmState state)
    {
        foreach (var action in state.Actions)
            if (action is CallMethod call &&
                BossIntroSyncPatch.IsNativeStarter(call.behaviour?.Value?.GetType(), call.methodName?.Value))
                return true;
        return false;
    }

    private static bool SetsArenaCamera(Fsm fsm, FsmState state)
    {
        foreach (var action in state.Actions)
        {
            if (action is CallMethod call && call.behaviour?.Value is CameraNumericBoundaries &&
                (call.methodName?.Value == "SetBoundaries" || call.methodName?.Value == "SetBoundariesForcingPosition" ||
                 call.methodName?.Value == "SetBoundariesAndMoveToPlayer"))
                return true;
            if (action is Tools.Playmaker2.Action.CameraModeFree ||
                action is Tools.Playmaker2.Action.CameraFollowPlayer follow &&
                (follow.FollowXAxis?.Value == false || follow.FollowYAxis?.Value == false))
                return true;
            if (action is ActivateGameObject activate && activate.activate?.Value == true &&
                fsm.GetOwnerDefaultTarget(activate.gameObject) is GameObject target &&
                (target.GetComponent<CameraNumericBoundaries>() != null || target.GetComponent<CameraBoundariesTrigger>() != null))
                return true;
        }
        return false;
    }

    private static bool TryGetTransitionFight(Fsm fsm, FsmState state, out BossFightManager fight)
    {
        fight = null;
        if (PontiffSync.IsPresentation(state) || PontiffSync.IsCombatState(state))
        {
            fight = PontiffSync.FindFight();
            return PontiffSync.IsEncounter(fight);
        }
        if (IsIsidoraIntro(fsm, state) || IsIsidoraCombat(state))
        {
            fight = IsidoraSync.FindFight();
            return IsidoraSync.IsEncounter(fight);
        }
        if (IsEsdrasIntro(fsm, state) || IsEsdrasCombat(state))
        {
            fight = EsdrasSync.FindFight();
            return EsdrasSync.IsEncounter(fight);
        }
        if (IsMelquiadesIntro(fsm, state) || IsMelquiadesCombat(state))
        {
            fight = MelquiadesSync.FindFight();
            return MelquiadesSync.IsEncounter(fight);
        }
        if (IsCrisantaPresentation(fsm, state) || IsCrisantaIntroStep(fsm, state) || IsCrisantaCombat(fsm, state))
        {
            fight = CrisantaSync.FindFight(state.Name == CrisantaReduxPresentationState || state.Name == "IntroWait 2" ||
                state.Name == "StartBossfight 2");
            return CrisantaSync.IsEncounter(fight);
        }
        if (IsTenPiedadCameraState(state) || IsTenPiedadCombatState(state) || IsTenPiedadControlsState(state))
        {
            fight = BossSyncManager.FindFight(CurrentRoom, Protocol.TenPiedadBossId);
            return TenPiedadSync.IsEncounter(fight);
        }
        if (IsExpositoIntro(fsm, state))
        {
            fight = BossSyncManager.FindFight(CurrentRoom, ExpositoGrabSync.BossId);
            return ExpositoGrabSync.IsEncounter(fight);
        }
        if (IsThreeAnguishesIntro(fsm, state) || IsThreeAnguishesCombat(state))
        {
            fight = BossSyncManager.FindFight(CurrentRoom, ThreeAnguishesSync.BossId);
            return ThreeAnguishesSync.IsEncounter(fight);
        }
        foreach (var action in state.Actions)
            if (action is CallMethod call && TryGetFight(call, out fight))
                return true;

        bool nativeGate = IsTenPiedadCameraState(state) || IsBurntFaceRushIntro(fsm, state) ||
            LocksBossControls(state) || ActivatesBarrier(fsm, state);
        bool linkedGate = SetsArenaCamera(fsm, state) || LocksControls(state);
        if (!nativeGate && !linkedGate)
            return false;

        if (!Owners.TryGetValue(fsm, out fight))
        {
            foreach (var candidate in fsm.States)
            {
                if (candidate?.Actions == null)
                    continue;
                foreach (var action in candidate.Actions)
                    if (action is CallMethod call && TryGetFight(call, out var owner))
                    {
                        if (fight != null && owner != fight)
                            return false;
                        fight = owner;
                    }
            }
            if (fight != null)
                FightingMachines.Add(fsm);
            else if (fsm.Owner != null && nativeGate)
                fight = Main.Multiplayer.BossSyncManager.FindOnlyEncounter(fsm.Owner.gameObject);
            if (fight != null)
                Owners[fsm] = fight;
        }
        return fight != null && (nativeGate || (FightingMachines.Contains(fsm) && BossChoreographySync.Covers(fight.Boss)));
    }

    private static bool LocksControls(FsmState state)
    {
        foreach (var action in state.Actions)
            if (action is Tools.PlayMaker.Action.InputBlock block && block.active?.Value == true)
                return true;
        return false;
    }

    private static bool LocksBossControls(FsmState state)
    {
        foreach (var action in state.Actions)
            if (action is Tools.PlayMaker.Action.InputBlock block && block.active?.Value == true &&
                (block.inputBlockName?.Value == "BossBlock" || block.inputBlockName?.Value == "StartAmanecidaFight"))
                return true;
        return false;
    }

    private static bool ActivatesBarrier(Fsm fsm, FsmState state)
    {
        foreach (var action in state.Actions)
            if (action is ActivateGameObject activate && activate.activate?.Value == true &&
                IsBarrier(fsm.GetOwnerDefaultTarget(activate.gameObject)))
                return true;
        return false;
    }

    private static bool StartsCombat(Fsm fsm, FsmState state)
    {
        if (IsTenPiedadCombatState(state) || IsThreeAnguishesCombat(state) || IsCrisantaCombat(fsm, state) ||
            IsMelquiadesCombat(state) || IsEsdrasCombat(state) || IsIsidoraCombat(state) || PontiffSync.IsCombatState(state))
            return true;
        foreach (var action in state.Actions)
            if (action is CallMethod call && TryGetFight(call, out _, includePresentation: false))
                return true;
        return false;
    }

    private static bool IsBarrier(GameObject target)
    {
        if (target == null)
            return false;
        string name = target.name.Replace("_", "").Replace(" ", "").ToLowerInvariant();
        if (!name.Contains("barrier") && !name.Contains("blockcollider") && !name.Contains("bossdoor") &&
            !name.Contains("bosswall") && !name.Contains("arenawall") && !name.Contains("flamewall") &&
            !name.Contains("bossgate") && !name.Contains("boundaries") && !name.Contains("boundaryblocks"))
            return false;

        foreach (var collider in target.GetComponentsInChildren<Collider2D>(true))
            if (collider.enabled && !collider.isTrigger)
                return true;
        return false;
    }

    private static void Prefix(CallMethod __instance)
    {
        var multiplayer = Main.Multiplayer;
        if (multiplayer?.NetworkManager.IsConnected != true || !multiplayer.SteamSessionManager.IsHost ||
            !TryGetFight(__instance, out var fight, includePresentation: false) ||
            __instance.State == null || __instance.Owner == null)
            return;

        foreach (var machine in __instance.Owner.GetComponents<PlayMakerFSM>())
        {
            if (machine.Fsm != __instance.Fsm)
                continue;
            multiplayer.BossSyncManager.RememberNativeArena(fight, GetStateToken(TokenPrefix, machine, __instance.State));
            return;
        }
    }

    internal static bool TryReplay(BossFightManager fight, string room, string token, bool presentation = false)
    {
        string prefix = presentation ? PresentationTokenPrefix : TokenPrefix;
        if (string.IsNullOrEmpty(token) || !token.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        int separator = token.IndexOf('|', prefix.Length);
        if (separator < 0)
            return false;
        string machineKey = token.Substring(prefix.Length, separator - prefix.Length);
        string stateName = token.Substring(separator + 1);

        foreach (var machine in Resources.FindObjectsOfTypeAll<PlayMakerFSM>())
        {
            if (machine == null || !machine.isActiveAndEnabled || machine.Fsm == null ||
                !machine.gameObject.scene.isLoaded ||
                !BreakableSyncManager.IsRoomLayer(room, machine.gameObject.scene.name) || GetMachineKey(machine) != machineKey)
                continue;

            var state = machine.Fsm.GetState(stateName);
            if (state?.Actions == null)
                continue;

            if (presentation)
            {
                if (!IsPresentationState(machine.Fsm, state, fight) ||
                    !TryGetTransitionFight(machine.Fsm, state, out var introFight) || introFight != fight)
                    continue;

                if (PlayedPresentations.Contains(state) || machine.Fsm.ActiveState == state)
                    return true;
                // The local room must finish loading and complete the native defeated check first.
                string current = machine.Fsm.ActiveStateName;
                if ((TenPiedadSync.IsEncounter(fight) && current != TenPiedadWaitState && current != TenPiedadTriggerState) ||
                    (ThreeAnguishesSync.IsEncounter(fight) &&
                     current != ThreeAnguishesWaitState && current != ThreeAnguishesTriggerState) ||
                    (CrisantaSync.IsEncounter(fight) && state.Name == CrisantaPresentationState &&
                     current != CrisantaWaitState && current != CrisantaTriggerState))
                    return false;
                // These transitions depend on values produced by the local prelude.
                if (((CrisantaSync.IsEncounter(fight) && state.Name != CrisantaPresentationState) ||
                     (IsidoraSync.IsEncounter(fight) && room == IsidoraSync.BossRushRoom) ||
                     (PontiffSync.IsEncounter(fight) && PontiffSync.PresentationNeedsLocalPrelude)) &&
                    (!Held.TryGetValue(machine.Fsm, out var pending) || pending.State != state))
                    return false;
                machine.Fsm.SwitchState(state);
                return PlayedPresentations.Contains(state) || machine.Fsm.ActiveState == state;
            }

            if (IsCrisantaCombat(machine.Fsm, state) && TryGetTransitionFight(machine.Fsm, state, out var crisantaFight) &&
                crisantaFight == fight)
            {
                if (machine.Fsm.ActiveState != state)
                    machine.Fsm.SwitchState(state);
                return fight.IsFightStarted;
            }

            foreach (var action in state.Actions)
            {
                if (action is not CallMethod call || !TryGetFight(call, out var owner, includePresentation: false) || owner != fight)
                    continue;
                if ((TenPiedadSync.IsEncounter(fight) || BossChoreographySync.Covers(fight.Boss)) &&
                    machine.Fsm.ActiveState == state)
                    return true;
                machine.Fsm.SetState(stateName);
                return true;
            }
        }
        return false;
    }

    private static string GetStateToken(string prefix, PlayMakerFSM machine, FsmState state) =>
        prefix + GetMachineKey(machine) + "|" + state.Name;

    private static bool TryGetFight(CallMethod call, out BossFightManager fight, bool includePresentation = true)
    {
        string method = call.methodName?.Value;
        fight = call.behaviour?.Value as BossFightManager;
        if (fight != null)
            return method == nameof(BossFightManager.StartBossFight);
        if (call.behaviour?.Value is AmanecidasFightSpawner spawner && spawner != null)
        {
            if (method != nameof(AmanecidasFightSpawner.StartAmanecidaFight) &&
                (!includePresentation || method != nameof(AmanecidasFightSpawner.StartIntro)))
                return false;
            fight = spawner.GetComponent<BossFightManager>();
            return fight != null;
        }

        if (includePresentation && call.behaviour?.Value is Component starter &&
            BossIntroSyncPatch.IsNativeStarter(starter.GetType(), method))
            fight = Main.Multiplayer.BossSyncManager.FindChoreographyIntro(starter);
        return fight != null;
    }

    private static string GetMachineKey(PlayMakerFSM machine)
    {
        var path = new StringBuilder(machine.gameObject.scene.name);
        for (Transform node = machine.transform; node != null; node = node.parent)
        {
            path.Append('/').Append(node.name.Length).Append(':').Append(node.name);
            if (node.parent != null)
            {
                int sameName = 0;
                for (int i = 0; i < node.GetSiblingIndex(); i++)
                    if (node.parent.GetChild(i).name == node.name)
                        sameName++;
                path.Append('#').Append(sameName);
            }
        }
        path.Append('|').Append(machine.FsmName);

        uint hash = 2166136261;
        foreach (char value in path.ToString())
            hash = unchecked((hash ^ value) * 16777619);
        return hash.ToString("x8", CultureInfo.InvariantCulture);
    }
}
