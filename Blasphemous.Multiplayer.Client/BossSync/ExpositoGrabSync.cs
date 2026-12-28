using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Common;
using Framework.FrameworkCore.Attributes.Logic;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.BlindBaby;
using Gameplay.GameControllers.Bosses.BossFight;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Effects.Player.GhostTrail;
using HarmonyLib;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using UnityEngine;
using Object = UnityEngine.Object;
using Penitent = Gameplay.GameControllers.Penitent.Penitent;

namespace Blasphemous.Multiplayer.Client.BossSync;

[HarmonyPatch]
internal static class ExpositoGrabSync
{
    internal const string BossId = "BS06";
    internal const string BabyPoseSuffix = ":blind-baby";
    private const float NativeExecutionSeconds = 3f;
    private const float ExecutionWatchdogGrace = 0.3f;
    private const float GrabResolutionGrace = 0.5f;
    private const float MaximumPoseRecoverySeconds = 4f;
    private const BindingFlags DiagnosticMemberFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class Grab
    {
        internal BlindBabyGrabManager Manager;
        internal WickerWurm Boss;
        internal int Id;
        internal string Target;
        internal string Victim;
        internal bool Resolved;
        internal bool Executing;
        internal bool TrailsBefore;
        internal Penitent LocalVictim;
        internal bool SpriteWasEnabled;
        internal bool CastShadow;
        internal Coroutine SuccessRoutine;
        internal float ResolveBy;
        internal float NativeFinishAt;
        internal float FinishAt;
        internal float ResumeSwayAt;
        internal float ResetPoseAt;
        internal bool SwayResumed;
    }

    private static readonly MethodInfo Success =
        AccessTools.DeclaredMethod(typeof(BlindBabyGrabManager), "GrabSuccessCoroutine");
    private static readonly MethodInfo KillPlayer =
        AccessTools.DeclaredMethod(typeof(BlindBabyGrabManager), "KillPlayer");
    private static readonly MethodInfo ReturnBaby =
        AccessTools.DeclaredMethod(typeof(BlindBabyGrabManager), "ReturnBabyToIdle");
    private static readonly MethodInfo SetCry =
        AccessTools.DeclaredMethod(typeof(BlindBabyGrabManager), "SetCry");
    private static readonly AccessTools.FieldRef<BlindBabyGrabManager, Animator> BabyAnimator =
        AccessTools.FieldRefAccess<BlindBabyGrabManager, Animator>("babyAnimator");
    private static readonly AccessTools.FieldRef<BlindBabyGrabManager, float> MovementDuration =
        AccessTools.FieldRefAccess<BlindBabyGrabManager, float>("movementDuration");
    private static readonly AccessTools.FieldRef<BlindBabyGrabManager, bool> MoveTowardsPenitent =
        AccessTools.FieldRefAccess<BlindBabyGrabManager, bool>("moveTowardsPenitent");
    private static readonly AccessTools.FieldRef<BlindBabyGrabManager, bool> HasGrabbed =
        AccessTools.FieldRefAccess<BlindBabyGrabManager, bool>("hasGrabbedPenitent");
    private static readonly Collider2D[] Contacts = new Collider2D[16];
    private static Grab _grab;
    private static Grab _recovering;
    private static WickerWurm _deferredGrabBoss;
    private static RemoteTransformSmoother _babyMotion;
    private static float _babyPoseReceivedAt = float.NegativeInfinity;
    private static int _lastId;
    private static bool _startingFromHost;

    private static string Room => Core.LevelManager?.currentLevel?.LevelName;

    private static bool InEncounter => Main.Multiplayer?.NetworkManager?.IsConnected == true &&
        Main.Multiplayer.SteamSessionManager?.IsInLobby == true && Main.Multiplayer.CurrentlyInLevel &&
        Core.LevelManager?.InsideChangeLevel == false && Protocol.IsExpositoRoom(Room);

    internal static bool IsEncounter(BossFightManager fight) =>
        fight?.Boss is WickerWurm && Protocol.IsExpositoRoom(Room) &&
        BreakableSyncManager.IsRoomLayer(Room, fight.gameObject.scene.name);

