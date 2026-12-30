using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.Snake;
using Gameplay.GameControllers.Effects.Player.GhostTrail;
using Gameplay.GameControllers.Enemies.BellGhost;
using Gameplay.GameControllers.Enemies.Framework.Damage;
using Gameplay.GameControllers.Enemies.HomingTurret.Attack;
using Gameplay.GameControllers.Enemies.Projectiles;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Environment.Traps.FireTrap;
using Gameplay.GameControllers.Penitent;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

internal static class SierpesSync
{
    private const string BossId = "BS202";
    private const int LeftHead = 1 << 24;
    private const int RightHead = 1 << 25;
    private const int PhaseShift = 26;
    private const int PhaseMask = 31;
    private const string TongueSuffix = ":tongue:";
    internal const string TailPartSuffix = ":tail";
    private static readonly AccessTools.FieldRef<SnakeBehaviour, SnakeBehaviour.SnakeFightParameters> FightParameters =
        AccessTools.FieldRefAccess<SnakeBehaviour, SnakeBehaviour.SnakeFightParameters>("currentFightParameters");
    private static Snake _attackOwner;
    private static int _attackSeed;
    private static bool _hasOrbCount;
    private static Snake _boss;
    private static int _requestedTongue = -1;
    private static float _nextBeamPose;
    private static bool _tailBeamActive;
    private static TileableBeamLauncher _replicaTailBeam;
    private static Vector3 _tailBeamOrigin;
    private static Quaternion _tailBeamRotation;
    private static bool _replayingLightning;
    private static string _lastBeam;
    private static float _beamSentAt;
    private static readonly Queue<BeamPoint> BeamPath = new();
    private static int _incomingBeam, _activeBeam;
    private static float _beamStamp;

    private struct BeamPoint
    {
        internal int Id;
        internal float Stamp;
        internal Vector3 Position;
        internal Quaternion Rotation;
    }

    private static string CurrentRoom => Core.LevelManager?.currentLevel?.LevelName;
    private static bool InCoop => Main.Multiplayer?.NetworkManager.IsConnected == true && Main.Multiplayer.CurrentlyInLevel;
    private static bool IsHost => Main.Multiplayer.SteamSessionManager.IsHost;
    private static string MessagePrefix => Protocol.SierpesEffectPrefix + CurrentRoom + "/";

    private static void Send(string payload) => BossPlayback.SendEffect(MessagePrefix + payload);

    // The sign bit marks the head and phase fields. Tail Orbs uses the option bit to mark a count in the seed's low byte.
    internal static int CaptureAttack(Snake boss, SnakeBehaviour.SNAKE_ATTACKS action, int seed, ref bool option)
    {
        var behaviour = boss.Behaviour;
        int phase = behaviour?.AllFightParameters != null
            ? behaviour.AllFightParameters.IndexOf(FightParameters(behaviour)) : -1;
        if (action == SnakeBehaviour.SNAKE_ATTACKS.TAIL_ORBS && behaviour?.AttackConfigData != null)
        {
            int orbs = behaviour.AttackConfigData.GetAttackRepetitions(action, true, boss.GetHpPercentage());
            if (orbs is >= 0 and <= byte.MaxValue)
            {
                option = true;
                seed = (seed & ~byte.MaxValue) | orbs;
            }
        }
        return (seed & 0xFFFFFF) | int.MinValue | (boss.IsLeftHeadVisible ? LeftHead : 0) |
            (boss.IsRightHeadVisible ? RightHead : 0) | (Mathf.Clamp(phase + 1, 0, PhaseMask) << PhaseShift);
    }

    internal static void BeginAttackReplay(Snake boss, int seed, bool option)
    {
        if (seed >= 0)
            return;
        _attackOwner = boss;
        _attackSeed = seed;
        _hasOrbCount = option;
        var behaviour = boss.Behaviour;
        int phase = ((seed >> PhaseShift) & PhaseMask) - 1;
        if (phase >= 0 && behaviour?.AllFightParameters != null && phase < behaviour.AllFightParameters.Count)
            FightParameters(behaviour) = behaviour.AllFightParameters[phase];
    }

    internal static void EndAttackReplay()
    {
        _attackOwner = null;
        _hasOrbCount = false;
    }

