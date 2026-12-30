using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Common;
using Framework.FrameworkCore.Attributes.Logic;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.CommonAttacks;
using Gameplay.GameControllers.Bosses.BossFight;
using Gameplay.GameControllers.Bosses.Quirce.Attack;
using Gameplay.GameControllers.Bosses.TresAngustias;
using Gameplay.GameControllers.Effects.Player.GhostTrail;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Entities.Weapon;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

[HarmonyPatch]
internal static partial class ThreeAnguishesSync
{
    private const float Interval = 0.05f;
    private const int PoseBytes = 19;
    private const int PartCount = 6;
    private const byte MasterVisibilityKnown = 8;
    private const byte MasterVisible = 16;
    private const byte TrailEnabled = 16;
    private const byte WeaponActive = 32;
    private static readonly AccessTools.FieldRef<ScrollableModulesManager, float> Height =
        AccessTools.FieldRefAccess<ScrollableModulesManager, float>("_totalHeight");
    private static readonly AccessTools.FieldRef<SingleAnguishBehaviour, BossAttackWarning> AttackWarning =
        AccessTools.FieldRefAccess<SingleAnguishBehaviour, BossAttackWarning>("attackWarning");
    private static readonly MethodInfo TriggerTraps =
        AccessTools.DeclaredMethod(typeof(TresAngustiasMasterBehaviour), "TriggerTraps");

    private struct Pose
    {
        internal Vector2 Position;
        internal float Angle;
        internal int Animation;
        internal float Phase;
        internal byte Flags;
    }

    private sealed class Part
    {
        internal Transform Transform;
        internal SpriteRenderer Sprite;
        internal Animator Animator;
        internal Collider2D DamageCollider;
        internal GhostTrailGenerator Trail;
        internal FloatingWeapon Weapon;
        internal bool Animated;
        internal bool OriginalFireEvents;
        internal bool OriginalRootMotion;
    }

    private static readonly Part[] Parts = new Part[PartCount];
    private static Pose[] _previous = new Pose[PartCount];
    private static Pose[] _latest = new Pose[PartCount];
    private static Pose[] _incoming = new Pose[PartCount];
    private static readonly Dictionary<string, Enemy> Summons = new();
    private static readonly Queue<string[]> PendingSummons = new();
    private static TresAngustiasMaster _master;
    private static TresAngustiasMasterBehaviour _introFinished;
    private static bool _receivedPose;
    private static byte _phase;
    private static byte _arenaFlags;
    private static float _scrollHeight;
    private static byte _nextPhase, _nextFlags;
    private static float _nextHeight;

    private static void CommitArena()
    {
        _phase = _nextPhase;
        _arenaFlags = _nextFlags;
        _scrollHeight = _nextHeight;
    }
    private static readonly BossPlayback.PoseTrack Timeline = new();
    private static float _nextPose;
    private static int _nextSummon;
    private static bool _pendingTraps;

    private static string Room => Core.LevelManager?.currentLevel?.LevelName;
    private static bool InRoom => Protocol.IsThreeAnguishesRoom(Room) &&
        Main.Multiplayer?.NetworkManager?.IsConnected == true;

    private static bool IsAuthority(TresAngustiasMaster master) => master != null && InRoom &&
        EnemySync.IsRoomSyncActive && EnemySync.IsEncounterExecutor && Main.Multiplayer.SteamSessionManager.IsHost;

    private static bool IsReceiver => InRoom && EnemySync.IsRoomSyncActive && !EnemySync.IsEncounterExecutor;

    internal static bool IsAuthorityAttack(Entity owner) => IsAuthority(MasterOf(owner));
    internal static bool IsReplicaAttack(Entity owner) => MasterOf(owner) != null && IsReceiver && _receivedPose;

    internal const string BossId = "BS04";

    internal static bool IsEncounter(BossFightManager fight) => InRoom && fight?.Boss is TresAngustiasMaster &&
        BreakableSyncManager.IsRoomLayer(Room, fight.gameObject.scene.name);

    internal static bool IsPresenting(TresAngustiasMaster master) => InRoom && _introFinished != master.Behaviour;

    internal static bool HasReplicaVisibility(TresAngustiasMaster master) =>
        IsReceiver && _master == master && _introFinished == master.Behaviour && _receivedPose &&
        (_arenaFlags & MasterVisibilityKnown) != 0;

