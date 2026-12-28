using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Blasphemous.ModdingAPI;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.BossFight;
using Gameplay.GameControllers.Bosses.Isidora;
using Gameplay.GameControllers.Bosses.Isidora.Audio;
using Gameplay.GameControllers.Bosses.Quirce.Attack;
using Gameplay.GameControllers.Enemies.BellGhost;
using Gameplay.GameControllers.Enemies.Projectiles;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Penitent;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

internal static class IsidoraSync
{
    internal const string CampaignRoom = "D01BZ08S01";
    internal const string BossRushRoom = "D22Z01S18";
    internal const string BossId = "BS201";
    internal const string ArenaReadyMessage = "coop/isidora/arena-ready";
    internal const string IntroReadyMessage = "coop/isidora/intro-ready";

    private static readonly HashSet<string> ArenaReady = new();
    private static readonly HashSet<string> IntroReady = new();
    private static readonly Dictionary<HomingProjectile, GameObject> FlameTargets = new();
    private static readonly Dictionary<GameObject, Renderer[]> HiddenBlasts = new();
    private static readonly List<GameObject> RetiredBlasts = new();

    private static BossFightManager _fight;
    private static bool _sentArenaReady, _sentIntroReady, _introStarted;
    private static bool _deferredOpeningAttack, _openingAttackReleased;
    private static int _audioPhase;
    private static bool _applyingAudioPhase;
    private static Animator _bonfireAnimator;
    private static bool _bonfireFireEvents;

    private static string Room => Core.LevelManager?.currentLevel?.LevelName;
    private static bool InCoop => IsRoom(Room) && Main.Multiplayer?.NetworkManager.IsConnected == true;

    internal static bool IsRoom(string room) => room == CampaignRoom || room == BossRushRoom;
    internal static bool IsEncounter(BossFightManager fight) => InCoop && fight?.Boss is Isidora;

    internal static BossFightManager FindFight()
    {
        if (!InCoop)
            return null;
        if (_fight == null || !_fight.gameObject.scene.isLoaded ||
            !BreakableSyncManager.IsRoomLayer(Room, _fight.gameObject.scene.name))
            _fight = BossSyncManager.FindFight(Room, BossId);
        return _fight;
    }

    private static bool PartyReady(HashSet<string> ready)
    {
        var multiplayer = Main.Multiplayer;
        foreach (var player in multiplayer.OtherPlayerManager.AllConnectedPlayers)
        {
            if (player == null || player.Team != multiplayer.PlayerTeam ||
                multiplayer.WorldResetManager.IsTeammateDead(player.Name))
                continue;
            if (player.CurrentScene != Room || player.IsWatchingOtherRoom || !ready.Contains(player.Name))
                return false;
        }
        return true;
    }

    internal static bool CanReleaseCombat(BossFightManager fight)
    {
        if (!IsEncounter(fight))
            return true;
        var multiplayer = Main.Multiplayer;
        if (multiplayer.SteamSessionManager.IsHost)
            return PartyReady(ArenaReady);

        if (!_sentArenaReady)
        {
            multiplayer.NetworkManager.SendPlayerAudio(ArenaReadyMessage);
            _sentArenaReady = true;
        }
        return true;
    }

    internal static void ReceiveReady(string playerName, bool intro)
    {
        if (!InCoop || !Main.Multiplayer.SteamSessionManager.IsHost)
            return;
        var player = Main.Multiplayer.OtherPlayerManager.FindConnectedPlayer(playerName);
        if (player == null || player.Team != Main.Multiplayer.PlayerTeam || player.CurrentScene != Room || player.IsWatchingOtherRoom)
            return;
        if ((intro ? IntroReady : ArenaReady).Add(playerName))
            ModLog.Info($"[CoopDiag][Isidora] {playerName} ready for {(intro ? "attacks" : "native entrance")}");
    }

    internal static void UpdateIntroduction(BossFightManager fight)
    {
        if (!IsEncounter(fight) || !_introStarted || _sentIntroReady ||
            Main.Multiplayer.SteamSessionManager.IsHost || BossNativePresentation.IsPlaying(fight.Boss))
            return;
        Main.Multiplayer.NetworkManager.SendPlayerAudio(IntroReadyMessage);
        _sentIntroReady = true;
    }