    internal static BlindBabyGrabManager GetBaby(Enemy boss) =>
        Protocol.IsExpositoRoom(Room) && boss is WickerWurm wurm &&
        !wurm.Dead && wurm.Behaviour != null ? wurm.Behaviour.blindBaby : null;

    internal static void ApplyBabyPose(WickerWurm boss, Vector3 position, Quaternion rotation, float receivedAt)
    {
        var baby = GetBaby(boss);
        if (baby == null || !baby.isActiveAndEnabled)
            return;

        if (_babyMotion == null || _babyMotion.transform != baby.transform)
        {
            if (_babyMotion != null)
                _babyMotion.Stop();
            _babyMotion = baby.GetComponent<RemoteTransformSmoother>() ??
                baby.gameObject.AddComponent<RemoteTransformSmoother>();
            _babyMotion.SetManualUpdate(true);
            _babyPoseReceivedAt = float.NegativeInfinity;
        }

        if (_babyPoseReceivedAt != receivedAt)
        {
            _babyPoseReceivedAt = receivedAt;
            _babyMotion.SetSnapshotTarget(position, rotation, baby.transform.localScale, localPosition: false,
                sampleInterval: BossSyncManager.StateSendInterval, interpolationDelay: 0.08f,
                snapDistance: 4f, receivedAt: receivedAt, extrapolate: false);
        }
        _babyMotion.Advance();
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(BlindBabyGrabManager), nameof(BlindBabyGrabManager.StartGrabAttack))]
    private static bool StartGrab(BlindBabyGrabManager __instance)
    {
        var boss = FindWurm();
        if (boss == null || boss.Behaviour.blindBaby != __instance)
            return true;
        if (!Main.Multiplayer.SteamSessionManager.IsHost)
        {
            if (_startingFromHost && _grab?.Manager == __instance)
                LogSnapshot("before-grab", _grab);
            return _startingFromHost;
        }
        if (_grab != null || _recovering != null)
        {
            if (_deferredGrabBoss != boss)
                ModLog.Info("[CoopDiag][Exposito] Native grab deferred until the baby is ready");
            _deferredGrabBoss = boss;
            return false;
        }
        _deferredGrabBoss = null;
        var guest = ExpositoWurmSync.GetCombatGuestTarget(boss);
        var local = Core.Logic?.Penitent;
        if (guest == null && (local == null || local.Dead || local.CurrentLife <= 0f))
            return false;
        string player = guest != null ? guest.PlayerName : Main.Multiplayer.PlayerName;
        _grab = new Grab
        {
            Manager = __instance,
            Boss = boss,
            Id = ++_lastId,
            Target = player,
            ResolveBy = Time.time + Mathf.Max(0f, __instance.anticipationDuration * 0.75f) +
                Mathf.Max(0f, MovementDuration(__instance)) + GrabResolutionGrace
        };
        LogSnapshot("before-grab", _grab);
        FollowTarget(__instance);
        Send("start", _grab.Id, player);
        return true;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(BlindBabyGrabManager), "SetGrabPointToPlayerPosition")]
    private static bool FollowTarget(BlindBabyGrabManager __instance)
    {
        if (_grab?.Manager != __instance)
            return true;
        var target = _grab.Target == Main.Multiplayer.PlayerName ? Core.Logic?.Penitent?.transform :
            Main.Multiplayer.OtherPlayerManager.FindActivePlayer(_grab.Target)?.transform;
        if (target != null)
        {
            var marker = __instance.grabPointTransform;
            var point = marker.position;
            point.x = target.position.x;
            marker.position = point;
        }
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(BlindBabyGrabManager), "TryGrabPlayer")]
    private static bool ResolveGrab(BlindBabyGrabManager __instance, Collider2D ___attackCollider)
    {
        if (_grab?.Manager != __instance)
            return FindWurm()?.Behaviour.blindBaby != __instance;
        if (_grab.Resolved)
            return false;
        if (!Main.Multiplayer.SteamSessionManager.IsHost)
        {
            __instance.StartCoroutine(WaitForHost(_grab));
            return false;
        }

        int count = ___attackCollider.OverlapCollider(__instance.contactFilter, Contacts);
        string victim = FindVictim(_grab.Target, count);
        Array.Clear(Contacts, 0, count);
        Send("resolve", _grab.Id, victim);
        PlayResult(_grab, victim);
        return false;
    }

    private static string FindVictim(string preferred, int count)
    {
        string fallback = null;
        var local = Core.Logic?.Penitent;
        for (int i = 0; i < count; i++)
        {
            var collider = Contacts[i];
            if (collider == null)
                continue;
            var remote = collider.GetComponentInParent<OtherPlayerScript>();
            string candidate = IsLivingTeammate(remote) ? remote.PlayerName :
                CanGrabLocal(local) && collider.GetComponentInParent<Penitent>() == local ? Main.Multiplayer.PlayerName : null;
            if (candidate == preferred)
                return candidate;
            fallback ??= candidate;
        }
        return fallback;
    }

    private static bool IsLivingTeammate(OtherPlayerScript player) =>
        player != null && !player.IsDead && player.Team == Main.Multiplayer.PlayerTeam;

    [HarmonyTranspiler]
    [HarmonyPatch(typeof(WickerWurm), nameof(WickerWurm.Damage), new[] { typeof(Hit) })]
    private static IEnumerable<CodeInstruction> DamageWhilePartyLives(IEnumerable<CodeInstruction> instructions)
    {
        var currentLife = AccessTools.PropertyGetter(typeof(VariableAttribute), nameof(VariableAttribute.Current));
        var partyLife = AccessTools.DeclaredMethod(typeof(ExpositoGrabSync), nameof(ReadLifeForDamageCheck));
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(currentLife))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = partyLife;
            }
            yield return instruction;
        }
    }

    private static float ReadLifeForDamageCheck(VariableAttribute life)
    {
        float current = life.Current;
        if (current <= 0f && InEncounter && Main.Multiplayer.SteamSessionManager.IsHost)
            foreach (var player in Main.Multiplayer.OtherPlayerManager.AllActivePlayers)
                if (IsLivingTeammate(player))
                    return 1f;
        return current;
    }

    [HarmonyTranspiler]
    [HarmonyPatch(typeof(BlindBabyGrabManager), "OnSwayComplete")]
    private static IEnumerable<CodeInstruction> FollowSurvivingPlayer(IEnumerable<CodeInstruction> instructions)
    {
        var penitent = AccessTools.PropertyGetter(typeof(LogicManager), "Penitent");
        var transform = AccessTools.PropertyGetter(typeof(Component), "transform");
        var position = AccessTools.PropertyGetter(typeof(Transform), "position");
        var target = AccessTools.DeclaredMethod(typeof(ExpositoGrabSync), nameof(GetSwayTargetPosition));
        var code = new List<CodeInstruction>(instructions);
        for (int i = 0; i < code.Count; i++)
        {
            yield return code[i];
            if (i >= 2 && code[i].Calls(position) && code[i - 1].Calls(transform) && code[i - 2].Calls(penitent))
                yield return new CodeInstruction(OpCodes.Call, target);
        }
    }

    private static Vector3 GetSwayTargetPosition(Vector3 nativeTarget)
    {
        if (!InEncounter || !Main.Multiplayer.SteamSessionManager.IsHost)
            return nativeTarget;

        var guest = ExpositoWurmSync.GetCombatGuestTarget(FindWurm());
        return guest != null ? guest.transform.position : nativeTarget;
    }

    private static bool CanGrabLocal(Penitent player) => player != null && !player.Dead && !player.Status.Invulnerable &&
        !(Core.InventoryManager.IsPrayerEquipped("PR202") && player.PrayerCast.IsUsingAbility);

    private static IEnumerator WaitForHost(Grab grab)
    {
        yield return new WaitForSecondsRealtime(1.5f);
        if (_grab == grab && !grab.Resolved)
            PlayResult(grab, null);
    }

    private static void PlayResult(Grab grab, string victim)
    {
        grab.Resolved = true;
        if (string.IsNullOrEmpty(victim))
        {
            BeginRecovery(grab, missed: true);
            return;
        }

        grab.Executing = true;
        grab.Victim = victim;
        grab.TrailsBefore = GhostTrailGenerator.AreGhostTrailsAllowed;
        var local = Core.Logic?.Penitent;
        if (victim != Main.Multiplayer.PlayerName)
            Main.Multiplayer.OtherPlayerManager.SetExpositoGrabVisibility(victim, grab.Id, hidden: true);
        else if (CanGrabLocal(local))
        {
            grab.LocalVictim = local;
            grab.SpriteWasEnabled = local.SpriteRenderer != null && local.SpriteRenderer.enabled;
            grab.CastShadow = local.Status.CastShadow;
        }
        grab.NativeFinishAt = Time.time + NativeExecutionSeconds;
        grab.FinishAt = grab.NativeFinishAt + ExecutionWatchdogGrace;
        grab.SuccessRoutine = grab.Manager.StartCoroutine((IEnumerator)Success.Invoke(grab.Manager, null));
        LogSnapshot("success-start", grab);
        ModLog.Info($"[CoopDiag][Exposito] grab={grab.Id} victim={victim} local={grab.LocalVictim != null}");
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(BlindBabyGrabManager), "HidePlayer")]
    private static bool HideVictim(BlindBabyGrabManager __instance)
    {
        if (_grab?.Manager != __instance || !_grab.Executing || _grab.LocalVictim != null)
            return true;
        GhostTrailGenerator.AreGhostTrailsAllowed = _grab.TrailsBefore;
        return false;
    }

    [HarmonyPatch(typeof(BlindBabyGrabManager), "KillPlayer")]
    private static class FinishExecution
    {
        private static bool Prefix(BlindBabyGrabManager __instance, out Grab __state)
        {
            __state = _grab?.Manager == __instance && _grab.Executing ? _grab : null;
            if (__state == null)
                return FindWurm()?.Behaviour.blindBaby != __instance;

            bool runOriginal = __state.LocalVictim != null && __state.LocalVictim == Core.Logic?.Penitent;
            LogSnapshot("before-KillPlayer/native=" + runOriginal, __state);
            return runOriginal;
        }

        private static void Postfix(BlindBabyGrabManager __instance, Grab __state)
        {
            if (__state == null || _grab != __state)
                return;
            LogSnapshot("after-KillPlayer", __state);
            RestoreVictim(__state);
            if (__state.Victim == Main.Multiplayer.PlayerName && Core.Logic?.Penitent is Penitent local &&
                !local.Dead)
                Send("release", __state.Id, __state.Victim);
            if (Main.Multiplayer.SteamSessionManager.IsHost)
                Send("end", __state.Id, __state.Victim);
            BeginRecovery(__state, missed: false);
        }
    }

    private static void BeginRecovery(Grab grab, bool missed)
    {
        _grab = null;
        grab.Executing = false;
        HasGrabbed(grab.Manager) = false;
        if (grab.Boss == null || grab.Boss.Dead || grab.Manager == null || !grab.Manager.isActiveAndEnabled)
            return;

        _recovering = grab;
        grab.Manager.StopSway();
        if (missed)
            SetCry.Invoke(grab.Manager, new object[] { true });
        ReturnBaby.Invoke(grab.Manager, null);

        float now = Time.time;
        grab.ResumeSwayAt = now + Mathf.Max(0f, MovementDuration(grab.Manager) * 2f);
        grab.ResetPoseAt = missed ? now : now + MaximumPoseRecoverySeconds;
        LogSnapshot(missed ? "recovery-start/no-victim" : "recovery-start", grab);
    }

    internal static void UpdateExecution()
    {
        if (!InEncounter)
            return;

        var grab = _grab;
        if (grab != null)
        {
            if (grab.Boss == null || grab.Boss.Dead || grab.Manager == null || !grab.Manager.isActiveAndEnabled)
                ClearGrab();
            else if (grab.Executing && Time.time >= grab.FinishAt)
                FinishMissingExecution(grab, "native timer elapsed");
            else if (!grab.Resolved && Main.Multiplayer.SteamSessionManager.IsHost && Time.time >= grab.ResolveBy)
            {
                // An interrupted windup must still resolve, so it cannot block every later attack.
                grab.Manager.StopAllCoroutines();
                LogSnapshot("windup-timeout", grab);
                Send("resolve", grab.Id, null);
                PlayResult(grab, null);
            }
        }

        UpdateRecovery();
        if (_grab == null && _recovering == null && _deferredGrabBoss != null)
        {
            var boss = _deferredGrabBoss;
            _deferredGrabBoss = null;
            var baby = boss.Behaviour?.blindBaby;
            if (FindWurm() == boss && baby != null && baby.isActiveAndEnabled)
            {
                ModLog.Info("[CoopDiag][Exposito] Resuming the deferred native grab");
                baby.StartGrabAttack();
            }
        }
    }

    private static void UpdateRecovery()
    {
        var recovery = _recovering;
        if (recovery == null)
            return;
        if (recovery.Boss == null || recovery.Boss.Dead || recovery.Manager == null ||
            !recovery.Manager.isActiveAndEnabled)
        {
            _recovering = null;
            return;
        }
        if (!recovery.SwayResumed && Time.time >= recovery.ResumeSwayAt)
        {
            recovery.Manager.StartSway();
            MoveTowardsPenitent(recovery.Manager) = true;
            recovery.SwayResumed = true;
            LogSnapshot("recovery-sway-resumed", recovery);
        }

        if (recovery.SwayResumed && TryResetExecutionAnimator(recovery, Time.time >= recovery.ResetPoseAt))
        {
            _recovering = null;
            LogSnapshot("recovery-complete", recovery);
        }
    }

    private static void FinishMissingExecution(Grab grab, string reason)
    {
        if (_grab != grab || !grab.Executing || grab.Manager == null || !grab.Manager.isActiveAndEnabled ||
            grab.Boss == null || grab.Boss.Dead)
            return;
        if (grab.SuccessRoutine != null)
            grab.Manager.StopCoroutine(grab.SuccessRoutine);
        LogSnapshot("execution-fallback/" + reason, grab);
        KillPlayer.Invoke(grab.Manager, null);
    }

    private static bool TryResetExecutionAnimator(Grab grab, bool force)
    {
        if (string.IsNullOrEmpty(grab.Victim) || grab.Manager == null)
            return true;
        var animator = BabyAnimator(grab.Manager);
        if (animator == null || !animator.isActiveAndEnabled || animator.runtimeAnimatorController == null)
            return true;

        if (!force)
        {
            for (int layer = 0; layer < animator.layerCount; layer++)
            {
                var current = animator.GetCurrentAnimatorStateInfo(layer);
                if ((IsExecutionState(current) && current.normalizedTime < 1f) ||
                    (animator.IsInTransition(layer) && IsExecutionState(animator.GetNextAnimatorStateInfo(layer))))
                    return false;
            }
        }

        // Both layers can hold the last execution frame. Restart from the controller's defaults.
        // The baby manager and its return tween also use this transform.
        var root = animator.transform;
        Vector3 position = root.localPosition;
        Quaternion rotation = root.localRotation;
        Vector3 scale = root.localScale;
        animator.Rebind();
        animator.ResetTrigger("EXECUTION");
        animator.ResetTrigger("CRY");
        animator.Update(0f);
        root.localPosition = position;
        root.localRotation = rotation;
        root.localScale = scale;
        return true;
    }

    private static bool IsExecutionState(AnimatorStateInfo state) =>
        state.IsName("Base Layer.baby_execution") || state.IsName("Penitent.Execution");

    private static void RestoreVictim(Grab grab)
    {
        var victim = grab.LocalVictim;
        if (victim == null || victim != Core.Logic?.Penitent)
            return;
        GhostTrailGenerator.AreGhostTrailsAllowed = grab.TrailsBefore;
        Core.Input?.SetBlocker("PLAYER_LOGIC", false);
        if (!victim.Dead)
        {
            if (victim.SpriteRenderer != null)
                victim.SpriteRenderer.enabled = grab.SpriteWasEnabled;
            victim.Status.CastShadow = grab.CastShadow;
        }
    }

    private static WickerWurm FindWurm()
    {
        if (!InEncounter)
            return null;
        foreach (var fight in Object.FindObjectsOfType<BossFightManager>())
            if (fight.IsFightStarted && fight.Boss is WickerWurm wurm && !wurm.Dead &&
                BreakableSyncManager.IsRoomLayer(Room, fight.gameObject.scene.name))
                return wurm;
        return null;
    }

    private static void LogSnapshot(string stage, Grab grab)
    {
        try
        {
            var manager = grab?.Manager;
            var boss = grab?.Boss;
            var behaviour = boss != null ? boss.Behaviour : null;
            var summary = new StringBuilder(256);
            summary.Append("[CoopDiag][Exposito] stage=").Append(stage)
                .Append(" grab=").Append(grab != null ? grab.Id.ToString(CultureInfo.InvariantCulture) : "?")
                .Append(" player=").Append(Main.Multiplayer?.PlayerName ?? "?")
                .Append(" target=").Append(grab?.Target ?? "?")
                .Append(" resolved=").Append(grab != null && grab.Resolved)
                .Append(" executing=").Append(grab != null && grab.Executing)
                .Append(" hasGrabbedPenitent=").Append(ReadHasGrabbed(manager))
                .Append(" currentState=").Append(DescribeMember(behaviour, "currentState"))
                .Append(" swayTween=").Append(DescribeSwayTween(manager, behaviour));
            AppendAnimatorState(summary, manager);
            ModLog.Info(summary.ToString());
        }
        catch (Exception exception)
        {
            ModLog.Warn("[CoopDiag][Exposito] Snapshot failed at " + stage + ": " + exception.Message);
        }
    }

    private static string ReadHasGrabbed(BlindBabyGrabManager manager)
    {
        if (manager == null)
            return "n/a";
        try { return HasGrabbed(manager).ToString(); }
        catch { return "unavailable"; }
    }

    private static string DescribeMember(object instance, string name)
    {
        if (!TryReadMember(instance, name, out object value))
            return "missing";
        return value != null ? value.ToString() : "null";
    }

    private static string DescribeSwayTween(BlindBabyGrabManager manager, WickerWurmBehaviour behaviour)
    {
        bool onManager = TryReadMember(manager, "swayTween", out object tween);
        bool onBehaviour = TryReadMember(behaviour, "swayTween", out object behaviourTween);
        if (!onManager && !onBehaviour)
            return "missing";
        string first = onManager ? FormatTween(tween) : null;
        string second = onBehaviour ? FormatTween(behaviourTween) : null;
        return onManager && onBehaviour ? "manager=" + first + ";wurm=" + second : onManager ? first : second;
    }

    private static string FormatTween(object tween)
    {
        if (tween == null)
            return "null";
        string active = TryReadMember(tween, "active", out object activeValue) ? Convert.ToString(activeValue, CultureInfo.InvariantCulture) : "?";
        string playing = TryReadMember(tween, "isPlaying", out object playingValue) ? Convert.ToString(playingValue, CultureInfo.InvariantCulture) : "?";
        return tween.GetType().Name + "(active=" + active + ",playing=" + playing + ")";
    }

    private static bool TryReadMember(object instance, string name, out object value)
    {
        value = null;
        if (instance == null)
            return false;
        for (Type type = instance.GetType(); type != null; type = type.BaseType)
        {
            try
            {
                var field = type.GetField(name, DiagnosticMemberFlags | BindingFlags.DeclaredOnly);
                if (field != null)
                {
                    value = field.GetValue(instance);
                    return true;
                }
                var property = type.GetProperty(name, DiagnosticMemberFlags | BindingFlags.DeclaredOnly);
                if (property != null && property.GetIndexParameters().Length == 0 && property.GetGetMethod(true) != null)
                {
                    value = property.GetValue(instance, null);
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    private static void AppendAnimatorState(StringBuilder summary, BlindBabyGrabManager manager)
    {
        var animators = manager != null ? manager.GetComponentsInChildren<Animator>(true) : new Animator[0];
        summary.Append(" animators=").Append(animators.Length);
        for (int i = 0; i < animators.Length && i < 3; i++)
        {
            var animator = animators[i];
            if (animator == null)
                continue;
            summary.Append(" [").Append(animator.name).Append(" enabled=").Append(animator.enabled);
            int layers = Mathf.Min(animator.layerCount, 2);
            for (int layer = 0; layer < layers; layer++)
            {
                var state = animator.GetCurrentAnimatorStateInfo(layer);
                summary.Append(" l").Append(layer).Append("=0x")
                    .Append(state.fullPathHash.ToString("X8", CultureInfo.InvariantCulture))
                    .Append('@').Append(state.normalizedTime.ToString("0.00", CultureInfo.InvariantCulture));
                var clips = animator.GetCurrentAnimatorClipInfo(layer);
                if (clips.Length > 0 && clips[0].clip != null)
                    summary.Append(':').Append(clips[0].clip.name);
                if (animator.IsInTransition(layer))
                    summary.Append("->0x").Append(animator.GetNextAnimatorStateInfo(layer).fullPathHash.ToString("X8", CultureInfo.InvariantCulture));
            }
            summary.Append(']');
        }
    }

    private static void Send(string action, int id, string target)
    {
        string name = Convert.ToBase64String(Encoding.UTF8.GetBytes(target ?? string.Empty)).Replace('/', '_');
        Main.Multiplayer.NetworkManager.SendPlayerAudio(Protocol.ExpositoGrabPrefix + action + "/" +
            id.ToString(CultureInfo.InvariantCulture) + "/" + name);
    }

    internal static void Receive(string sender, string message)
    {
        if (!InEncounter)
            return;
        string[] parts = message.Substring(Protocol.ExpositoGrabPrefix.Length).Split('/');
        if (parts.Length != 3 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int id))
            return;
        string player;
        try { player = Encoding.UTF8.GetString(Convert.FromBase64String(parts[2].Replace('_', '/'))); }
        catch (FormatException) { return; }

        if (parts[0] == "release")
        {
            if (sender == player)
                Main.Multiplayer.OtherPlayerManager.SetExpositoGrabVisibility(player, id, hidden: false);
            return;
        }
        if (Main.Multiplayer.SteamSessionManager.IsHost)
            return;

        if (parts[0] == "end" && _grab != null && _grab.Id == id && _grab.Executing && _grab.Victim == player)
        {
            // Leave time for the local execution clip when its start packet arrived late.
            _grab.FinishAt = Mathf.Min(_grab.FinishAt, Mathf.Max(Time.time, _grab.NativeFinishAt));
        }
        else if (parts[0] == "resolve" && _grab != null && _grab.Id == id && !_grab.Resolved)
        {
            _grab.Manager.StopAllCoroutines();
            PlayResult(_grab, player);
        }
        else if (parts[0] == "start" && id > _lastId && player.Length > 0)
        {
            var boss = FindWurm();
            var manager = boss?.Behaviour.blindBaby;
            if (manager == null || !manager.isActiveAndEnabled)
                return;
            var previous = _grab ?? _recovering;
            ClearGrab();
            if (previous?.Manager == manager)
                TryResetExecutionAnimator(previous, force: true);
            _recovering = null;
            _lastId = id;
            _grab = new Grab { Manager = manager, Boss = boss, Id = id, Target = player };
            FollowTarget(manager);
            _startingFromHost = true;
            try { manager.StartGrabAttack(); }
            finally { _startingFromHost = false; }
        }
    }

    internal static void ClearRoom()
    {
        _lastId = 0;
        _deferredGrabBoss = null;
        _recovering = null;
        if (_babyMotion != null)
            _babyMotion.Stop();
        _babyMotion = null;
        _babyPoseReceivedAt = float.NegativeInfinity;
        ClearGrab();
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(WickerWurmBehaviour), "ClearAll")]
    private static void OnWurmCleared(WickerWurmBehaviour __instance)
    {
        if (_grab?.Manager == __instance.blindBaby)
            ClearGrab();
        if (_recovering?.Manager == __instance.blindBaby)
            _recovering = null;
        if (_deferredGrabBoss == __instance.WickerWurm)
            _deferredGrabBoss = null;
    }

    private static void ClearGrab()
    {
        var grab = _grab;
        _grab = null;
        if (grab == null)
            return;
        if (grab.Manager != null)
        {
            grab.Manager.StopAllCoroutines();
            HasGrabbed(grab.Manager) = false;
        }
        if (grab.Victim != null && grab.Victim != Main.Multiplayer.PlayerName)
            Main.Multiplayer.OtherPlayerManager.SetExpositoGrabVisibility(grab.Victim, grab.Id, hidden: false);
        RestoreVictim(grab);
    }
}
