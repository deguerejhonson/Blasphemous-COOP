using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Common;
using Framework.FrameworkCore.Attributes.Logic;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.BossFight;
using Gameplay.GameControllers.Bosses.PietyMonster;
using Gameplay.GameControllers.Bosses.PietyMonster.Animation;
using Gameplay.GameControllers.Bosses.PietyMonster.Attack;
using Gameplay.GameControllers.Bosses.PietyMonster.IA;
using Gameplay.GameControllers.Bosses.PietyMonster.ThornProjectile;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Entities.Weapon;
using HarmonyLib;
using NodeCanvas.Framework;
using NodeCanvas.Tasks.Conditions;
using ParadoxNotion;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

[HarmonyPatch]
internal static class TenPiedadSync
{
    private const float SampleInterval = 0.08f;
    private const float ReadyRetryInterval = 1f;
    private const byte BodyBarrierPresent = 16;
    private const byte BodyBarrierEnabled = 32;
    private static readonly string[] NativeAttackEvents =
    {
        nameof(PietyAnimatorBridge.StompAttack), nameof(PietyAnimatorBridge.ClawAttack),
        nameof(PietyAnimatorBridge.SmashAttack), nameof(PietyAnimatorBridge.LaunchRoots),
        nameof(PietyAnimatorBridge.LaunchDominoRoots), nameof(PietyAnimatorBridge.Spit),
        nameof(PietyAnimatorBridge.DestroyBushes)
    };

    private struct Frame
    {
        internal float Timestamp;
        internal int Animation;
        internal float Phase;
        internal byte Visual;
    }

    private static readonly Queue<Frame> Frames = new();
    private static readonly HashSet<string> ReadyGuests = new();
    private static readonly AccessTools.FieldRef<PietyMonsterBehaviour, PietyMonster> PietyOwner =
        AccessTools.FieldRefAccess<PietyMonsterBehaviour, PietyMonster>("_pietyMonster");
    private static PietyMonster _replica;
    private static PietyMonster _feetSensorOwner;
    private static Collider2D _feetSensor;
    private static RemoteTransformSmoother _motion;
    private static Animator _animator;
    private static bool _fireEvents;
    private static bool _applyRootMotion;
    private static bool _pausedTree;
    private static bool _hasBodyBarrierState;
    private static float _lastReceived = float.NegativeInfinity;
    private static float _nextReady;

    private static string Room => Core.LevelManager?.currentLevel?.LevelName;
    private static bool InRoom => Protocol.IsTenPiedadRoom(Room) &&
        Main.Multiplayer?.NetworkManager?.IsConnected == true;

    internal static bool IsEncounter(BossFightManager fight) =>
        InRoom && fight != null && fight.Boss is PietyMonster;

    private static bool IsGuest => InRoom && Main.Multiplayer.SteamSessionManager?.IsHost == false;

    private static bool IsAuthority(PietyMonster boss) =>
        boss != null && InRoom && Main.Multiplayer.SteamSessionManager?.IsHost == true;

    private static bool IsReplica(PietyMonster boss) => IsGuest && boss != null && boss == _replica && !boss.Dead;

    internal static byte PackBodyBarrier(PietyMonster boss)
    {
        if (!IsAuthority(boss) || boss.BodyBarrier?.BossBodyBarrierCollider is not BoxCollider2D collider || collider == null)
            return 0;
        return collider.enabled && collider.gameObject.activeInHierarchy
            ? (byte)(BodyBarrierPresent | BodyBarrierEnabled)
            : BodyBarrierPresent;
    }

    internal static bool CanStartCombat()
    {
        if (!InRoom || Main.Multiplayer.SteamSessionManager?.IsHost != true)
            return true;

        var multiplayer = Main.Multiplayer;
        bool ready = true;
        foreach (var player in multiplayer.OtherPlayerManager.AllConnectedPlayers)
        {
            if (player == null || player.Team != multiplayer.PlayerTeam || player.Name == multiplayer.PlayerName)
                continue;

            if (player.CurrentScene != Room || player.IsWatchingOtherRoom)
                ReadyGuests.Remove(player.Name);
            if (!multiplayer.WorldResetManager.IsTeammateDead(player.Name) && !ReadyGuests.Contains(player.Name))
                ready = false;
        }
        return ready;
    }

