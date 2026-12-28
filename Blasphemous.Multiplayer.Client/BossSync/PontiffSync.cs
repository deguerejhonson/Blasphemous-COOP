using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.BossFight;
using Gameplay.GameControllers.Bosses.PontiffGiant;
using Gameplay.GameControllers.Bosses.PontiffHusk;
using Gameplay.GameControllers.Bosses.PontiffOldman;
using Gameplay.GameControllers.Bosses.PontiffSword;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using HutongGames.PlayMaker;
using NodeCanvas.Framework;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

internal static class PontiffSync
{
    private const string OldmanRoom = Protocol.PontiffOldmanRoom;
    private const string GiantRoom = Protocol.PontiffGiantRoom;
    private const string OldmanRushRoom = Protocol.PontiffOldmanRushRoom;
    private const string GiantRushRoom = Protocol.PontiffGiantRushRoom;
    private const string SentinelRoom = Protocol.PontiffSentinelRoom;
    private const string PhaseExitState = "Give control back";
    private static readonly HashSet<string> ReadyGuests = new();
    private static readonly Action<PontiffHuskBossBehaviour> LaunchSentinelAttack =
        AccessTools.MethodDelegate<Action<PontiffHuskBossBehaviour>>(
            AccessTools.DeclaredMethod(typeof(PontiffHuskBossBehaviour), "LaunchAutomaticAction"));

    private static BossFightManager _fight;
    private static GraphOwner _pendingTree;
    private static Fsm _heldExit;
    private static FsmState _heldExitState;
    private static FsmState _previousExitState;
    private static bool _allowGiantIntro, _giantIntroRequested, _giantIntroStarted;
    private static bool _localReady, _combatStarted, _openAttackPending, _phaseExitAuthorized;
    private static float _nextReady;

    private static string Room => Core.LevelManager?.currentLevel?.LevelName;
    internal static string EffectPrefix => Protocol.PontiffEffectPrefix + Room + "/";
    private static bool IsHost => Main.Multiplayer.SteamSessionManager.IsHost;
    internal static bool InCoop => Main.Multiplayer?.NetworkManager.IsConnected == true && Protocol.IsPontiffRoom(Room);

    internal static bool IsEncounter(BossFightManager fight) => InCoop && fight != null && IsRoomBoss(fight.Boss);

    private static bool IsRoomBoss(Enemy boss) => Room switch
    {
        OldmanRoom or OldmanRushRoom => boss is PontiffOldman,
        GiantRoom or GiantRushRoom => boss is PontiffGiant,
        SentinelRoom => boss is PontiffHuskBoss,
        _ => false
    };

    internal static BossFightManager FindFight()
    {
        if (!InCoop)
            return null;
        if (_fight != null && _fight.gameObject.scene.isLoaded &&
            BreakableSyncManager.IsRoomLayer(Room, _fight.gameObject.scene.name))
            return _fight;
        foreach (var fight in Resources.FindObjectsOfTypeAll<BossFightManager>())
            if (fight != null && IsRoomBoss(fight.Boss) && fight.gameObject.scene.isLoaded &&
                BreakableSyncManager.IsRoomLayer(Room, fight.gameObject.scene.name))
                return _fight = fight;
        return null;
    }

    private static bool IsMachine(Fsm fsm) => InCoop && fsm?.Owner is PlayMakerFSM machine &&
        machine.gameObject.name == (Room == SentinelRoom ? "BossTrigger" : "BossFight") &&
        BreakableSyncManager.IsRoomLayer(Room, machine.gameObject.scene.name) &&
        (Room is not (GiantRoom or GiantRushRoom) || fsm.GetState("Wait for Pontiff death") != null);

    internal static bool IsPresentation(FsmState state) => state != null && IsMachine(state.Fsm) &&
        state.Name == (Room switch
        {
            OldmanRoom => "BlockPlayerInput",
            GiantRoom => "Wait for transition to finish",
            OldmanRushRoom or GiantRushRoom => "Input Block",
            SentinelRoom => "Block player 2",
            _ => null
        });

    internal static bool PresentationNeedsLocalPrelude => Room is GiantRoom or OldmanRushRoom or GiantRushRoom;

    internal static bool IsCombatState(FsmState state) => state != null && IsMachine(state.Fsm) &&
        state.Name == (Room is OldmanRoom or GiantRoom ? "StartBossfight" : "Activate boss");

    internal static bool IsWaitingForCombat(BossFightManager fight) =>
        IsEncounter(fight) && fight.IsFightStarted && !_combatStarted;

    internal static bool CanReleaseCombat(BossFightManager fight)
    {
        if (!IsEncounter(fight) || _combatStarted)
            return true;
        if (fight.Boss is PontiffGiant)
            _giantIntroRequested = true;
        _localReady |= BossNativePresentation.HasFinished(fight.Boss);
        if (!_localReady)
            return false;

        if (!IsHost)
        {
            if (Time.unscaledTime >= _nextReady)
            {
                _nextReady = Time.unscaledTime + 1f;
                Main.Multiplayer.NetworkManager.SendBossProximityReady(Room, BossSyncManager.GetBossId(fight.Boss), true);
            }
            return true;
        }

        var multiplayer = Main.Multiplayer;
        foreach (var player in multiplayer.OtherPlayerManager.AllConnectedPlayers)
        {
            if (player == null || player.Team != multiplayer.PlayerTeam || multiplayer.WorldResetManager.IsTeammateDead(player.Name))
                continue;
            if (player.CurrentScene != Room || player.IsWatchingOtherRoom || !ReadyGuests.Contains(player.Name))
                return false;
        }
        return true;
    }

