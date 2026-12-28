using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using Gameplay.GameControllers.AnimationBehaviours.Enemies.Bosses.BejeweledBoss;
using Gameplay.GameControllers.Bosses.BejeweledSaint;
using Gameplay.GameControllers.Bosses.BejeweledSaint.Animation;
using Gameplay.GameControllers.Bosses.BejeweledSaint.Attack;
using Gameplay.GameControllers.Bosses.BejeweledSaint.IA;
using Gameplay.GameControllers.Bosses.BossFight;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

internal static class MelquiadesSync
{
    internal const string CampaignRoom = Protocol.MelquiadesRoom;
    internal const string BossRushRoom = Protocol.MelquiadesBossRushRoom;
    internal const string BossId = "BS05";
    internal const string HolderPrefix = BossId + ":holder:";
    internal const string HeadPartSuffix = ":head";
    internal const byte HeadSpriteFrame = 64;

    private sealed class ReplicaPart
    {
        internal RemoteTransformSmoother Motion;
        internal float ReceivedAt = float.NegativeInfinity;
        internal readonly Queue<PartFrame> Frames = new();
    }

    private struct PartFrame
    {
        internal float Time;
        internal BossSyncManager.BossState State;
    }

    private struct AnimatorSettings
    {
        internal bool FireEvents;
        internal bool RootMotion;
        internal bool Enabled;
        internal float Speed;
    }

    private struct PendingEffect
    {
        internal string Room;
        internal string[] Fields;
        internal float ExpiresAt;
    }

    private const float EffectLifetime = 0.6f;
    private const int MaxPendingEffects = 32;

    private static readonly Queue<PendingEffect> PendingEffects = new();
    private static readonly List<BossChoreographySync.BossPart> Parts = new();
    private static readonly Dictionary<Transform, ReplicaPart> Playback = new();
    private static readonly Dictionary<Animator, AnimatorSettings> Animators = new();
    private static readonly Dictionary<Collider2D, bool> Colliders = new();
    private static BejeweledSaintHead _rig;
    private static BejeweledSaintHead _replica;

    internal static bool IsRoom(string scene) => scene == CampaignRoom || scene == BossRushRoom;
    private static string CurrentRoom => Core.LevelManager?.currentLevel?.LevelName;
    private static bool InCoop => IsRoom(CurrentRoom) && Main.Multiplayer?.NetworkManager.IsConnected == true;

    internal static BossFightManager FindFight() => BossSyncManager.FindFight(CurrentRoom, BossId);

    internal static bool IsEncounter(BossFightManager fight) => InCoop && fight?.Boss is BejeweledSaintHead;

    internal static bool IsAuthority(Enemy boss) => boss is BejeweledSaintHead && InCoop &&
        Main.Multiplayer.SteamSessionManager.IsHost && EnemySync.HasAuthoritativeTargets &&
        FindFight()?.IsFightStarted == true;

    private static BejeweledSaintHead FindCombatBoss()
    {
        var fight = FindFight();
        var boss = fight?.Boss as BejeweledSaintHead;
        return fight?.IsFightStarted == true && boss != null && !boss.Dead &&
            !BossNativePresentation.IsPlaying(boss) ? boss : null;
    }

    private static BejeweledSaintBehaviour GetBehaviour(BejeweledSaintHead boss) =>
        boss != null ? boss.EnemyBehaviour as BejeweledSaintBehaviour : null;

    private static BejeweledSaintHolder[] GetHolders(BejeweledSaintHead boss) =>
        boss != null && boss.WholeBoss != null && boss.WholeBoss.HoldersManager != null
            ? boss.WholeBoss.HoldersManager.Holders : null;

    internal static IEnumerable<BossChoreographySync.BossPart> GetParts(BejeweledSaintHead boss)
    {
        if (boss == null || boss.WholeBoss == null)
            return Parts;

        if (_rig != boss)
        {
            ClearReplica();
            Parts.Clear();
            _rig = boss;

            var whole = boss.WholeBoss;
            if (whole.transform != boss.transform)
                AddPart(":skeleton", whole.transform, whole.GetComponent<SpriteRenderer>(), whole.GetComponent<Animator>());
            AddPart(HeadPartSuffix, boss.transform, boss.SpriteRenderer, boss.Animator, boss.DamageArea?.DamageAreaCollider);
            AddActor(":arm", whole.AttackArm);
            AddActor(":staff-root", GetBehaviour(boss)?.StaffRoot);
            if (whole.CastArm != null)
                AddPart(":cast-arm", whole.CastArm.transform, whole.CastArm.GetComponentInChildren<SpriteRenderer>(true),
                    whole.CastArm.Animator);

            var holders = GetHolders(boss);
            if (holders != null)
                for (int i = 0; i < holders.Length; i++)
                    if (holders[i] != null)
                        AddPart(":holder-pose:" + i, holders[i].transform, holders[i].SpriteRenderer,
                            holders[i].Animator, holders[i].DamageArea);

            var hands = whole.HandsManager != null ? whole.HandsManager.SmashHands : null;
            if (hands != null)
                for (int i = 0; i < hands.Length; i++)
                    AddActor(":hand:" + i, hands[i]);
            Parts.Sort((left, right) => Depth(left.Transform).CompareTo(Depth(right.Transform)));
        }
        return Parts;
    }