    internal static TresAngustiasMaster DamageOwner(Entity entity, GameObject source)
    {
        if (!InRoom)
            return null;
        var owner = MasterOf(entity);
        if (owner != null || source == null)
            return owner;
        var weapon = source.GetComponentInParent<Weapon>();
        return MasterOf(weapon != null ? weapon.WeaponOwner : null) ??
            MasterOf(UniversalProjectileSync.CurrentOwner ?? UniversalProjectileSync.GetHitOwner(source));
    }

    private static TresAngustiasMaster MasterOf(Entity entity) =>
        entity as TresAngustiasMaster ?? (entity as SingleAnguish)?.Behaviour?.master;

    [HarmonyPostfix, HarmonyPatch(typeof(TresAngustiasMasterBehaviour), "OnIntroFinished")]
    private static void IntroFinished(TresAngustiasMasterBehaviour __instance)
    {
        if (InRoom)
        {
            _introFinished = __instance;
            ModLog.Info("[CoopDiag][ThreeAnguishes] Native intro completed");
        }
    }

    [HarmonyPrefix, HarmonyPatch(typeof(TresAngustiasMasterBehaviour), nameof(TresAngustiasMasterBehaviour.LaunchRandomAction))]
    private static bool RunLocalRandomAction(TresAngustiasMasterBehaviour __instance)
    {
        if (!InRoom)
            return true;
        var fight = BossSyncManager.FindFight(Room, BossId);
        if (fight?.Boss is not TresAngustiasMaster master || master.Behaviour != __instance)
            return true;
        return fight.IsFightStarted && _introFinished == __instance && (!IsReceiver || !_receivedPose);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(TresAngustiasMasterBehaviour), nameof(TresAngustiasMasterBehaviour.LaunchActionFromBehaviourTree))]
    private static bool RunLocalTreeAction(TresAngustiasMasterBehaviour __instance) =>
        RunLocalRandomAction(__instance);

    [HarmonyPrefix, HarmonyPatch(typeof(SingleAnguishBehaviour), nameof(SingleAnguishBehaviour.OnUpdate))]
    private static bool RunLocalActor(SingleAnguishBehaviour __instance) =>
        !IsReplicaAttack(__instance.master) || _introFinished == null || __instance.master.Dead;

    [HarmonyPrefix, HarmonyPatch(typeof(SingleAnguishBehaviour), "ActivateGhostMode")]
    private static bool UseLocalTrail(SingleAnguishBehaviour __instance) => RunLocalActor(__instance);

    [HarmonyPrefix, HarmonyPatch(typeof(TresAngustiasMasterBehaviour), nameof(TresAngustiasMasterBehaviour.Death))]
    private static void ReleaseDeathAnimation(TresAngustiasMasterBehaviour __instance)
    {
        if (InRoom && _master != null && _master.Behaviour == __instance)
        {
            StopReplicaTrails();
            ClearAttackVisuals();
            RestoreAnimators();
        }
    }

    internal static void Update(TresAngustiasMaster master)
    {
        if (!InRoom || master == null || master.Dead || master.Behaviour == null || !EnemySync.IsRoomSyncActive)
            return;
        if (_master != master)
        {
            _master = master;
            BindParts(master.Behaviour);
        }
        if (_introFinished != master.Behaviour)
            return;

        if (IsReceiver)
            while (Timeline.TryTake(out var bytes)) ReadPose(bytes);
        float now = Time.unscaledTime;
        if (IsAuthority(master))
            SendAreaVisuals(master);
        if (IsAuthority(master) && now >= _nextPose)
        {
            _nextPose = BossPlayback.NextCapture(_nextPose, now, Interval);
            SendPose(master);
        }
        else if (IsReceiver && _receivedPose)
        {
            if (Timeline.Progress >= 1f) CommitArena();
            master.Behaviour.currentMasterAnguishState = (MASTER_ANGUISH_STATES)_phase;
            master.Invencible = (_arenaFlags & 2) != 0;
            if (master.DamageArea?.DamageAreaCollider is Collider2D collider && collider != null)
                collider.enabled = (_arenaFlags & 4) != 0;
            // RevealBody changes before the native MERGED phase begins. Switch the sprites in one snapshot.
            bool hasMasterVisibility = (_arenaFlags & MasterVisibilityKnown) != 0;
            bool masterVisible = (_arenaFlags & MasterVisible) != 0;
            if (hasMasterVisibility && master.SpriteRenderer != null)
                master.SpriteRenderer.enabled = masterVisible;
            bool showTrio = hasMasterVisibility ? !masterVisible : _phase == (byte)MASTER_ANGUISH_STATES.DIVIDED;
            float progress = Timeline.Progress;
            for (int i = 0; i < Parts.Length; i++)
                ApplyPose(Parts[i], _previous[i], _latest[i], progress, showTrio, hasMasterVisibility);
            while (PendingAttackVisuals.Count != 0)
                PlayAttackVisual(master, PendingAttackVisuals.Dequeue());
            if (_pendingTraps)
            {
                _pendingTraps = false;
                try { TriggerTraps.Invoke(master.Behaviour, null); }
                catch (TargetInvocationException exception)
                {
                    ModLog.Warn("[CoopDiag][ThreeAnguishes] Trap replay failed: " + exception.GetBaseException().Message);
                }
            }
            if (ShieldSpawn()?.spawnedEnemies is List<GameObject> replicas)
                foreach (var summon in Summons)
                    if (summon.Value != null && EnemySync.IsEncounterEnemyDefeated(summon.Key))
                        replicas.Remove(summon.Value.gameObject);
            for (int i = PendingSummons.Count; i > 0; i--)
            {
                var summon = PendingSummons.Dequeue();
                if (!TrySpawnReplica(summon))
                    PendingSummons.Enqueue(summon);
            }
        }

        foreach (var summon in Summons)
        {
            if (summon.Value != null && summon.Value.gameObject.activeInHierarchy)
                EnemySync.RegisterEncounterEnemy(summon.Value, summon.Key);
        }
    }

    private static void BindParts(TresAngustiasMasterBehaviour behaviour)
    {
        BindActor(0, behaviour.singleAnguishLance, behaviour.singleAnguishLance?.Behaviour?.spear);
        BindActor(1, behaviour.singleAnguishMace, behaviour.singleAnguishMace?.Behaviour?.mace);
        BindActor(2, behaviour.singleAnguishShield, behaviour.singleAnguishShield?.Behaviour?.shield);
    }

    private static void BindActor(int index, SingleAnguish actor, FloatingWeapon weapon)
    {
        if (actor != null)
            Parts[index] = new Part { Transform = actor.transform, Sprite = actor.SpriteRenderer,
                Animator = actor.Animator, DamageCollider = actor.DamageArea?.DamageAreaCollider,
                Trail = actor.Behaviour?.ghostTrail };
        if (weapon != null)
            Parts[index + 3] = new Part { Transform = weapon.transform, Weapon = weapon,
                Sprite = weapon.GetComponentInChildren<SpriteRenderer>(true), Animator = weapon.GetComponentInChildren<Animator>(true) };
    }

    private static void SendPose(TresAngustiasMaster master)
    {
        using (var bytes = new MemoryStream(PoseBytes * PartCount + 6))
        using (var writer = new BinaryWriter(bytes))
        {
            var scroll = master.Behaviour.scrollManager;
            writer.Write(scroll != null ? Height(scroll) : 0f);
            writer.Write((byte)master.Behaviour.currentMasterAnguishState);
            var collider = master.DamageArea?.DamageAreaCollider;
            writer.Write((byte)((scroll != null && scroll.scrollActive ? 1 : 0) |
                (master.Invencible ? 2 : 0) | (collider != null && collider.enabled ? 4 : 0) |
                MasterVisibilityKnown | (IsVisible(master.SpriteRenderer) ? MasterVisible : 0)));
            foreach (var part in Parts)
                WritePose(writer, part);
            BossPlayback.SendPacked(Protocol.ThreeAnguishesPoseMessage + "/body/", bytes.ToArray());
        }
    }

    private static void WritePose(BinaryWriter writer, Part part)
    {
        Transform node = part?.Transform;
        Vector3 position = node != null ? node.position : Vector3.zero;
        writer.Write(position.x);
        writer.Write(position.y);
        float angle = node != null ? node.eulerAngles.z : 0f;
        writer.Write((ushort)Mathf.RoundToInt(Mathf.Repeat(angle, 360f) * (65535f / 360f)));
        Animator animator = part?.Animator;
        var state = animator != null && animator.isActiveAndEnabled && animator.runtimeAnimatorController != null &&
            animator.layerCount > 0 ? animator.GetCurrentAnimatorStateInfo(0) : default;
        writer.Write(state.fullPathHash);
        writer.Write(state.normalizedTime);
        var renderer = part?.Sprite;
        var collider = part?.DamageCollider;
        var trail = part?.Trail;
        var weapon = part?.Weapon;
        writer.Write((byte)((IsVisible(renderer) ? 1 : 0) |
            (renderer != null && renderer.flipX ? 2 : 0) | (renderer != null && renderer.flipY ? 4 : 0) |
            (collider != null && collider.enabled && collider.gameObject.activeInHierarchy ? 8 : 0) |
            (trail != null && trail.EnableGhostTrail ? TrailEnabled : 0) |
            (weapon != null && weapon.gameObject.activeSelf ? WeaponActive : 0)));
    }

    private static bool IsVisible(SpriteRenderer sprite) => sprite != null && sprite.enabled && sprite.gameObject.activeInHierarchy;

    private static void ApplyPose(Part part, Pose previous, Pose next, float progress, bool showTrio, bool hasMasterVisibility)
    {
        if (part?.Transform == null)
            return;
        Pose visiblePose = progress >= 1f ? next : previous;
        if ((previous.Position - next.Position).sqrMagnitude > 25f && progress < 1f) progress = 0f;
        if (hasMasterVisibility && part.Weapon != null)
        {
            bool active = (visiblePose.Flags & WeaponActive) != 0;
            if (part.Weapon.gameObject.activeSelf != active)
                part.Weapon.gameObject.SetActive(active);
        }

        var animator = part.Animator;
        if (animator != null && animator.isActiveAndEnabled && animator.runtimeAnimatorController != null &&
            animator.layerCount > 0 && visiblePose.Animation != 0 && animator.HasState(0, visiblePose.Animation))
        {
            if (!part.Animated)
            {
                part.Animated = true;
                part.OriginalFireEvents = animator.fireEvents;
                part.OriginalRootMotion = animator.applyRootMotion;
                animator.fireEvents = false;
                animator.applyRootMotion = false;
            }
            float phase = previous.Animation == next.Animation && next.Phase >= previous.Phase
                ? Mathf.Lerp(previous.Phase, next.Phase, progress) : visiblePose.Phase;
            BossPlayback.ApplyReplicaPhase(animator, visiblePose.Animation, phase);
        }
        var position = Vector2.Lerp(previous.Position, next.Position, progress);
        part.Transform.SetPositionAndRotation(new Vector3(position.x, position.y, part.Transform.position.z),
            Quaternion.Euler(0f, 0f, Mathf.LerpAngle(previous.Angle, next.Angle, progress)));
        bool visible = showTrio && (visiblePose.Flags & 1) != 0;
        if (part.Sprite != null)
        {
            part.Sprite.enabled = visible;
            part.Sprite.flipX = (visiblePose.Flags & 2) != 0;
            part.Sprite.flipY = (visiblePose.Flags & 4) != 0;
        }
        if (part.DamageCollider != null)
            part.DamageCollider.enabled = showTrio && (visiblePose.Flags & 8) != 0;
        if (part.Trail != null)
            part.Trail.EnableGhostTrail = visible && (visiblePose.Flags & TrailEnabled) != 0;
    }

    internal static void Receive(string[] parts)
    {
        if (!InRoom)
            return;
        if (parts[1] == Protocol.ThreeAnguishesAttackMessage)
        {
            if (Protocol.IsThreeAnguishesAttackVisual(parts, 1))
                BossPlayback.ReceiveRoomEffect(parts, command =>
                {
                    if (InRoom && PendingAttackVisuals.Count < 32) PendingAttackVisuals.Enqueue(command);
                });
            return;
        }
        if (parts[1] == Protocol.ThreeAnguishesSummonMessage)
        {
            if (parts.Length == 8 && PendingSummons.Count < 32)
                PendingSummons.Enqueue(parts);
            return;
        }
        if (parts[1] == Protocol.ThreeAnguishesTrapMessage)
        {
            _pendingTraps |= parts.Length == 3 && parts[2] == "fire";
            return;
        }
        if (parts.Length != 4 || parts[2] != "body")
            return;
        Timeline.Offer(parts[3], PoseBytes * PartCount + 6);
    }

    private static void ReadPose(byte[] bytes)
    {
        using (var reader = new BinaryReader(new MemoryStream(bytes, 4, bytes.Length - 4)))
        {
            float height = reader.ReadSingle();
            byte phase = reader.ReadByte();
            byte flags = reader.ReadByte();
            if (!IsFinite(height) || height < 0f || phase > (byte)MASTER_ANGUISH_STATES.FINAL)
                return;
            for (int i = 0; i < _incoming.Length; i++)
            {
                var pose = new Pose { Position = new Vector2(reader.ReadSingle(), reader.ReadSingle()),
                    Angle = reader.ReadUInt16() * (360f / 65535f), Animation = reader.ReadInt32(),
                    Phase = reader.ReadSingle(), Flags = reader.ReadByte() };
                if (!IsFinite(pose.Position.x) || !IsFinite(pose.Position.y) || !IsFinite(pose.Phase))
                    return;
                _incoming[i] = pose;
            }
            var recycle = _previous;
            _previous = _latest;
            _latest = _incoming;
            _incoming = recycle;
            if (!_receivedPose)
                Array.Copy(_latest, _previous, PartCount);
            if (_receivedPose) CommitArena();
            _nextHeight = height;
            _nextPhase = phase;
            _nextFlags = flags;
            if (!_receivedPose) CommitArena();
        }
        if (!_receivedPose)
            ModLog.Info("[CoopDiag][ThreeAnguishes] Received the trio and arena state");
        _receivedPose = true;
    }

    private static bool IsFinite(float number) => !float.IsNaN(number) && !float.IsInfinity(number);

    [HarmonyPostfix, HarmonyPatch(typeof(TresAngustiasMasterBehaviour), "TriggerTraps")]
    private static void SendTrapActivation(TresAngustiasMasterBehaviour __instance)
    {
        if (IsAuthority(__instance.TresAngustias))
            EnemySync.TrySendRoomEvent(Protocol.ThreeAnguishesTrapMessage + "/fire");
    }

    [HarmonyPatch(typeof(ScrollableModulesManager), "LateUpdate")]
    private static class ArenaScroll
    {
        private static bool Prefix(ScrollableModulesManager __instance, out float? __state)
        {
            __state = null;
            if (!IsReceiver || _master == null || _master.Dead || _master.Behaviour.scrollManager != __instance)
                return true;
            if (!_receivedPose || _introFinished != _master.Behaviour || Time.deltaTime <= 0f)
                return false;

            float remaining = _scrollHeight - Height(__instance);
            if (remaining <= 0.0001f)
                return false;
            // Use the native scrolling code for platforms, recycling and camera bounds.
            float frameDistance = Mathf.Min(remaining, Mathf.Max(0.15f, __instance.speed * Time.deltaTime * 2f));
            __state = __instance.speed;
            __instance.speed = frameDistance / Time.deltaTime;
            __instance.scrollActive = true;
            return true;
        }

        private static void Finalizer(ScrollableModulesManager __instance, float? __state)
        {
            if (!__state.HasValue)
                return;
            __instance.speed = __state.Value;
            __instance.scrollActive = (_arenaFlags & 1) != 0;
        }
    }

    private static void TrackEffect(TresAngustiasMaster master, GameObject effect, GameObject prefab)
    {
        if (!IsAuthority(master) || effect == null)
            return;
        UniversalProjectileSync.RetireNativeEffect(effect);
        UniversalProjectileSync.ObserveNativeEffect(master, effect, prefab, fastParticles: true, immediate: true);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(BossInstantProjectileAttack), "DamageArea")]
    private static void IncludeRemoteSpearTargets(BossInstantProjectileAttack __instance)
    {
        var local = Core.Logic?.Penitent;
        if (IsAuthority(_master) && local != null && SpearIndex(__instance) >= 0)
            __instance.damageMask = __instance.damageMask.value | (1 << local.gameObject.layer);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(BossAttackWarning), nameof(BossAttackWarning.ShowWarning))]
    private static void TrackWarning(BossAttackWarning __instance, GameObject __result)
    {
        if (!IsAuthority(_master))
            return;
        var behaviour = _master.Behaviour;
        if (MatchesWarning(behaviour.singleAnguishLance, __instance) ||
            MatchesWarning(behaviour.singleAnguishMace, __instance) ||
            MatchesWarning(behaviour.singleAnguishShield, __instance))
            TrackEffect(_master, __result, __instance.warningItem);
    }

    private static bool MatchesWarning(SingleAnguish actor, BossAttackWarning warning) =>
        actor != null && actor.Behaviour != null && AttackWarning(actor.Behaviour) == warning;

    [HarmonyPostfix]
    [HarmonyPatch(typeof(BossSplineFollowingProjectileAttack), nameof(BossSplineFollowingProjectileAttack.Shoot),
        new[] { typeof(BezierSplines.BezierSpline), typeof(AnimationCurve), typeof(float) })]
    private static void TrackMace(BossSplineFollowingProjectileAttack __instance)
    {
        var mace = _master != null ? _master.Behaviour.singleAnguishMace : null;
        if (mace == null || __instance != mace.Behaviour.maceAttack || !IsAuthority(_master))
            return;
        var shot = __instance.GetCurrentProjectile();
        if (shot == null)
            return;
        UniversalProjectileSync.ObserveBossProjectile(_master, shot);
        TrackEffect(_master, shot.gameObject, __instance.projectilePrefab);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(BossEnemySpawn), nameof(BossEnemySpawn.Spawn))]
    private static void SendSummon(BossEnemySpawn __instance, Vector2 __0, Vector2 __1, float __2, Enemy __result)
    {
        if (__result == null || !IsAuthority(_master) || __instance != ShieldSpawn())
            return;
        string id = Protocol.ThreeAnguishesMinionPrefix + (++_nextSummon).ToString(CultureInfo.InvariantCulture);
        Summons.Add(id, __result);
        EnemySync.TrySendRoomEvent(Protocol.ThreeAnguishesSummonMessage + "/" + id + "/" +
            string.Format(CultureInfo.InvariantCulture, "{0:R}/{1:R}/{2:R}/{3:R}/{4:R}", __0.x, __0.y, __1.x, __1.y, __2));
    }

    private static BossEnemySpawn ShieldSpawn() =>
        _master != null ? _master.Behaviour?.singleAnguishShield?.Behaviour?.shieldAttack : null;

    private static bool TrySpawnReplica(string[] parts)
    {
        string id = parts[2];
        var spawn = ShieldSpawn();
        if (spawn == null || !id.StartsWith(Protocol.ThreeAnguishesMinionPrefix, StringComparison.Ordinal) ||
            Summons.ContainsKey(id) || EnemySync.IsEncounterEnemyDefeated(id) ||
            !InteractableSoundSync.TryNumber(parts[3], out float x) ||
            !InteractableSoundSync.TryNumber(parts[4], out float y) ||
            !InteractableSoundSync.TryNumber(parts[5], out float dx) ||
            !InteractableSoundSync.TryNumber(parts[6], out float dy) ||
            !InteractableSoundSync.TryNumber(parts[7], out float delay) || delay < 0f || delay > 5f)
            return true;
        if (spawn.spawnedEnemies.Count >= spawn.maxEnemies)
            return false;
        var enemy = spawn.Spawn(new Vector2(x, y), new Vector2(dx, dy), delay, null);
        if (enemy != null)
            Summons.Add(id, enemy);
        return true;
    }

    [HarmonyTranspiler, HarmonyPatch(typeof(TresAngustiasMaster), nameof(TresAngustiasMaster.Damage), new[] { typeof(Hit) })]
    private static IEnumerable<CodeInstruction> DamageWhilePartyLives(IEnumerable<CodeInstruction> instructions)
    {
        var getter = AccessTools.PropertyGetter(typeof(VariableAttribute), nameof(VariableAttribute.Current));
        var readPartyLife = AccessTools.DeclaredMethod(typeof(ThreeAnguishesSync), nameof(ReadPartyLife));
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

    private static void RestoreAnimators()
    {
        foreach (var part in Parts)
            if (part?.Animator != null && part.Animated)
            {
                part.Animator.fireEvents = part.OriginalFireEvents;
                part.Animator.applyRootMotion = part.OriginalRootMotion;
                part.Animated = false;
            }
    }

    private static void StopReplicaTrails()
    {
        if (!_receivedPose)
            return;
        foreach (var part in Parts)
            if (part?.Trail != null)
                part.Trail.EnableGhostTrail = false;
    }

    internal static void ClearMotion()
    {
        StopReplicaTrails();
        ClearAttackVisuals();
        RestoreAnimators();
        Array.Clear(Parts, 0, Parts.Length);
        _master = null;
        Timeline.Clear();
        _receivedPose = false;
        _pendingTraps = false;
        _nextPose = 0f;
        PendingSummons.Clear();
    }

    internal static void ClearRoom()
    {
        ClearMotion();
        Summons.Clear();
        _introFinished = null;
        _nextSummon = 0;
    }
}
