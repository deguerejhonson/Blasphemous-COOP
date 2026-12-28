using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Blasphemous.ModdingAPI;
using Framework.Managers;
using Gameplay.GameControllers.AnimationBehaviours.Enemies.Bosses.Crisanta;
using Gameplay.GameControllers.Bosses.BossFight;
using Gameplay.GameControllers.Bosses.CommonAttacks;
using Gameplay.GameControllers.Bosses.Crisanta;
using Gameplay.GameControllers.Bosses.Quirce.Attack;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using NodeCanvas.Framework;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

internal static class CrisantaSync
{
    internal const string CampaignRoom = "D06Z01S25";
    internal const string BossRushRoom = "D22Z01S09";
    internal const string ReduxRushRoom = "D22Z01S19";
    internal const string ReadyPrefix = "coop/crisanta/ready/";
    private const string NormalId = "BS16:crisanta";
    private const string ReduxId = "BS16:redux";

    private const float ReadyRetryInterval = 1f;
    private static readonly Dictionary<string, HashSet<string>> ReadyPlayers = new();
    private static readonly Dictionary<string, float> NextReady = new();
    private static readonly HashSet<BossFightManager> LocalIntros = new();
    private static readonly Dictionary<BossFightManager, bool> PendingStarts = new();
    private static GraphOwner _pendingAttackTree;
    private static CrisantaBehaviour _pendingReduxOpening;
    private static readonly AccessTools.FieldRef<CrisantaBehaviour, BossAreaSummonAttack> Lightning =
        AccessTools.FieldRefAccess<CrisantaBehaviour, BossAreaSummonAttack>("lightningAttack");
    private static readonly AccessTools.FieldRef<CrisantaBehaviour, BossAreaSummonAttack> InstantLightning =
        AccessTools.FieldRefAccess<CrisantaBehaviour, BossAreaSummonAttack>("instantLightningAttack");
    private static readonly AccessTools.FieldRef<CrisantaBehaviour, BossAreaSummonAttack> DramaLightning =
        AccessTools.FieldRefAccess<CrisantaBehaviour, BossAreaSummonAttack>("dramaLightningAttack");
    private static readonly AccessTools.FieldRef<CrisantaBehaviour, BossStraightProjectileAttack> Blade =
        AccessTools.FieldRefAccess<CrisantaBehaviour, BossStraightProjectileAttack>("bladeAttack");
    private static readonly AccessTools.FieldRef<CrisantaBehaviour, BossStraightProjectileAttack> Arcs =
        AccessTools.FieldRefAccess<CrisantaBehaviour, BossStraightProjectileAttack>("arcProjectiles");

    private struct Pose
    {
        internal float Time;
        internal int Animation;
        internal float Phase;
        internal byte Visual;
    }

    private static readonly Queue<Pose> Poses = new();
    private static Crisanta _replica;
    private static Animator _animator;
    private static RemoteTransformSmoother _motion;
    private static bool _fireEvents;
    private static bool _applyRootMotion;
    private static bool _pausedTree;
    private static float _receivedAt;

    internal static bool IsRoom(string scene) =>
        scene == CampaignRoom || scene == BossRushRoom || scene == ReduxRushRoom;

    private static string CurrentRoom => Core.LevelManager?.currentLevel?.LevelName;
    private static bool InCoop => IsRoom(CurrentRoom) && Main.Multiplayer?.NetworkManager.IsConnected == true;

    internal static string GetFightId(Crisanta boss) => boss.IsCrisantaRedux ? ReduxId : NormalId;

    internal static BossFightManager FindFight(bool redux) =>
        BossSyncManager.FindFight(CurrentRoom, redux ? ReduxId : NormalId);

    internal static bool IsEncounter(BossFightManager fight) => InCoop && fight?.Boss is Crisanta;

    internal static bool BeginLocalIntro(BossFightManager fight)
    {
        if (!LocalIntros.Add(fight))
            return false;

        ModLog.Info($"[CoopDiag][Crisanta] Started local introduction for {BossSyncManager.GetBossId(fight.Boss)}");
        return true;
    }

    internal static bool HasSentCombatReady(BossFightManager fight) =>
        fight?.Boss != null && NextReady.ContainsKey(BossSyncManager.GetBossId(fight.Boss));