    private static int Depth(Transform transform)
    {
        int depth = 0;
        for (var parent = transform.parent; parent != null; parent = parent.parent)
            depth++;
        return depth;
    }

    private static void AddActor(string suffix, Component actor)
    {
        if (actor == null)
            return;
        AddPart(suffix, actor.transform, actor.GetComponentInChildren<SpriteRenderer>(true),
            actor.GetComponentInChildren<Animator>(true));
    }

    private static void AddPart(string suffix, Transform root, SpriteRenderer sprite, Animator animator, Collider2D collider = null)
    {
        foreach (var part in Parts)
            if (part.Transform == root)
                return;
        Parts.Add(new BossChoreographySync.BossPart(suffix, root, sprite, animator, collider));
    }

    internal static void BeginReplica(BejeweledSaintHead boss)
    {
        if (_replica == boss)
            return;
        _replica = boss;
        foreach (var part in Parts)
        {
            if (part.Collider != null && !Colliders.ContainsKey(part.Collider))
                Colliders.Add(part.Collider, part.Collider.enabled);
            var animator = part.Animator;
            if (animator == null || Animators.ContainsKey(animator))
                continue;
            Animators.Add(animator, new AnimatorSettings
            {
                FireEvents = animator.fireEvents,
                RootMotion = animator.applyRootMotion,
                Enabled = animator.enabled,
                Speed = animator.speed
            });
            animator.fireEvents = false;
            animator.applyRootMotion = false;
            if (animator == boss.Animator)
                animator.speed = 0f;
        }
        ModLog.Info($"[CoopDiag][Melquiades] Playing host rig with {Parts.Count} parts");
    }

    internal static void ApplyHostPart(BossChoreographySync.BossPart part, BossSyncManager.BossState state)
    {
        if (!Playback.TryGetValue(part.Transform, out var replica))
        {
            var motion = part.Transform.GetComponent<RemoteTransformSmoother>() ??
                part.Transform.gameObject.AddComponent<RemoteTransformSmoother>();
            motion.SetManualUpdate(true);
            Playback.Add(part.Transform, replica = new ReplicaPart { Motion = motion });
        }

        if (replica.ReceivedAt != state.ReceivedAt)
        {
            replica.ReceivedAt = state.ReceivedAt;
            bool reset = replica.Motion.SetSnapshotTarget(state.Position, state.Rotation,
                part.Transform.localScale, localPosition: false, sampleInterval: BossSyncManager.StateSendInterval,
                interpolationDelay: 0.08f, snapDistance: 4f, receivedAt: state.ReceivedAt, extrapolate: false);
            if (reset)
            {
                replica.Frames.Clear();
                ApplyVisual(part, state);
            }
            else
            {
                replica.Frames.Enqueue(new PartFrame { Time = replica.Motion.LatestSampleTime, State = state });
                if (replica.Frames.Count > 8)
                    replica.Frames.Dequeue();
            }
        }

        replica.Motion.Advance();
        PartFrame? displayed = null;
        while (replica.Frames.Count > 0 && replica.Frames.Peek().Time <= replica.Motion.RenderTime)
            displayed = replica.Frames.Dequeue();
        if (displayed.HasValue)
            ApplyVisual(part, displayed.Value.State);
    }