    internal static void ReceiveReady(string playerName, string scene, string bossId, bool ready)
    {
        if (!InCoop || !IsHost || scene != Room || FindFight()?.Boss is not Enemy boss ||
            BossSyncManager.GetBossId(boss) != bossId)
            return;
        var player = Main.Multiplayer.OtherPlayerManager.FindConnectedPlayer(playerName);
        if (player == null || player.Team != Main.Multiplayer.PlayerTeam || player.CurrentScene != Room || player.IsWatchingOtherRoom)
            return;
        if (ready)
        {
            if (ReadyGuests.Add(playerName))
                ModLog.Info($"[CoopDiag][Pontiff] {playerName} finished the presentation for {bossId}");
        }
        else
            ReadyGuests.Remove(playerName);
    }

    internal static void Update(BossFightManager fight)
    {
        if (!IsEncounter(fight))
            return;
        if (_giantIntroRequested && !_giantIntroStarted && fight.Boss is PontiffGiant giant &&
            giant.Behaviour != null && giant.Behaviour.isActiveAndEnabled && giant.Behaviour.PontiffGiant == giant)
        {
            _giantIntroStarted = true;
            _allowGiantIntro = true;
            try
            {
                giant.Behaviour.StartIntroSequence();
            }
            finally
            {
                _allowGiantIntro = false;
            }
        }
        if (!_combatStarted && fight.IsFightStarted && CanReleaseCombat(fight))
        {
            _combatStarted = true;
            ModLog.Info($"[CoopDiag][Pontiff] Native combat started for {BossSyncManager.GetBossId(fight.Boss)}");
        }
    }

    internal static void ResumeAttacks(BossFightManager fight)
    {
        if (!_combatStarted || !IsEncounter(fight))
            return;
        var tree = _pendingTree;
        _pendingTree = null;
        if (tree != null && !fight.Boss.Dead)
            tree.StartBehaviour();
        if (_openAttackPending && fight.Boss is PontiffHuskBoss sentinel && !sentinel.Dead)
        {
            _openAttackPending = false;
            LaunchSentinelAttack(sentinel.Behaviour);
        }
    }

    internal static bool IsBoss(Enemy boss) => InCoop && IsRoomBoss(boss);

    internal static bool CanChooseAttack(Component behaviour)
    {
        if (!_combatStarted && IsHost && behaviour is PontiffHuskBossBehaviour)
            _openAttackPending = true;
        return _combatStarted && IsHost;
    }

    internal static bool InterceptGiantIntro(Component component) =>
        component is PontiffGiantBehaviour && InCoop && Room is GiantRoom or GiantRushRoom;

    internal static bool MayStartGiantIntro => _allowGiantIntro;

    [HarmonyPatch(typeof(FsmState), nameof(FsmState.OnEnter))]
    private static class BeginGiantIntro
    {
        private static void Postfix(FsmState __instance)
        {
            if (IsMachine(__instance.Fsm) &&
                ((Room == GiantRoom && __instance.Name == "Remove transition and Pontiff appear action") ||
                 (Room == GiantRushRoom && __instance.Name == "Activate boss intro")))
                _giantIntroRequested = true;
        }
    }