    [HarmonyPatch(typeof(SnakeScriptableConfig), nameof(SnakeScriptableConfig.GetAttackRepetitions))]
    private static class TailOrbCount
    {
        private static bool Prefix(SnakeScriptableConfig __instance, SnakeBehaviour.SNAKE_ATTACKS __0, ref int __result)
        {
            if (!_hasOrbCount || _attackOwner == null || _attackOwner.Behaviour?.AttackConfigData != __instance ||
                __0 != SnakeBehaviour.SNAKE_ATTACKS.TAIL_ORBS)
                return true;
            __result = _attackSeed & byte.MaxValue;
            return false;
        }
    }

    [HarmonyPatch]
    private static class AttackHeadSelection
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.PropertyGetter(typeof(Snake), nameof(Snake.IsLeftHeadVisible));
            yield return AccessTools.PropertyGetter(typeof(Snake), nameof(Snake.IsRightHeadVisible));
        }

        private static bool Prefix(Snake __instance, MethodBase __originalMethod, ref bool __result)
        {
            if (_attackOwner == null || __instance != _attackOwner)
                return true;
            int flag = __originalMethod.Name == "get_IsLeftHeadVisible" ? LeftHead : RightHead;
            __result = (_attackSeed & flag) != 0;
            return false;
        }
    }

    private static Snake FindBoss()
    {
        if (_boss == null)
        {
            var fight = BossSyncManager.FindFight(CurrentRoom, BossId);
            if (fight?.IsFightStarted == true)
                _boss = fight.Boss as Snake;
        }
        return _boss;
    }

    [HarmonyPatch(typeof(BossHomingLaserAttack), nameof(BossHomingLaserAttack.DelayedTargetedBeam))]
    private static class TailBeamStart
    {
        private static bool Prefix(BossHomingLaserAttack __instance, ref Transform __0, out bool __state)
        {
            var boss = InCoop ? FindBoss() : null;
            __state = boss != null && !boss.Dead && boss.Behaviour?.HomingLaserAttack == __instance;
            if (!__state)
                return true;
            if (!IsHost)
                return false;
            if (boss.Target != null)
                __0 = boss.Target.transform;
            return true;
        }

        private static void Postfix(BossHomingLaserAttack __instance, float __1, bool __state)
        {
            if (!__state || !IsHost || __instance.beamLauncher == null)
                return;
            _tailBeamActive = true;
            _lastBeam = null;
            _nextBeamPose = Time.unscaledTime + 0.05f;
            Send("beam/warn/" + __1.ToString("R", CultureInfo.InvariantCulture) + "/" +
                EncodeBeamPose(__instance.beamLauncher));
        }
    }

    [HarmonyPatch(typeof(BossHomingLaserAttack), "UpdateAimingAngle")]
    private static class TailBeamAim
    {
        private static void Postfix(BossHomingLaserAttack __instance)
        {
            if (!_tailBeamActive || !InCoop || !IsHost || Time.unscaledTime < _nextBeamPose ||
                FindBoss()?.Behaviour?.HomingLaserAttack != __instance || __instance.beamLauncher == null)
                return;
            _nextBeamPose = BossPlayback.NextCapture(_nextBeamPose, Time.unscaledTime, 0.05f);
            string pose = EncodeBeamPose(__instance.beamLauncher);
            if (_lastBeam == pose && Time.unscaledTime - _beamSentAt < 0.145f) return;
            _beamSentAt = Time.unscaledTime;
            _lastBeam = pose;
            Send("beam/pose/" + pose);
        }
    }

    [HarmonyPatch(typeof(BossHomingLaserAttack), nameof(BossHomingLaserAttack.StopBeam))]
    private static class TailBeamStop
    {
        private static bool Prefix(BossHomingLaserAttack __instance)
        {
            if (!InCoop || FindBoss()?.Behaviour?.HomingLaserAttack != __instance)
                return true;
            if (!IsHost)
                return false;
            if (_tailBeamActive)
            {
                _tailBeamActive = false;
                Send("beam/end");
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(BossHomingLaserAttack), nameof(BossHomingLaserAttack.Clear))]
    private static class TailBeamClear
    {
        private static bool Prefix(BossHomingLaserAttack __instance) =>
            !InCoop || IsHost || FindBoss()?.Behaviour?.HomingLaserAttack != __instance;
    }

    [HarmonyPatch(typeof(TileableBeamLauncher), nameof(TileableBeamLauncher.ActivateBeamAnimation))]
    private static class TailBeamFire
    {
        private static void Postfix(TileableBeamLauncher __instance, bool __0)
        {
            if (__0 && _tailBeamActive && InCoop && IsHost &&
                FindBoss()?.Behaviour?.HomingLaserAttack?.beamLauncher == __instance)
                Send("beam/fire/" + EncodeBeamPose(__instance));
        }
    }

    [HarmonyPatch(typeof(TileableBeamLauncher), "LaunchBeam")]
    private static class DrawTailBeam
    {
        private static void Prefix(TileableBeamLauncher __instance)
        {
            if (_replicaTailBeam != __instance) return;
            float now = BossPlayback.TimeOnHost;
            Vector3 position = _tailBeamOrigin;
            Quaternion rotation = _tailBeamRotation;
            while (BeamPath.Count != 0)
            {
                var next = BeamPath.Peek();
                if (next.Id > _activeBeam) break;
                if (next.Id < _activeBeam || next.Stamp <= _beamStamp)
                {
                    BeamPath.Dequeue();
                    continue;
                }
                if (BossPlayback.Ready && next.Stamp > now)
                {
                    float t = Mathf.Clamp01((now - _beamStamp) / (next.Stamp - _beamStamp));
                    position = Vector3.Lerp(position, next.Position, t);
                    rotation = Quaternion.Slerp(rotation, next.Rotation, t);
                    break;
                }
                BeamPath.Dequeue();
                position = _tailBeamOrigin = next.Position;
                rotation = _tailBeamRotation = next.Rotation;
                _beamStamp = next.Stamp;
            }
            __instance.transform.SetPositionAndRotation(position, rotation);
        }
    }

    private static string EncodeBeamPose(TileableBeamLauncher launcher)
    {
        var pose = launcher.transform;
        Vector3 p = pose.position;
        return string.Format(CultureInfo.InvariantCulture, "{0:R}/{1:R}/{2:R}/{3:R}", p.x, p.y, p.z, pose.eulerAngles.z);
    }

    private static void ReceiveBeam(TileableBeamLauncher launcher, string[] fields)
    {
        if (launcher == null)
            return;
        if (fields.Length == 2 && fields[1] == "end")
        {
            EndReplicaTailBeam();
            return;
        }

        bool warning = fields[1] == "warn";
        bool firing = fields[1] == "fire";
        float duration = 0f;
        if ((warning && (fields.Length != 7 || !InteractableSoundSync.TryNumber(fields[2], out duration) || duration < 0f)) ||
            (!warning && ((!firing && fields[1] != "pose") || fields.Length != 6 || _replicaTailBeam != launcher)))
            return;
        int start = warning ? 3 : 2;
        if (!TryPosition(fields, start, out var origin) ||
            !InteractableSoundSync.TryNumber(fields[start + 3], out float angle))
            return;
        _tailBeamOrigin = origin;
        _tailBeamRotation = Quaternion.Euler(0f, 0f, angle);
        _replicaTailBeam = launcher;
        launcher.transform.SetPositionAndRotation(_tailBeamOrigin, _tailBeamRotation);
        if (warning)
        {
            launcher.ActivateDelayedBeam(duration, true);
            // The warning is native. The host sends the activation after its own warning finishes.
            launcher.ClearAll();
        }
        else if (firing)
            launcher.ActivateBeamAnimation(true);
    }

    private static void EndReplicaTailBeam()
    {
        if (_replicaTailBeam != null)
        {
            _replicaTailBeam.ClearAll();
            _replicaTailBeam.ActivateBeamAnimation(false);
        }
        _replicaTailBeam = null;
    }

    [HarmonyPatch]
    private static class LightningAction
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (string name in new[] { "ChainedLightningLeftHead_EnemyAction", "ChainedLightningRightHead_EnemyAction",
                "BigChainedLightningLeftHead_EnemyAction", "BigChainedLightningRightHead_EnemyAction" })
            {
                var action = AccessTools.Inner(typeof(SnakeBehaviour), name);
                var iterator = AccessTools.Method(action, "BaseCoroutine");
                yield return AccessTools.EnumeratorMoveNext(iterator);
            }
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = AccessTools.Method(typeof(Penitent), nameof(Penitent.GetPosition));
            var target = AccessTools.DeclaredMethod(typeof(LightningAction), nameof(GetPosition));
            var setPosition = AccessTools.PropertySetter(typeof(Transform), nameof(Transform.position));
            var move = AccessTools.DeclaredMethod(typeof(LightningAction), nameof(Move));
            var setCooldown = AccessTools.Method(typeof(ElmFireTrap), nameof(ElmFireTrap.SetCurrentCycleCooldownToMax));
            var prime = AccessTools.DeclaredMethod(typeof(LightningAction), nameof(Prime));
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(original))
                {
                    instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                    instruction.operand = target;
                }
                else if (instruction.Calls(setPosition))
                {
                    instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                    instruction.operand = move;
                }
                else if (instruction.Calls(setCooldown))
                {
                    instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                    instruction.operand = prime;
                }
                yield return instruction;
            }
        }

        private static Vector3 GetPosition(Penitent penitent)
        {
            var boss = InCoop && IsHost ? FindBoss() : null;
            return boss != null && !boss.Dead && boss.Target != null ? boss.Target.transform.position : penitent.GetPosition();
        }

        private static void Move(Transform transform, Vector3 position)
        {
            var behaviour = InCoop && !IsHost ? FindBoss()?.Behaviour : null;
            if (behaviour == null || (transform != behaviour.ElmFireLoopLeftHeadSeeking?.transform.parent &&
                                     transform != behaviour.ElmFireLoopRightHeadSeeking?.transform.parent))
                transform.position = position;
        }

        private static void Prime(ElmFireTrap trap)
        {
            if (!InCoop || IsHost || FindBoss() == null)
                trap.SetCurrentCycleCooldownToMax();
        }
    }

    private static ElmFireTrapManager LightningLoop(SnakeBehaviour snake, int index) => index switch
    {
        0 => snake.ElmFireLoopLeftHead1,
        1 => snake.ElmFireLoopLeftHead2,
        2 => snake.ElmFireLoopLeftHead3,
        3 => snake.ElmFireLoopRightHead1,
        4 => snake.ElmFireLoopRightHead2,
        5 => snake.ElmFireLoopRightHead3,
        6 => snake.ElmFireLoopLeftHeadSeeking,
        7 => snake.ElmFireLoopRightHeadSeeking,
        8 => snake.ElmFireLoopLeftHeadBig1,
        9 => snake.ElmFireLoopLeftHeadBig2,
        10 => snake.ElmFireLoopRightHeadBig1,
        11 => snake.ElmFireLoopRightHeadBig2,
        _ => null
    };

    [HarmonyPatch]
    private static class LightningAttacks
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(ElmFireTrapManager), nameof(ElmFireTrapManager.ShowElmFireTrapRecursively));
            yield return AccessTools.Method(typeof(ElmFireTrapManager), nameof(ElmFireTrapManager.HideElmFireTrapRecursively));
            yield return AccessTools.Method(typeof(ElmFireTrapManager), nameof(ElmFireTrapManager.EnableTraps));
            yield return AccessTools.Method(typeof(ElmFireTrapManager), nameof(ElmFireTrapManager.DisableTraps));
            yield return AccessTools.Method(typeof(ElmFireTrapManager), nameof(ElmFireTrapManager.InstantHideElmFireTraps));
        }

        private static bool Prefix(ElmFireTrapManager __instance, MethodBase __originalMethod, object[] __args)
        {
            var behaviour = InCoop && !_replayingLightning ? FindBoss()?.Behaviour : null;
            if (behaviour == null)
                return true;
            int index = 0;
            while (index < 12 && LightningLoop(behaviour, index) != __instance)
                index++;
            if (index == 12)
                return true;
            if (!IsHost)
                return false;

            string route = "lightning/" + index.ToString(CultureInfo.InvariantCulture) + "/";
            switch (__originalMethod.Name)
            {
                case nameof(ElmFireTrapManager.ShowElmFireTrapRecursively):
                    var position = (__instance.transform.parent ?? __instance.transform).position;
                    Send(route + string.Format(CultureInfo.InvariantCulture, "show/{0}/{1:R}/{2:R}/{3}/{4:R}/{5:R}/{6:R}",
                        __instance.elmFireTrapNodes.IndexOf((ElmFireTrap)__args[0]), __args[1], __args[2],
                        (bool)__args[3] ? 1 : 0, position.x, position.y, position.z));
                    break;
                case nameof(ElmFireTrapManager.HideElmFireTrapRecursively):
                    Send(route + string.Format(CultureInfo.InvariantCulture, "hide/{0}/{1:R}",
                        __instance.elmFireTrapNodes.IndexOf((ElmFireTrap)__args[0]), __args[1]));
                    break;
                case nameof(ElmFireTrapManager.EnableTraps):
                    Send(route + "on");
                    break;
                case nameof(ElmFireTrapManager.DisableTraps):
                    Send(route + "off");
                    break;
                case nameof(ElmFireTrapManager.InstantHideElmFireTraps):
                    Send(route + "clear");
                    break;
            }
            return true;
        }
    }

    private static void ReceiveLightning(SnakeBehaviour snake, string[] fields)
    {
        if (!int.TryParse(fields[1], out int index) || LightningLoop(snake, index) is not ElmFireTrapManager loop ||
            loop == null || loop.elmFireTrapNodes == null || loop.elmFireTrapNodes.Count == 0)
            return;
        _replayingLightning = true;
        try
        {
            switch (fields[2])
            {
                case "show" when fields.Length == 10 && TryTrapNode(loop, fields[3], out var start) &&
                    InteractableSoundSync.TryNumber(fields[4], out float showTime) &&
                    InteractableSoundSync.TryNumber(fields[5], out float chargeTime) && TryPosition(fields, 7, out var position):
                    if (index is 6 or 7 && loop.transform.parent != null)
                        loop.transform.parent.position = position;
                    loop.ShowElmFireTrapRecursively(start, showTime, chargeTime, fields[6] == "1");
                    break;
                case "hide" when fields.Length == 5 && TryTrapNode(loop, fields[3], out var end) &&
                    InteractableSoundSync.TryNumber(fields[4], out float hideTime):
                    loop.HideElmFireTrapRecursively(end, hideTime);
                    break;
                case "on":
                    loop.elmFireTrapNodes[0]?.SetCurrentCycleCooldownToMax();
                    loop.EnableTraps();
                    break;
                case "off":
                    loop.DisableTraps();
                    break;
                case "clear":
                    loop.InstantHideElmFireTraps();
                    break;
            }
        }
        finally
        {
            _replayingLightning = false;
        }
    }

    private static bool TryTrapNode(ElmFireTrapManager loop, string value, out ElmFireTrap node)
    {
        node = int.TryParse(value, out int index) && index >= 0 && index < loop.elmFireTrapNodes.Count
            ? loop.elmFireTrapNodes[index] : null;
        return node != null;
    }

    [HarmonyPatch(typeof(HomingTurretAttack), nameof(HomingTurretAttack.FireProjectileToTarget))]
    private static class TailOrbLaunch
    {
        private static void Postfix(HomingTurretAttack __instance, HomingProjectile __result)
        {
            var boss = InCoop ? FindBoss() : null;
            if (boss != null && boss.Behaviour?.HomingProjectileAttack == __instance)
                UniversalProjectileSync.ObserveBossProjectile(boss, __result);
        }
    }

    internal static bool IsSharedOrbTrail(GhostTrailGenerator generator)
    {
        if (!EnemySync.IsRoomSyncActive)
            return false;
        var projectile = generator.GetComponentInParent<HomingProjectile>();
        if (projectile == null)
            return false;
        return UniversalProjectileSync.OwnerOf(projectile) is Snake boss &&
            (IsHost ? BossChoreographySync.IsAuthority(boss) : BossChoreographySync.IsReplica(boss));
    }

    [HarmonyPatch(typeof(GhostTrailGenerator), "GetGhostTrail")]
    private static class OrbTrailReplica
    {
        private static bool Prefix(GhostTrailGenerator __instance) => !InCoop || IsHost || !IsSharedOrbTrail(__instance);
    }

    internal static void SendTrail(GhostTrailGenerator generator, SpriteRenderer sprite, float alpha, float fade)
    {
        if (!InCoop || !IsHost)
            return;
        var projectile = generator.GetComponentInParent<HomingProjectile>();
        if (projectile != null)
            UniversalProjectileSync.SendProjectileTrail(projectile, sprite, alpha, fade);
    }

    private static EnemyDamageArea Tongue(Snake boss, int index) => index switch
    {
        0 => boss.TongueLeftIdleMouth,
        1 => boss.TongueLeftOpenMouth,
        2 => boss.TongueRightIdleMouth,
        3 => boss.TongueRightOpenMouth,
        _ => null
    };

    private static int TongueIndex(Snake boss, EnemyDamageArea area)
    {
        if (area != null)
            for (int i = 0; i < 4; i++)
                if (Tongue(boss, i) == area)
                    return i;
        return -1;
    }

    internal static string GuestHitId(string id, Enemy boss, EnemyDamageArea area)
    {
        int index = boss is Snake snake ? TongueIndex(snake, area) : -1;
        return index < 0 ? id : id + TongueSuffix + index.ToString(CultureInfo.InvariantCulture);
    }

    internal static int ReadGuestHitId(ref string id)
    {
        string prefix = BossId + TongueSuffix;
        if (!id.StartsWith(prefix, StringComparison.Ordinal) || id.Length != prefix.Length + 1 ||
            id[prefix.Length] is < '0' or > '3')
            return -1;
        int index = id[prefix.Length] - '0';
        id = BossId;
        return index;
    }

    internal static void ApplyGuestHit(Snake boss, Hit hit, int index)
    {
        int previous = _requestedTongue;
        _requestedTongue = index;
        try
        {
            boss.Damage(hit);
        }
        finally
        {
            _requestedTongue = previous;
        }
    }

    [HarmonyPatch(typeof(Snake), "TakeDamageByVisibleHead")]
    private static class RequestedTongueHit
    {
        private static bool Prefix(Snake __instance, Hit __0)
        {
            if (_requestedTongue < 0 || FindBoss() != __instance)
                return true;
            var area = ActiveTongue(__instance, _requestedTongue) ?? ActiveTongue(__instance, _requestedTongue ^ 1);
            if (area == null)
                return true;
            area.TakeDamage(__0, false);
            return false;
        }

        private static EnemyDamageArea ActiveTongue(Snake boss, int index)
        {
            var area = Tongue(boss, index);
            var collider = area != null ? area.DamageAreaCollider : null;
            return collider != null && collider.enabled && collider.gameObject.activeInHierarchy ? area : null;
        }
    }

    [HarmonyPatch(typeof(EnemyDamageArea), nameof(EnemyDamageArea.TakeDamage))]
    private static class TongueHit
    {
        private struct HitState
        {
            internal Snake Boss;
            internal float Life;
            internal Vector3 Position;
            internal int TongueIndex;
            internal Vector3? PreviousAudioPoint;
        }

        private static void Prefix(EnemyDamageArea __instance, Hit __0, out HitState __state)
        {
            __state = new HitState { PreviousAudioPoint = SwordImpactSync.AudioPoint };
            if (!InCoop || !IsHost || __instance.OwnerEntity is not Snake boss || boss.Dead || FindBoss() != boss)
                return;

            int index = TongueIndex(boss, __instance);
            if (index < 0)
                return;

            var collider = __instance.DamageAreaCollider;
            var anchor = collider != null ? collider.transform : __instance.transform;
            Vector3 position = collider != null && collider.enabled ? collider.bounds.center : anchor.position;
            if (collider != null && collider.enabled && __0.AttackingEntity != null)
            {
                Vector3 origin = __0.AttackingEntity.transform.position;
                origin.z = position.z;
                position = collider.bounds.ClosestPoint(origin);
            }
            __state.Boss = boss;
            __state.Life = boss.CurrentLife;
            __state.Position = position;
            __state.TongueIndex = index;
            if (__state.PreviousAudioPoint.HasValue)
                SwordImpactSync.AudioPoint = position;
        }

        private static void Postfix(Hit __0, HitState __state)
        {
            if (__state.Boss == null || __state.Boss.CurrentLife >= __state.Life)
                return;

            if (SwordImpactSync.IsSwordAttack || SwordImpactSync.AudioPoint.HasValue)
                SwordImpactSync.PlayResolvedContact(__state.Position, __0);
            bool right = __state.TongueIndex >= 2;
            PlayTongueFlash(__state.Boss, right);
            Main.Multiplayer.NetworkManager.SendPlayerAudio(MessagePrefix + (right ? "hit/1" : "hit/0"));
        }

        private static void Finalizer(HitState __state) => SwordImpactSync.AudioPoint = __state.PreviousAudioPoint;
    }

    [HarmonyPatch(typeof(Snake), "DamageFlash")]
    private static class SharedDamageFlash
    {
        private static bool Prefix(Snake __instance) => !InCoop || FindBoss() != __instance;
    }

    [HarmonyPatch(typeof(SnakeBehaviour), nameof(SnakeBehaviour.Damage), new[] { typeof(Hit) })]
    private static class SharedDamageParticles
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var compareTag = AccessTools.Method(typeof(GameObject), nameof(GameObject.CompareTag), new[] { typeof(string) });
            var shouldPlay = AccessTools.DeclaredMethod(typeof(SharedDamageParticles), nameof(ShouldPlay));
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(compareTag))
                {
                    instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                    instruction.operand = shouldPlay;
                }
                yield return instruction;
            }
        }

        private static bool ShouldPlay(GameObject attacker, string tag) =>
            (!InCoop || FindBoss() == null) && attacker.CompareTag(tag);
    }

    private static bool TryPosition(string[] fields, int start, out Vector3 position)
    {
        position = default;
        return InteractableSoundSync.TryNumber(fields[start], out position.x) &&
            InteractableSoundSync.TryNumber(fields[start + 1], out position.y) &&
            InteractableSoundSync.TryNumber(fields[start + 2], out position.z);
    }

    private static void PlayTongueFlash(Snake boss, bool right)
    {
        var flash = right ? boss.TongueRightDamageEffect : boss.TongueLeftDamageEffect;
        if (flash != null && flash.gameObject.activeInHierarchy)
            flash.Blink(0f, 0.07f);
    }

    internal static void Receive(string message)
    {
        if (!InCoop || IsHost || !message.StartsWith(MessagePrefix, StringComparison.Ordinal))
            return;
        bool timed = BossPlayback.TakeStamp(ref message, out float stamp);
        string[] fields = message.Substring(MessagePrefix.Length).Split('/');
        bool beam = fields.Length >= 2 && fields[0] == "beam";
        if (beam && fields[1] == "warn") _incomingBeam++;
        int id = _incomingBeam;
        if (timed && beam && fields[1] == "pose" && fields.Length == 6 &&
            TryPosition(fields, 2, out var origin) && InteractableSoundSync.TryNumber(fields[5], out float angle))
        {
            if (BeamPath.Count == 8) BeamPath.Dequeue();
            BeamPath.Enqueue(new BeamPoint { Id = id, Stamp = stamp, Position = origin,
                Rotation = Quaternion.Euler(0f, 0f, angle) });
            return;
        }
        if (timed && fields[0] != "hit")
            BossPlayback.Schedule(stamp, () => Replay(fields, id, stamp));
        else
            Replay(fields, id, stamp);
    }

    private static void Replay(string[] fields, int id, float stamp)
    {
        var boss = FindBoss();
        if (boss == null) return;
        if (boss.Behaviour != null)
        {
            if (fields.Length >= 2 && fields[0] == "beam")
            {
                if (!boss.Dead || fields[1] == "end")
                {
                    _activeBeam = id;
                    _beamStamp = stamp;
                    ReceiveBeam(boss.Behaviour.HomingLaserAttack?.beamLauncher, fields);
                }
                return;
            }
            if (fields.Length >= 3 && fields[0] == "lightning")
            {
                if (!boss.Dead || fields[2] is "off" or "hide" or "clear")
                    ReceiveLightning(boss.Behaviour, fields);
                return;
            }
        }

        if (fields.Length == 2 && fields[0] == "hit" && fields[1] is "0" or "1")
            PlayTongueFlash(boss, fields[1] == "1");
    }

    internal static void ClearRoom()
    {
        EndReplicaTailBeam();
        _tailBeamActive = false;
        _nextBeamPose = _beamStamp = _beamSentAt = 0f;
        _activeBeam = _incomingBeam = 0;
        _lastBeam = null;
        BeamPath.Clear();
        _boss = null;
        EndAttackReplay();
        _requestedTongue = -1;
    }
}