    internal static bool CanReleaseCombat(BossFightManager fight)
    {
        var boss = fight.Boss;
        var local = Core.Logic?.Penitent;
        if (boss == null || boss.Dead || local == null || local.Dead || !LocalIntros.Contains(fight) ||
            BossNativePresentation.IsPlaying(boss))
            return false;

        string id = BossSyncManager.GetBossId(boss);
        var multiplayer = Main.Multiplayer;
        var sync = multiplayer.BossSyncManager;
        if (!multiplayer.SteamSessionManager.IsHost)
        {
            if (sync.HasHostCombatAuthorization(fight))
                return true;
            if (!NextReady.TryGetValue(id, out float retryAt) || Time.unscaledTime >= retryAt)
            {
                multiplayer.NetworkManager.SendPlayerAudio(ReadyPrefix + id);
                if (!NextReady.ContainsKey(id))
                    ModLog.Info($"[CoopDiag][Crisanta] Local presentation complete for {id}; waiting for host combat start");
                NextReady[id] = Time.unscaledTime + ReadyRetryInterval;
            }
            return false;
        }

        ReadyPlayers.TryGetValue(id, out var ready);
        bool partyReady = true;
        foreach (var status in multiplayer.OtherPlayerManager.AllConnectedPlayers)
        {
            if (status == null || status.Team != multiplayer.PlayerTeam || status.Name == multiplayer.PlayerName)
                continue;
            bool dead = multiplayer.WorldResetManager.IsTeammateDead(status.Name);
            if (status.CurrentScene != CurrentRoom || status.IsWatchingOtherRoom || dead)
            {
                ready?.Remove(status.Name);
                if (!dead)
                    partyReady = false;
            }
            else if (ready?.Contains(status.Name) != true)
                partyReady = false;
        }
        if (partyReady)
            sync.CommitNativeArena(fight);
        return partyReady;
    }

    internal static bool InterceptFightStart(BossFightManager fight, bool showLifeBar)
    {
        if (fight.IsFightStarted)
            return false;
        if (CanReleaseCombat(fight))
        {
            PendingStarts.Remove(fight);
            return true;
        }

        if (!PendingStarts.ContainsKey(fight))
        {
            PendingStarts.Add(fight, showLifeBar);
            ModLog.Info($"[CoopDiag][Crisanta] Held native combat call for {BossSyncManager.GetBossId(fight.Boss)}");
        }
        return false;
    }

    internal static void UpdatePendingStarts()
    {
        if (PendingStarts.Count == 0)
            return;

        foreach (var fight in new List<BossFightManager>(PendingStarts.Keys))
        {
            if (!IsEncounter(fight) || fight.IsFightStarted || fight.Boss.Dead)
            {
                PendingStarts.Remove(fight);
                continue;
            }
            if (!CanReleaseCombat(fight))
                continue;

            bool showLifeBar = PendingStarts[fight];
            PendingStarts.Remove(fight);
            fight.StartBossFight(showLifeBar);
        }
    }

    internal static void ResumeAttacks(BossFightManager fight)
    {
        if (!IsEncounter(fight) || fight.Boss is not Crisanta boss || boss.Dead)
            return;

        var behaviour = boss.Behaviour;
        var tree = _pendingAttackTree;
        if (tree != null && tree == BossNativePresentation.GetBehaviourTree(behaviour))
        {
            _pendingAttackTree = null;
            tree.StartBehaviour();
            ModLog.Info($"[CoopDiag][Crisanta] Released combat behaviour for {GetFightId(boss)}");
        }

        if (_pendingReduxOpening != null && _pendingReduxOpening == behaviour)
        {
            _pendingReduxOpening = null;
            behaviour.LaunchAction(CrisantaBehaviour.Crisanta_ATTACKS.DOWNWARDS_SLASH);
            ModLog.Info("[CoopDiag][Crisanta] Released Redux opening attack");
        }
    }