    internal static bool IsWaitingForIntroduction(BossFightManager fight) =>
        IsEncounter(fight) && fight.IsFightStarted && (!_introStarted ||
        (Main.Multiplayer.SteamSessionManager.IsHost && !PartyReady(IntroReady)));

    private static bool IsCombatPending(Isidora boss)
    {
        if (!InCoop || boss == null)
            return false;
        var fight = FindFight();
        return fight?.Boss == boss && (!fight.IsFightStarted || BossNativePresentation.IsPlaying(boss) ||
            IsWaitingForIntroduction(fight));
    }

    [HarmonyPatch(typeof(IsidoraBehaviour), nameof(IsidoraBehaviour.StartIntro))]
    private static class RecordIntroduction
    {
        private static void Postfix(IsidoraBehaviour __instance, bool __runOriginal)
        {
            if (__runOriginal && InCoop && FindFight()?.Boss == __instance.Isidora)
                _introStarted = true;
        }
    }

    internal static void ResumeOpeningAttack(Isidora boss)
    {
        if (!_deferredOpeningAttack || boss.Dead)
            return;
        _deferredOpeningAttack = false;
        _openingAttackReleased = true;
        boss.Behaviour.LaunchAutomaticAction();
        ModLog.Info("[CoopDiag][Isidora] Opening attack released");
    }

    [HarmonyPatch(typeof(IsidoraBehaviour), nameof(IsidoraBehaviour.LaunchAutomaticAction))]
    private static class WaitBeforeAutomaticAttack
    {
        private static bool Prefix(IsidoraBehaviour __instance)
        {
            if (!InCoop || FindFight()?.Boss != __instance.Isidora)
                return true;
            if (!Main.Multiplayer.SteamSessionManager.IsHost)
                return false;
            if (_openingAttackReleased)
                return true;
            // The intro callback queues the opener once. Resume it after the host assigns the target.
            _deferredOpeningAttack = true;
            return false;
        }
    }

    [HarmonyPatch(typeof(IsidoraBehaviour), nameof(IsidoraBehaviour.LaunchAction))]
    private static class WaitBeforeAttack
    {
        private static bool Prefix(IsidoraBehaviour __instance) => !IsCombatPending(__instance.Isidora);
    }

    [HarmonyPatch(typeof(Isidora), nameof(Isidora.Damage), new[] { typeof(Hit) })]
    private static class WaitBeforeDamage
    {
        [HarmonyPriority(Priority.First)]
        private static bool Prefix(Isidora __instance) => !IsCombatPending(__instance);
    }

    private static bool CanDecidePhase(IsidoraBehaviour behaviour) =>
        !InCoop || Main.Multiplayer.SteamSessionManager.IsHost || FindFight()?.Boss != behaviour.Isidora;

    [HarmonyPatch(typeof(IsidoraBehaviour), "CheckCurrentPhase")]
    private static class AuthoritativePhase
    {
        private static bool Prefix(IsidoraBehaviour __instance) => CanDecidePhase(__instance);
    }

    [HarmonyPatch(typeof(IsidoraBehaviour), "CheckToAdvancePhase")]
    private static class AuthoritativePhaseAfterAttack
    {
        private static bool Prefix(IsidoraBehaviour __instance, ref bool __result)
        {
            if (CanDecidePhase(__instance))
                return true;
            __result = false;
            return false;
        }
    }

    [HarmonyPatch(typeof(IsidoraBehaviour), nameof(IsidoraBehaviour.Death))]
    private static class RestoreNativeEnding
    {
        private static void Prefix(IsidoraBehaviour __instance)
        {
            if (InCoop && FindFight()?.Boss == __instance.Isidora)
                RestoreBonfireAnimator();
        }
    }