    private static void ApplyVisual(BossChoreographySync.BossPart part, BossSyncManager.BossState state)
    {
        if (part.Collider != null && (state.Visual & 16) != 0)
            part.Collider.enabled = (state.Visual & 32) != 0;

        var animator = part.Animator;
        if (part.Suffix == HeadPartSuffix && part.Sprite != null && (state.Visual & HeadSpriteFrame) != 0)
        {
            // The head part uses the optional text in BossState for the sprite instead of a target.
            var sprite = EnemyDeathVisuals.ResolveSprite(state.TargetName);
            if (sprite != null || string.IsNullOrEmpty(state.TargetName))
            {
                if (animator != null && animator.enabled)
                    animator.enabled = false;
                part.Sprite.sprite = sprite;
            }
        }

        // Older snapshots and unavailable sprite assets can still use the host's Animator state.
        if (animator != null && animator.isActiveAndEnabled && animator.runtimeAnimatorController != null &&
            state.AnimationHash != 0 && animator.HasState(0, state.AnimationHash))
        {
            animator.Play(state.AnimationHash, 0, state.AnimationTime);
            animator.Update(0f);
        }
        if (part.Sprite != null && (state.Visual & 8) != 0)
        {
            part.Sprite.flipX = (state.Visual & 1) != 0;
            part.Sprite.enabled = (state.Visual & (2 | 4)) == (2 | 4);
        }
    }

    private static bool CanRunAttack(BejeweledSaintBehaviour behaviour)
    {
        if (!InCoop)
            return true;
        var fight = FindFight();
        return Main.Multiplayer.SteamSessionManager.IsHost && fight?.IsFightStarted == true &&
            GetBehaviour(fight.Boss as BejeweledSaintHead) == behaviour && !BossNativePresentation.IsPlaying(fight.Boss);
    }