    [HarmonyPatch]
    private static class IntroHandoff
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.EnumeratorMoveNext(
                AccessTools.DeclaredMethod(typeof(PontiffOldmanBehaviour), "IntroSequenceCoroutine"));
            yield return AccessTools.EnumeratorMoveNext(
                AccessTools.DeclaredMethod(typeof(PontiffGiantBehaviour), "IntroSequenceCoroutine"));
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions,
            MethodBase __originalMethod)
        {
            var owner = AccessTools.DeclaredField(__originalMethod.DeclaringType, "$this");
            var wait = AccessTools.DeclaredMethod(owner.FieldType, "StartWaitingPeriod", new[] { typeof(float) });
            var complete = AccessTools.DeclaredMethod(typeof(IntroHandoff), nameof(Complete));
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(wait))
                {
                    // The native wait stops this iterator when it replaces the current coroutine.
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instruction);
                    yield return new CodeInstruction(OpCodes.Ldfld, owner);
                    yield return new CodeInstruction(OpCodes.Call, complete);
                }
                yield return instruction;
            }
        }

        private static void Complete(Component behaviour)
        {
            if (!InCoop)
                return;

            Enemy boss = behaviour switch
            {
                PontiffOldmanBehaviour oldman => oldman.PontiffOldman,
                PontiffGiantBehaviour giant => giant.PontiffGiant,
                _ => null
            };
            if (boss == null || boss.Dead || FindFight()?.Boss != boss)
                return;

            BossNativePresentation.EndIntro(boss);
            if (!_localReady)
                ModLog.Info($"[CoopDiag][Pontiff] Local native presentation finished for {BossSyncManager.GetBossId(boss)}");
            _localReady = true;
        }
    }

    [HarmonyPatch]
    private static class HoldAttackTree
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var method in AccessTools.GetDeclaredMethods(typeof(GraphOwner)))
                if (method.Name == "StartBehaviour" && !method.IsStatic && method.GetMethodBody() != null)
                    yield return method;
        }

        private static bool Prefix(GraphOwner __instance)
        {
            if (!InCoop || EnemyNativeEffects.FindOwner(__instance) is not (PontiffOldman or PontiffGiant))
                return true;
            if (!IsHost)
                return false;
            if (_combatStarted)
                return true;
            _pendingTree = __instance;
            return false;
        }
    }

    internal static bool HoldPhaseExit(Fsm fsm, FsmState state, ref FsmState queuedState)
    {
        if (Room != OldmanRoom || state?.Name != PhaseExitState || !IsMachine(fsm))
            return false;
        if (IsHost)
        {
            if (!_phaseExitAuthorized)
            {
                _phaseExitAuthorized = true;
                Main.Multiplayer.NetworkManager.SendPlayerAudio(Protocol.PontiffEffectPrefix + OldmanRoom + "/advance");
            }
            return false;
        }
        if (_phaseExitAuthorized)
            return false;
        _heldExit = fsm;
        _heldExitState = state;
        _previousExitState = fsm.ActiveState;
        if (queuedState == state)
            queuedState = null;
        return true;
    }

    internal static bool ReceivePhaseExit(string sender, string message)
    {
        if (message != Protocol.PontiffEffectPrefix + OldmanRoom + "/advance")
            return false;
        if (!InCoop || Room != OldmanRoom || IsHost)
            return true;

        _phaseExitAuthorized = true;
        var fight = FindFight();
        if (fight?.Boss is PontiffOldman boss && !boss.Dead && fight.IsFightStarted)
            Main.Multiplayer.BossSyncManager.ReceiveBossDamage(sender, Room, BossSyncManager.GetBossId(boss),
                Mathf.Max(1f, boss.CurrentLife + boss.Stats.Defense.Final), true, null);

        var fsm = _heldExit;
        var state = _heldExitState;
        var previous = _previousExitState;
        _heldExit = null;
        _heldExitState = null;
        _previousExitState = null;
        if (fsm?.Owner != null && state != null && fsm.ActiveState == previous)
            fsm.SwitchState(state);
        return true;
    }

    internal static SpriteRenderer SwordSprite(PontiffSword sword) =>
        sword.SpriteRenderer != null ? sword.SpriteRenderer : sword.GetComponentInChildren<SpriteRenderer>(true);

    internal static Animator SwordAnimator(PontiffSword sword) =>
        sword.Animator != null ? sword.Animator : sword.GetComponentInChildren<Animator>(true);

    internal static void ApplySwordPose(PontiffSword sword, BossSyncManager.BossState state)
    {
        bool active = (state.Visual & 2) != 0;
        if (active && state.Life > 0f && sword.Dead)
            sword.Revive();
        if (sword.gameObject.activeSelf != active)
            sword.gameObject.SetActive(active);
        if (!active)
            return;

        sword.transform.SetPositionAndRotation(state.Position, state.Rotation);
        if (!sword.Dead && state.Life > 0f)
            sword.CurrentLife = state.Life;
        var renderer = SwordSprite(sword);
        if (renderer != null && (state.Visual & 8) != 0)
        {
            renderer.flipX = (state.Visual & 1) != 0;
            renderer.enabled = (state.Visual & 4) != 0;
        }
        var collider = sword.DamageArea?.DamageAreaCollider;
        if (collider != null && (state.Visual & 16) != 0)
            collider.enabled = (state.Visual & 32) != 0;

        var animator = SwordAnimator(sword);
        if (animator == null || !animator.isActiveAndEnabled || state.AnimationHash == 0 ||
            !animator.HasState(0, state.AnimationHash))
            return;
        var current = animator.GetCurrentAnimatorStateInfo(0);
        if (current.fullPathHash != state.AnimationHash || Mathf.Abs(current.normalizedTime - state.AnimationTime) > 0.2f)
            animator.Play(state.AnimationHash, 0, state.AnimationTime);
    }

    [HarmonyPatch(typeof(PontiffSwordBehaviour), "UpdateFlyingAround")]
    private static class SwordFlight
    {
        private static bool Prefix() => !InCoop || IsHost || !_combatStarted;
    }

    internal static void ClearRoom()
    {
        ReadyGuests.Clear();
        _fight = null;
        _pendingTree = null;
        _heldExit = null;
        _heldExitState = null;
        _previousExitState = null;
        _allowGiantIntro = _giantIntroRequested = _giantIntroStarted = false;
        _localReady = _combatStarted = _openAttackPending = _phaseExitAuthorized = false;
        _nextReady = 0f;
    }
}