    [HarmonyPatch]
    private static class SyncMusicPhase
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(IsidoraAudio), nameof(IsidoraAudio.SetPhaseBridge));
            yield return AccessTools.DeclaredMethod(typeof(IsidoraAudio), nameof(IsidoraAudio.SetSecondPhase));
        }

        private static bool Prefix(IsidoraAudio __instance, MethodBase __originalMethod)
        {
            if (!InCoop || FindFight()?.Boss is not Isidora boss || boss.Audio != __instance)
                return true;
            if (!Main.Multiplayer.SteamSessionManager.IsHost)
                return _applyingAudioPhase;
            // FMOD updates currentAudioPhase on a later music marker.
            _audioPhase = __originalMethod.Name == nameof(IsidoraAudio.SetPhaseBridge) ? 1 : 2;
            return true;
        }
    }

    internal static byte PackPhase(Isidora boss)
    {
        if (!InCoop || boss.Behaviour == null)
            return 0;
        return (byte)(((int)boss.Behaviour.currentPhase << 4) | (_audioPhase << 6));
    }

    internal static void ApplyPhase(Isidora boss, byte visual)
    {
        if (!InCoop || boss.Behaviour == null || boss.Audio == null)
            return;
        int phase = (visual >> 4) & 3;
        if (phase <= 2 && boss.Behaviour.currentPhase != (IsidoraBehaviour.ISIDORA_PHASES)phase)
        {
            boss.Behaviour.currentPhase = (IsidoraBehaviour.ISIDORA_PHASES)phase;
            ModLog.Info($"[CoopDiag][Isidora] Applied phase {boss.Behaviour.currentPhase}");
        }

        int audioPhase = visual >> 6;
        if (audioPhase <= _audioPhase || audioPhase > 2)
            return;
        _applyingAudioPhase = true;
        try
        {
            if (audioPhase == 1)
                boss.Audio.SetPhaseBridge();
            else
                boss.Audio.SetSecondPhase();
            _audioPhase = audioPhase;
        }
        finally
        {
            _applyingAudioPhase = false;
        }
    }

    internal static void ApplyBonfirePose(Enemy partner, BossSyncManager.BossState state)
    {
        if (!InCoop || partner is not HomingBonfire bonfire || !EnemySync.IsRoomSyncActive ||
            (state.Visual & 2) == 0 || bonfire.Animator == null || state.AnimationHash == 0)
            return;

        var animator = bonfire.Animator;
        if (animator != _bonfireAnimator)
        {
            RestoreBonfireAnimator();
            _bonfireAnimator = animator;
            _bonfireFireEvents = animator.fireEvents;
            animator.fireEvents = false;
        }
        if (!animator.isActiveAndEnabled || !animator.HasState(0, state.AnimationHash))
            return;
        var local = animator.GetCurrentAnimatorStateInfo(0);
        if (local.fullPathHash != state.AnimationHash || Mathf.Abs(local.normalizedTime - state.AnimationTime) > 0.2f)
            animator.Play(state.AnimationHash, 0, state.AnimationTime);
    }

    private static void RestoreBonfireAnimator()
    {
        if (_bonfireAnimator != null)
            _bonfireAnimator.fireEvents = _bonfireFireEvents;
        _bonfireAnimator = null;
    }

    private static Vector3 TargetPosition(Vector3 nativePosition)
    {
        var fight = FindFight();
        return fight?.IsFightStarted == true && fight.Boss.Target != null
            ? fight.Boss.Target.transform.position : nativePosition;
    }

    [HarmonyPatch]
    private static class RetargetAttacks
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            string[] actions =
            {
                "FirstCombo_EnemyAction", "SecondCombo_EnemyAction", "ThirdCombo_EnemyAction", "HorizontalDash_EnemyAction",
                "InvisibleHorizontalDash_EnemyAction", "PhaseSwitchAttack_EnemyAction", "ChargedBlastsAttack_EnemyAction"
            };

            var invisibleDash = AccessTools.Inner(typeof(IsidoraBehaviour), "InvisibleHorizontalDash_EnemyAction");
            yield return AccessTools.DeclaredMethod(invisibleDash, "CheckIfNearPenitentToAppear");

            foreach (string action in actions)
            {
                var actionType = AccessTools.Inner(typeof(IsidoraBehaviour), action);
                foreach (var nested in actionType.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                    if (nested.Name.StartsWith("<BaseCoroutine>", StringComparison.Ordinal) &&
                        typeof(IEnumerator).IsAssignableFrom(nested))
                        yield return AccessTools.DeclaredMethod(nested, nameof(IEnumerator.MoveNext));
            }
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var nativePosition = AccessTools.Method(typeof(Penitent), nameof(Penitent.GetPosition));
            var targetPosition = AccessTools.DeclaredMethod(typeof(IsidoraSync), nameof(TargetPosition));
            foreach (var instruction in instructions)
            {
                yield return instruction;
                if (instruction.Calls(nativePosition))
                    yield return new CodeInstruction(OpCodes.Call, targetPosition);
            }
        }
    }

    [HarmonyPatch(typeof(HomingBonfireAttack), "SetupProjectileWeapon")]
    private static class RegisterFlame
    {
        private static void Postfix(HomingBonfireAttack __instance, ProjectileWeapon __0)
        {
            if (!InCoop || __0 == null || __instance.EntityOwner is not Enemy owner)
                return;
            var fight = FindFight();
            if (fight == null || (fight.Boss != owner && BossChoreographySync.GetPartner(fight.Boss) != owner))
                return;
            var projectile = __0.GetComponentInParent<HomingProjectile>();
            if (projectile == null)
                return;
            if (!__instance.ChargesIsidora && projectile.TargetsPenitent)
                FlameTargets[projectile] = fight.Boss.Target;
            else
                FlameTargets.Remove(projectile);
            EnemyProjectileSync.ObserveBossProjectile(owner, projectile);
        }
    }

    [HarmonyPatch(typeof(HomingProjectile), "CalculateTargetPosition")]
    private static class FlameTarget
    {
        private static void Postfix(HomingProjectile __instance, ref Vector2 __result)
        {
            if (!InCoop || !__instance.TargetsPenitent || !FlameTargets.TryGetValue(__instance, out var target) ||
                Core.Logic?.Penitent == null)
                return;
            Vector3 native = Core.Logic.Penitent.GetPosition();
            if (target == null || target.GetComponent<Players.OtherPlayerScript>()?.IsDead == true)
            {
                __result += (Vector2)(TargetPosition(native) - native);
                return;
            }
            if (target != Core.Logic.Penitent.gameObject)
                __result += (Vector2)(target.transform.position - native);
        }
    }

    [HarmonyPatch(typeof(BossAreaSummonAttack), "InstantiateArea")]
    private static class SharedBlast
    {
        private static void Postfix(BossAreaSummonAttack __instance, GameObject __0, GameObject __result)
        {
            if (!InCoop || !EnemySync.IsRoomSyncActive || __result == null)
                return;
            var fight = FindFight();
            if (fight?.IsFightStarted != true || fight.Boss is not Isidora boss || boss.Behaviour?.blastAttack != __instance)
                return;

            if (BossChoreographySync.IsAuthority(boss))
            {
                EnemyProjectileSync.RetireNativeEffect(__result);
                EnemyProjectileSync.ObserveNativeEffect(boss, __result, __0, fastParticles: true);
            }
            else if (BossChoreographySync.IsReplica(boss) && !HiddenBlasts.ContainsKey(__result))
            {
                var visible = new List<Renderer>();
                foreach (var renderer in __result.GetComponentsInChildren<Renderer>(true))
                    if (renderer.enabled)
                    {
                        visible.Add(renderer);
                        renderer.enabled = false;
                    }
                HiddenBlasts.Add(__result, visible.ToArray());
            }
        }
    }

    internal static void UpdateEffects()
    {
        bool mirroring = InCoop && EnemySync.IsRoomSyncActive;
        if (!mirroring)
            RestoreBonfireAnimator();

        foreach (var entry in HiddenBlasts)
            if (!mirroring || entry.Key == null || !entry.Key.activeSelf)
                RetiredBlasts.Add(entry.Key);
            else
                foreach (var renderer in entry.Value)
                    if (renderer != null && renderer.enabled)
                        renderer.enabled = false;

        foreach (var effect in RetiredBlasts)
        {
            RestoreBlast(HiddenBlasts[effect]);
            HiddenBlasts.Remove(effect);
        }
        RetiredBlasts.Clear();
    }

    private static void RestoreBlast(Renderer[] renderers)
    {
        foreach (var renderer in renderers)
            if (renderer != null)
                renderer.enabled = true;
    }

    internal static void ClearRoom()
    {
        _fight = null;
        _sentArenaReady = _sentIntroReady = _introStarted = false;
        _deferredOpeningAttack = _openingAttackReleased = false;
        _audioPhase = 0;
        _applyingAudioPhase = false;
        ArenaReady.Clear();
        IntroReady.Clear();
        FlameTargets.Clear();
        RestoreBonfireAnimator();
        foreach (var renderers in HiddenBlasts.Values)
            RestoreBlast(renderers);
        HiddenBlasts.Clear();
        RetiredBlasts.Clear();
    }
}