    internal static void ReceiveGuestReady(string playerName, bool ready)
    {
        if (!InRoom || Main.Multiplayer.SteamSessionManager?.IsHost != true)
            return;

        var multiplayer = Main.Multiplayer;
        var player = multiplayer.OtherPlayerManager.FindConnectedPlayer(playerName);
        if (player == null || player.Team != multiplayer.PlayerTeam || player.CurrentScene != Room ||
            player.IsWatchingOtherRoom)
            return;

        if (!ready)
            ReadyGuests.Remove(playerName);
        else if (ReadyGuests.Add(playerName))
            ModLog.Info($"[CoopDiag][TenPiedad] {playerName} finished the presentation");
    }

    internal static void UpdateGuestReady(BossFightManager fight)
    {
        if (!IsGuest || fight.Boss is not PietyMonster boss || boss.Dead ||
            _lastReceived != float.NegativeInfinity || Time.unscaledTime < _nextReady)
            return;

        PrepareReplica(boss);
        _nextReady = Time.unscaledTime + ReadyRetryInterval;
        Main.Multiplayer.NetworkManager.SendBossProximityReady(Room, Protocol.TenPiedadBossId, true);
    }

    internal static PietyMonster DamageOwner(Entity entity, GameObject source)
    {
        if (!InRoom)
            return null;
        if (entity is PietyMonster piety)
            return piety;
        if (source == null)
            return null;
        var weapon = source.GetComponentInParent<Weapon>();
        if (weapon is PietyRoot root && root.Manager != null)
            return root.Manager.PietyMonster;
        return (weapon != null ? weapon.WeaponOwner as PietyMonster : null) ??
            EnemyProjectileSync.GetHitOwner(source) as PietyMonster;
    }

    internal static void PrepareGuestCombat(BossFightManager fight)
    {
        if (fight?.Boss is PietyMonster boss)
            PrepareReplica(boss);
    }

    private static void PrepareReplica(PietyMonster boss)
    {
        if (!IsGuest || boss == null || boss.Dead || _replica == boss)
            return;

        ClearRoom();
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
        if (BossNativePresentation.GetBehaviourTree(boss.PietyBehaviour)?.isRunning == true)
        {
            boss.PietyBehaviour.PauseBehaviour();
            _pausedTree = true;
        }
        ModLog.Info("[CoopDiag][TenPiedad] Guest combat uses host authority");
    }

    internal static bool ApplyHostPose(PietyMonster boss, Vector3 position, Quaternion rotation,
        byte visual, int animation, float phase, float receivedAt)
    {
        if (!IsGuest || boss == null || boss.Dead || (visual & 2) == 0)
            return false;

        PrepareReplica(boss);
        if (!boss.gameObject.activeSelf)
            boss.gameObject.SetActive(true);
        if (receivedAt != _lastReceived)
        {
            if (_lastReceived == float.NegativeInfinity)
                ModLog.Info("[CoopDiag][TenPiedad] Received first host combat pose");
            _lastReceived = receivedAt;
            bool restart = _motion.SetSnapshotTarget(position, rotation, boss.transform.localScale,
                localPosition: false, sampleInterval: SampleInterval, interpolationDelay: SampleInterval,
                snapDistance: 5f, receivedAt: receivedAt, extrapolate: false);
            var frame = new Frame { Timestamp = _motion.LatestSampleTime, Animation = animation, Phase = phase, Visual = visual };
            if (restart)
            {
                Frames.Clear();
                ApplyFrame(boss, frame);
            }
            else
            {
                Frames.Enqueue(frame);
                if (Frames.Count > 8)
                    Frames.Dequeue();
            }
        }
        _motion.Advance();
        Frame? current = null;
        while (Frames.Count > 0 && Frames.Peek().Timestamp <= _motion.RenderTime)
            current = Frames.Dequeue();
        if (current.HasValue)
            ApplyFrame(boss, current.Value);
        return true;
    }

    private static void ApplyFrame(PietyMonster boss, Frame frame)
    {
        if (_animator != null && _animator.isActiveAndEnabled && _animator.runtimeAnimatorController != null &&
            _animator.layerCount > 0 && frame.Animation != 0 && !float.IsNaN(frame.Phase) &&
            !float.IsInfinity(frame.Phase) && _animator.HasState(0, frame.Animation))
        {
            _animator.Play(frame.Animation, 0, frame.Phase);
            _animator.Update(0f);
        }
        if (boss.SpriteRenderer != null && (frame.Visual & 8) != 0)
        {
            boss.SpriteRenderer.flipX = (frame.Visual & 1) != 0;
            boss.SpriteRenderer.enabled = (frame.Visual & 4) != 0;
        }
        if ((frame.Visual & BodyBarrierPresent) != 0 &&
            boss.BodyBarrier?.BossBodyBarrierCollider is BoxCollider2D barrier && barrier != null)
        {
            _hasBodyBarrierState = true;
            barrier.enabled = (frame.Visual & BodyBarrierEnabled) != 0;
        }
    }