    [HarmonyPatch]
    private static class AttackChoice
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(BejeweledSaintBehaviour), nameof(BejeweledSaintBehaviour.LaunchAction));
            yield return AccessTools.DeclaredMethod(typeof(BejeweledSaintBehaviour), nameof(BejeweledSaintBehaviour.LaunchRandomAction));
        }

        private static bool Prefix(BejeweledSaintBehaviour __instance) => CanRunAttack(__instance);
    }

    [HarmonyPatch(typeof(BejeweledSaintAnimatorInyector), nameof(BejeweledSaintAnimatorInyector.HeadDamage))]
    private static class ReplicaHeadDamageAnimation
    {
        private static bool Prefix(BejeweledSaintAnimatorInyector __instance) =>
            _replica == null || _replica.AnimatorInyector != __instance;
    }

    [HarmonyPatch(typeof(BejeweledSaintBehaviour), nameof(BejeweledSaintBehaviour.OnUpdate))]
    private static class NativeMovement
    {
        private static bool Prefix(BejeweledSaintBehaviour __instance) =>
            _replica == null || GetBehaviour(_replica) != __instance;
    }

    [HarmonyPatch(typeof(BejeweledSaintArmAttack), "OnEnterAttackArea")]
    private static class StaffProximity
    {
        private static bool Prefix(BejeweledSaintArmAttack __instance) =>
            __instance.Owner is not BejeweledSaintHead boss || GetBehaviour(boss) == null ||
            CanRunAttack(GetBehaviour(boss));
    }

    [HarmonyPatch]
    private static class ReplicaAnimationCallbacks
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var type in new[] { typeof(BsBasicAttackBehaviour), typeof(BsSmashHandBehaviour), typeof(DivineBeamFiringBehaviour) })
                foreach (var method in AccessTools.GetDeclaredMethods(type))
                    if (method.Name == "OnStateEnter" || method.Name == "OnStateExit")
                        yield return method;
        }

        private static bool Prefix(Animator __0) => __0 == null || !Animators.ContainsKey(__0);
    }

    [HarmonyPatch(typeof(BejeweledSaintHolder), nameof(BejeweledSaintHolder.Damage))]
    private static class HolderDamage
    {
        private struct HitState
        {
            internal bool WasCollapsed;
            internal Vector3? PreviousAudioPoint;
        }

        private static bool Prefix(BejeweledSaintHolder __instance, Hit __0, out HitState __state)
        {
            __state = new HitState
            {
                WasCollapsed = __instance.IsCollapsed,
                PreviousAudioPoint = SwordImpactSync.AudioPoint
            };
            if (!InCoop)
                return true;
            if (Main.Multiplayer.SteamSessionManager.IsHost)
            {
                var collider = __instance.DamageArea;
                SwordImpactSync.AudioPoint = collider != null && collider.isActiveAndEnabled
                    ? collider.bounds.center : __instance.transform.position;
                return true;
            }
            var fight = FindFight();
            var holders = GetHolders(fight?.Boss as BejeweledSaintHead);
            int index = holders != null ? Array.IndexOf(holders, __instance) : -1;
            if (index < 0)
                return true;

            var local = Core.Logic?.Penitent;
            if (fight.IsFightStarted && !BossNativePresentation.IsPlaying(fight.Boss) &&
                local != null && !local.Dead && __0.AttackingEntity != null &&
                (__0.AttackingEntity.GetComponentInParent<Gameplay.GameControllers.Penitent.Penitent>() == local ||
                 PenitentSkillVisualSync.IsLocalAttackEffect(__0.AttackingEntity)))
                Main.Multiplayer.NetworkManager.SendBossPlayerDamage("*", CurrentRoom,
                    BossSyncManager.BossHitRequestPrefix + HolderPrefix + index.ToString(CultureInfo.InvariantCulture), __0);
            return false;
        }

        private static void Postfix(BejeweledSaintHolder __instance, HitState __state, bool __runOriginal)
        {
            if (!__runOriginal || !InCoop || !Main.Multiplayer.SteamSessionManager.IsHost)
                return;

            var holders = GetHolders(FindCombatBoss());
            int index = holders != null ? Array.IndexOf(holders, __instance) : -1;
            if (index < 0)
                return;

            bool collapsed = !__state.WasCollapsed && __instance.IsCollapsed;
            SendEffect(string.Format(CultureInfo.InvariantCulture, "arm/{0}/{1}", index, collapsed ? 1 : 0));
        }

        private static void Finalizer(HitState __state) => SwordImpactSync.AudioPoint = __state.PreviousAudioPoint;
    }

    internal static bool TryApplyHolderHit(string id, Players.OtherPlayerScript attacker, Hit hit)
    {
        if (!InCoop || !id.StartsWith(HolderPrefix, StringComparison.Ordinal))
            return false;
        if (attacker == null || attacker.IsDead || attacker.Team != Main.Multiplayer.PlayerTeam ||
            !int.TryParse(id.Substring(HolderPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int index))
            return true;
        var fight = FindFight();
        var boss = fight?.Boss as BejeweledSaintHead;
        var holders = GetHolders(boss);
        if (fight?.IsFightStarted != true || boss == null || boss.Dead || BossNativePresentation.IsPlaying(boss) ||
            holders == null || index < 0 || index >= holders.Length)
            return true;
        var holder = holders[index];
        if (holder != null && holder.isActiveAndEnabled && holder.DamageArea != null && holder.DamageArea.enabled)
        {
            hit.AttackingEntity = attacker.gameObject;
            holder.Damage(hit);
        }
        return true;
    }

    [HarmonyPatch(typeof(BsDivineBeamManager), "InstantiateSingleBeam")]
    private static class BeamSpawn
    {
        private static bool Prefix() => !InCoop || Main.Multiplayer.SteamSessionManager.IsHost;
    }

    [HarmonyPatch(typeof(BejeweledDivineBeam), nameof(BejeweledDivineBeam.OnObjectReuse))]
    private static class BeamEffects
    {
        private static void Postfix(BejeweledDivineBeam __instance)
        {
            if (!InCoop || !Main.Multiplayer.SteamSessionManager.IsHost ||
                __instance.WeaponOwner is not BejeweledSaintHead boss || boss != FindCombatBoss())
                return;

            Vector3 position = __instance.transform.position;
            SendEffect(string.Format(CultureInfo.InvariantCulture, "beam/{0:R}/{1:R}/{2:R}",
                position.x, position.y, position.z));
        }
    }

    [HarmonyPatch(typeof(BejeweledDivineBeam), nameof(BejeweledDivineBeam.Attack))]
    private static class BeamDamage
    {
        private static bool Prefix() => !InCoop || Main.Multiplayer.SteamSessionManager.IsHost;
    }

    private static void SendEffect(string effect)
    {
        Main.Multiplayer.NetworkManager.SendPlayerAudio(Protocol.MelquiadesEffectPrefix + CurrentRoom + "/" + effect);
        ModLog.Info($"[CoopDiag][Melquiades] Sent {effect}");
    }

    internal static void ReceiveEffect(string message)
    {
        if (!InCoop || Main.Multiplayer.SteamSessionManager.IsHost)
            return;

        string prefix = Protocol.MelquiadesEffectPrefix + CurrentRoom + "/";
        if (!message.StartsWith(prefix, StringComparison.Ordinal))
            return;

        string[] fields = message.Substring(prefix.Length).Split(new[] { '/' }, 4);
        if (fields[0] == "beam" ? fields.Length != 4 : fields[0] != "arm" || fields.Length != 3)
            return;

        if (PendingEffects.Count >= MaxPendingEffects)
            PendingEffects.Dequeue();
        PendingEffects.Enqueue(new PendingEffect
        {
            Room = CurrentRoom,
            Fields = fields,
            ExpiresAt = Time.unscaledTime + EffectLifetime
        });
    }

    internal static void UpdateEffects()
    {
        if (PendingEffects.Count == 0)
            return;
        if (!InCoop || Main.Multiplayer.SteamSessionManager.IsHost)
        {
            PendingEffects.Clear();
            return;
        }

        var boss = FindCombatBoss();
        int count = PendingEffects.Count;
        for (int i = 0; i < count; i++)
        {
            var effect = PendingEffects.Dequeue();
            if (effect.Room != CurrentRoom)
                continue;
            if (effect.ExpiresAt < Time.unscaledTime)
            {
                ModLog.Warn($"[CoopDiag][Melquiades] Timed out waiting to play {effect.Fields[0]}");
                continue;
            }
            if (boss == null || !TryPlayEffect(boss, effect.Fields))
                PendingEffects.Enqueue(effect);
        }
    }

    private static bool TryPlayEffect(BejeweledSaintHead boss, string[] fields)
    {
        if (fields[0] == "beam")
        {
            if (!TryReadCoordinate(fields[1], out float x) || !TryReadCoordinate(fields[2], out float y) ||
                !TryReadCoordinate(fields[3], out float z))
                return true;
            var manager = boss.WholeBoss?.BeamManager;
            if (manager == null || manager.DivineBeamOrigin == null || manager.DivineBeam == null || PoolManager.Instance == null)
                return false;

            var position = new Vector3(x, y, z);
            var instance = PoolManager.Instance.ReuseObject(manager.DivineBeam, position, Quaternion.identity, false, 1);
            if (instance?.GameObject == null)
                return false;
            ModLog.Info($"[CoopDiag][Melquiades] Played beam {position}");
            return true;
        }

        if (!int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
            !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out int flags) || flags > 1)
            return true;
        var holders = GetHolders(boss);
        if (holders == null)
            return false;
        if (index >= holders.Length || holders[index] == null)
            return true;

        var holder = holders[index];
        if (holder.DamageEffect == null)
            return false;
        holder.DamageEffect.Blink(0f, 0.1f);
        bool collapsed = (flags & 1) != 0;
        ModLog.Info($"[CoopDiag][Melquiades] Played arm hit index={index} collapsed={collapsed}");
        return true;
    }

    private static bool TryReadCoordinate(string value, out float coordinate) =>
        float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out coordinate) &&
        !float.IsNaN(coordinate) && !float.IsInfinity(coordinate);

    [HarmonyPatch]
    private static class StaffEffects
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(BejeweledSaintArmAttack), "PlaySlashFX");
            yield return AccessTools.DeclaredMethod(typeof(BejeweledSaintArmAttack), "PlayImpactFX");
        }

        private static void Prefix(BejeweledSaintArmAttack __instance, out EnemyNativeEffects.Scope __state) =>
            __state = IsAuthority(__instance.Owner)
                ? EnemyNativeEffects.Enter(__instance.Owner, __instance.transform) : default;

        private static void Finalizer(EnemyNativeEffects.Scope __state) => EnemyNativeEffects.Exit(__state);
    }

    internal static void PrepareDeath(Enemy boss)
    {
        if (_replica != null && ReferenceEquals(_replica, boss))
            ClearReplica(restoreColliders: false);
    }

    internal static void ClearRoom()
    {
        PendingEffects.Clear();
        ClearReplica();
        _rig = null;
        Parts.Clear();
    }

    private static void ClearReplica(bool restoreColliders = true)
    {
        if (restoreColliders)
            foreach (var entry in Colliders)
                if (entry.Key != null)
                    entry.Key.enabled = entry.Value;
        Colliders.Clear();
        var headAnimator = _replica != null ? _replica.Animator : null;
        foreach (var entry in Animators)
            if (entry.Key != null)
            {
                entry.Key.fireEvents = entry.Value.FireEvents;
                entry.Key.applyRootMotion = entry.Value.RootMotion;
                if (entry.Key == headAnimator)
                {
                    entry.Key.speed = entry.Value.Speed;
                    entry.Key.enabled = entry.Value.Enabled;
                }
            }
        foreach (var playback in Playback.Values)
            if (playback.Motion != null)
                playback.Motion.Stop();
        Animators.Clear();
        Playback.Clear();
        _replica = null;
    }
}