    [HarmonyPatch]
    private static class NativeIntroCombat
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.EnumeratorMoveNext(
                AccessTools.DeclaredMethod(typeof(CrisantaBehaviour), "IntroSequenceCoroutine"));
            yield return AccessTools.EnumeratorMoveNext(
                AccessTools.DeclaredMethod(typeof(CrisantaBehaviour), "ReduxIntroSequenceCoroutine"));
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var start = AccessTools.DeclaredMethod(typeof(GraphOwner), nameof(GraphOwner.StartBehaviour), Type.EmptyTypes);
            var launch = AccessTools.DeclaredMethod(typeof(CrisantaBehaviour), nameof(CrisantaBehaviour.LaunchAction));
            var holdTree = AccessTools.DeclaredMethod(typeof(NativeIntroCombat), nameof(DeferAttackTree));
            var holdOpening = AccessTools.DeclaredMethod(typeof(NativeIntroCombat), nameof(DeferOpeningAttack));
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(start))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = holdTree;
                }
                else if (instruction.Calls(launch))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = holdOpening;
                }
                yield return instruction;
            }
        }

        private static void DeferAttackTree(GraphOwner tree)
        {
            if (!InCoop)
                tree.StartBehaviour();
            else if (Main.Multiplayer.SteamSessionManager.IsHost)
                _pendingAttackTree = tree;
        }

        private static void DeferOpeningAttack(CrisantaBehaviour behaviour, CrisantaBehaviour.Crisanta_ATTACKS attack)
        {
            if (!InCoop)
                behaviour.LaunchAction(attack);
            else if (Main.Multiplayer.SteamSessionManager.IsHost)
                _pendingReduxOpening = behaviour;
        }
    }

    internal static void ReceiveReady(string player, string id)
    {
        if (!InCoop || !Main.Multiplayer.SteamSessionManager.IsHost || (id != NormalId && id != ReduxId))
            return;

        var multiplayer = Main.Multiplayer;
        var sender = multiplayer.OtherPlayerManager.FindConnectedPlayer(player);
        if (sender == null || sender.Team != multiplayer.PlayerTeam || sender.CurrentScene != CurrentRoom ||
            sender.IsWatchingOtherRoom)
            return;

        if (!ReadyPlayers.TryGetValue(id, out var ready))
            ReadyPlayers.Add(id, ready = new HashSet<string>());
        if (ready.Add(player))
            ModLog.Info($"[CoopDiag][Crisanta] {player} reached the start of {id}");
    }

    internal static bool IsDamageLocked(Enemy enemy) =>
        InCoop && enemy is Crisanta boss && FindFight(boss.IsCrisantaRedux)?.IsFightStarted != true;

    private static bool CanRunAttack(CrisantaBehaviour behaviour)
    {
        if (!InCoop || behaviour.Crisanta == null)
            return true;
        var fight = FindFight(behaviour.Crisanta.IsCrisantaRedux);
        return fight?.Boss == behaviour.Crisanta && fight.IsFightStarted && Main.Multiplayer.SteamSessionManager.IsHost &&
            !BossNativePresentation.IsPlaying(behaviour.Crisanta);
    }

    [HarmonyPatch(typeof(CrisantaBehaviour), nameof(CrisantaBehaviour.LaunchRandomAction))]
    private static class AttackChoice
    {
        private static bool Prefix(CrisantaBehaviour __instance) => CanRunAttack(__instance);
    }

    [HarmonyPatch(typeof(CrisantaBehaviour), nameof(CrisantaBehaviour.LaunchAction))]
    private static class AttackLaunch
    {
        private static bool Prefix(CrisantaBehaviour __instance, CrisantaBehaviour.Crisanta_ATTACKS __0) =>
            __0 == CrisantaBehaviour.Crisanta_ATTACKS.DEATH || __0 == CrisantaBehaviour.Crisanta_ATTACKS.UNSEAL ||
            CanRunAttack(__instance);
    }

    [HarmonyPatch(typeof(CrisantaBehaviour), nameof(CrisantaBehaviour.Death))]
    private static class NativeDeath
    {
        private static void Prefix(CrisantaBehaviour __instance) => PrepareDeath(__instance.Crisanta);
    }

    internal static void PrepareDeath(Enemy actor)
    {
        if (_replica != null && ReferenceEquals(_replica, actor))
            ClearReplica(resumeTree: false);
    }

    internal static bool ApplyHostPose(Crisanta boss, Vector3 position, Quaternion rotation,
        byte visual, int animation, float phase, float receivedAt)
    {
        if (!InCoop || boss == null || boss.Dead || !boss.gameObject.activeInHierarchy ||
            (visual & 2) == 0 || BossNativePresentation.IsPlaying(boss))
            return false;

        if (_replica != boss)
        {
            ClearReplica(resumeTree: true);
            _replica = boss;
            _motion = boss.GetComponent<RemoteTransformSmoother>() ??
                boss.gameObject.AddComponent<RemoteTransformSmoother>();
            _motion.SetManualUpdate(true);
            _animator = boss.Animator;
            if (_animator != null)
            {
                _fireEvents = _animator.fireEvents;
                _applyRootMotion = _animator.applyRootMotion;
                _animator.fireEvents = false;
                _animator.applyRootMotion = false;
            }
            if (BossNativePresentation.GetBehaviourTree(boss.Behaviour)?.isRunning == true)
            {
                boss.Behaviour.PauseBehaviour();
                _pausedTree = true;
            }
            ModLog.Info($"[CoopDiag][Crisanta] Playing host combat for {BossSyncManager.GetBossId(boss)}");
        }

        if (_receivedAt != receivedAt)
        {
            _receivedAt = receivedAt;
            bool reset = _motion.SetSnapshotTarget(position, rotation, boss.transform.localScale, localPosition: false,
                sampleInterval: BossSyncManager.StateSendInterval, interpolationDelay: 0.08f,
                snapDistance: 3f, receivedAt: receivedAt, extrapolate: false);
            var pose = new Pose { Time = _motion.LatestSampleTime, Animation = animation, Phase = phase, Visual = visual };
            if (reset)
            {
                Poses.Clear();
                ApplyPose(boss, pose);
            }
            else
            {
                Poses.Enqueue(pose);
                if (Poses.Count > 8)
                    Poses.Dequeue();
            }
        }

        _motion.Advance();
        Pose? next = null;
        while (Poses.Count > 0 && Poses.Peek().Time <= _motion.RenderTime)
            next = Poses.Dequeue();
        if (next.HasValue)
            ApplyPose(boss, next.Value);
        return true;
    }

    private static void ApplyPose(Crisanta boss, Pose pose)
    {
        boss.IsGuarding = (pose.Visual & 16) != 0;
        if (_animator != null && _animator.isActiveAndEnabled && _animator.runtimeAnimatorController != null &&
            pose.Animation != 0 && _animator.HasState(0, pose.Animation))
        {
            _animator.Play(pose.Animation, 0, pose.Phase);
            _animator.Update(0f);
        }
        if (boss.SpriteRenderer != null && (pose.Visual & 8) != 0)
        {
            boss.SpriteRenderer.flipX = (pose.Visual & 1) != 0;
            boss.SpriteRenderer.enabled = (pose.Visual & 4) != 0;
        }
    }

    internal static bool IsAuthority(Enemy boss) =>
        boss is Crisanta crisanta && InCoop && EnemySync.HasAuthoritativeTargets &&
        Main.Multiplayer.SteamSessionManager.IsHost && FindFight(crisanta.IsCrisantaRedux)?.IsFightStarted == true;

    internal static Crisanta AttackOwner(Component attack)
    {
        if (!InCoop || attack == null || (attack is not BossAreaSummonAttack && attack is not BossStraightProjectileAttack))
            return null;
        return OwnsAttack(FindFight(redux: true)?.Boss as Crisanta, attack) ??
            OwnsAttack(FindFight(redux: false)?.Boss as Crisanta, attack);
    }

    private static Crisanta OwnsAttack(Crisanta boss, Component attack)
    {
        if (boss == null || boss.Dead || !boss.gameObject.activeInHierarchy || boss.Behaviour == null)
            return null;
        var behaviour = boss.Behaviour;
        bool owns = attack is BossAreaSummonAttack area
            ? area == Lightning(behaviour) || area == InstantLightning(behaviour) || area == DramaLightning(behaviour)
            : attack == Blade(behaviour) || attack == Arcs(behaviour);
        return owns ? boss : null;
    }

    [HarmonyPatch]
    private static class ReplicaAnimationCallbacks
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var type in new[] { typeof(CrisantaBlinkInBehaviour), typeof(CrisantaBlinkOutBehaviour),
                typeof(CrisantaGuardBehaviour), typeof(CrisantaHurtBehaviour), typeof(CrisantaMeleeAttackBehaviour) })
                foreach (var method in AccessTools.GetDeclaredMethods(type))
                    if (method.Name == "OnStateEnter" || method.Name == "OnStateExit" || method.Name == "OnStateUpdate")
                        yield return method;
        }

        private static bool Prefix(Animator __0) => _animator != __0;
    }

    [HarmonyPatch(typeof(BossAreaSummonAttack), "InstantiateArea")]
    private static class RelayArea
    {
        private static void Postfix(BossAreaSummonAttack __instance, GameObject __0, GameObject __result)
        {
            var owner = EnemyNativeEffects.FindOwner(__instance) as Crisanta ?? AttackOwner(__instance);
            if (IsAuthority(owner))
                EnemyProjectileSync.ObserveNativeEffect(owner, __result, __0, fastParticles: true);
        }
    }

    internal static void ClearRoom()
    {
        ReadyPlayers.Clear();
        NextReady.Clear();
        LocalIntros.Clear();
        PendingStarts.Clear();
        _pendingAttackTree = null;
        _pendingReduxOpening = null;
        ClearReplica(resumeTree: true);
    }

    private static void ClearReplica(bool resumeTree)
    {
        if (_animator != null)
        {
            _animator.fireEvents = _fireEvents;
            _animator.applyRootMotion = _applyRootMotion;
        }
        if (_motion != null)
            _motion.Stop();
        if (resumeTree && _pausedTree && _replica != null && !_replica.Dead && _replica.isActiveAndEnabled)
            _replica.Behaviour?.StartBehaviour();
        _animator = null;
        _motion = null;
        _replica = null;
        _pausedTree = false;
        _receivedAt = float.NegativeInfinity;
        Poses.Clear();
    }
}