    [HarmonyPatch]
    private static class ReplicaBodyBarrier
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(BossBodyBarrier), nameof(BossBodyBarrier.EnableCollider));
            yield return AccessTools.DeclaredMethod(typeof(BossBodyBarrier), nameof(BossBodyBarrier.DisableCollider));
        }

        private static bool Prefix(BossBodyBarrier __instance) =>
            !_hasBodyBarrierState || !IsReplica(_replica) || __instance != _replica.BodyBarrier;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(PietyMonster), "OnUpdate")]
    private static bool RunLocalBoss(PietyMonster __instance) => !IsReplica(__instance);

    [HarmonyPrefix, HarmonyPatch(typeof(PietyMonsterBehaviour), nameof(PietyMonsterBehaviour.OnUpdate))]
    private static bool RunLocalBehaviour(PietyMonster ____pietyMonster) => !IsReplica(____pietyMonster);

    [HarmonyPatch]
    private static class ReplicaBehaviourTree
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var method in AccessTools.GetDeclaredMethods(typeof(GraphOwner)))
                if (method.Name == nameof(GraphOwner.StartBehaviour) && !method.IsStatic)
                    yield return method;
        }

        private static bool Prefix(GraphOwner __instance)
        {
            if (!IsReplica(_replica) || BossNativePresentation.GetBehaviourTree(_replica.PietyBehaviour) != __instance)
                return true;

            // The room's BehaviourStart action still finishes and releases the camera and controls.
            _pausedTree = true;
            return false;
        }
    }

    [HarmonyPatch]
    private static class NativeAttack
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (string method in NativeAttackEvents)
                yield return AccessTools.DeclaredMethod(typeof(PietyAnimatorBridge), method);
        }

        private static bool Prefix(PietyAnimatorBridge __instance) => !IsReplica(__instance.PietyMonster);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(PietyRootsManager), nameof(PietyRootsManager.EnableNearestRoots))]
    private static void AimRoots(PietyRootsManager __instance)
    {
        var owner = __instance.PietyMonster;
        if (IsAuthority(owner) && owner.Target != null)
            __instance.Target = owner.Target;
    }

    [HarmonyPatch]
    private static class SpitTarget
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(PietySpitAttack), "OnUpdate");
            yield return AccessTools.DeclaredMethod(typeof(PietySpitAttack), nameof(PietySpitAttack.RefillSpitPositions));
            yield return AccessTools.DeclaredMethod(typeof(PietySpitAttack), nameof(PietySpitAttack.Spit));
        }

        private static void Prefix(PietySpitAttack __instance, PietyMonster ____pietyMonster)
        {
            if (NativeBossArenaSync.TenPiedadCombatReady && IsAuthority(____pietyMonster) && ____pietyMonster.Target != null)
                __instance.Target = ____pietyMonster.Target;
        }
    }

    [HarmonyPrefix, HarmonyPatch(typeof(ConditionTask), nameof(ConditionTask.CheckCondition))]
    private static bool CheckVision(ConditionTask __instance, Component __0, IBlackboard __1, ref bool __result)
    {
        // This tree normally records whichever collider enters with the Penitent tag.
        if (!InRoom || !NativeBossArenaSync.TenPiedadCombatReady || __instance is not CheckTrigger2D condition ||
            condition.CheckType != TriggerTypes.TriggerStay || !condition.specifiedTagOnly ||
            condition.objectTag != "Penitent" || condition.overrideAgentParameterName != "visualSensor" ||
            __0 == null || __0.GetComponentInParent<PietyMonster>() is not PietyMonster boss ||
            !IsAuthority(boss) || boss.Dead)
            return true;

        var sensor = __1?.GetVariable<Collider2D>("visualSensor")?.value;
        var aim = __1?.GetVariable<Transform>("penitent");
        if (sensor == null || aim == null)
            return true;

        var target = boss.Target;
        aim.value = target != null ? target.transform : null;
        bool inRange = OverlapsTarget(sensor, target);
        __result = condition.isActive && (inRange != condition.invert);
        return false;
    }

    [HarmonyPatch]
    private static class MeleeTarget
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(PietyMonsterBehaviour), nameof(PietyMonsterBehaviour.Attack));
            yield return AccessTools.DeclaredMethod(typeof(PietyStompAttack), "CheckTargetOnRange");
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var nativeRange = AccessTools.PropertyGetter(typeof(PietyMonsterBehaviour), nameof(PietyMonsterBehaviour.TargetOnRange));
            var targetRange = AccessTools.DeclaredMethod(typeof(MeleeTarget), nameof(IsTargetInRange));
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(nativeRange))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = targetRange;
                }
                yield return instruction;
            }
        }

        private static bool IsTargetInRange(PietyMonsterBehaviour behaviour)
        {
            var boss = PietyOwner(behaviour);
            if (!NativeBossArenaSync.TenPiedadCombatReady || !IsAuthority(boss))
                return behaviour.TargetOnRange;

            if (_feetSensorOwner != boss)
            {
                _feetSensorOwner = boss;
                _feetSensor = boss.GetComponentInChildren<PietyFeetAttackArea>(true)?.GetComponent<Collider2D>();
            }
            return _feetSensor != null ? OverlapsTarget(_feetSensor, boss.Target) : behaviour.TargetOnRange;
        }
    }

    private static bool OverlapsTarget(Collider2D sensor, GameObject target)
    {
        if (!sensor.enabled || !sensor.gameObject.activeInHierarchy || target == null)
            return false;

        var local = Core.Logic?.Penitent;
        Collider2D body = target == local?.gameObject ? local.DamageArea?.DamageAreaCollider : target.GetComponent<Collider2D>();
        return body != null && body.enabled && body.gameObject.activeInHierarchy && sensor.Distance(body).isOverlapped;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PietyRoot), nameof(PietyRoot.EnableSpriteRenderer))]
    private static void TrackRoot(PietyRoot __instance)
    {
        var manager = __instance.Manager;
        if (manager != null)
            TrackEffect(manager.PietyMonster, __instance.gameObject, manager.PietyRootPrefab);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(ThornProjectile), nameof(ThornProjectile.Throw))]
    private static void TrackSpit(ThornProjectile __instance)
    {
        var owner = __instance.WeaponOwner as PietyMonster;
        if (owner != null)
            TrackEffect(owner, __instance.gameObject, owner.PietyBehaviour?.SpitAttack?.SpitPrefab);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PietyBush), nameof(PietyBush.SetOwner))]
    private static void TrackBush(PietyBush __instance, PietyMonster __0) =>
        TrackEffect(__0, __instance.gameObject, null);

    private static void TrackEffect(PietyMonster owner, GameObject effect, GameObject prefab)
    {
        if (IsAuthority(owner) && EnemySync.IsRoomSyncActive && EnemySync.IsEncounterExecutor)
            EnemyProjectileSync.ObserveNativeEffect(owner, effect, prefab, fastParticles: true);
    }

    [HarmonyTranspiler, HarmonyPatch(typeof(PietyMonster), nameof(PietyMonster.Damage), new[] { typeof(Hit) })]
    private static IEnumerable<CodeInstruction> DamageWhilePartyLives(IEnumerable<CodeInstruction> instructions)
    {
        var getter = AccessTools.PropertyGetter(typeof(VariableAttribute), nameof(VariableAttribute.Current));
        var readPartyLife = AccessTools.DeclaredMethod(typeof(TenPiedadSync), nameof(ReadPartyLife));
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(getter))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = readPartyLife;
            }
            yield return instruction;
        }
    }

    private static float ReadPartyLife(VariableAttribute life)
    {
        float current = life.Current;
        if (current <= 0f && InRoom)
            foreach (var player in Main.Multiplayer.OtherPlayerManager.AllActivePlayers)
                if (player != null && !player.IsDead && player.Team == Main.Multiplayer.PlayerTeam)
                    return 1f;
        return current;
    }

    internal static void ClearRoom(bool resumeBehaviour = true)
    {
        if (_animator != null)
        {
            _animator.fireEvents = _fireEvents;
            _animator.applyRootMotion = _applyRootMotion;
        }
        if (_motion != null)
            _motion.Stop();
        var previous = _replica;
        _replica = null;
        _motion = null;
        _animator = null;
        if (resumeBehaviour && _pausedTree && previous != null && !previous.Dead && previous.isActiveAndEnabled)
            previous.PietyBehaviour?.StartBehaviour();
        _pausedTree = false;
        _hasBodyBarrierState = false;
        _feetSensorOwner = null;
        _feetSensor = null;
        _lastReceived = float.NegativeInfinity;
        _nextReady = 0f;
        ReadyGuests.Clear();
        Frames.Clear();
    }
}
