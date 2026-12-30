using System;
using System.Collections.Generic;
using Blasphemous.ModdingAPI;
using FMOD.Studio;
using Framework.Managers;
using Gameplay.GameControllers.Enemies.CowardTrapper.Audio;
using Gameplay.GameControllers.Enemies.FlyingPortrait.Audio;
using Gameplay.GameControllers.Enemies.HomingTurret.Audio;
using Gameplay.GameControllers.Enemies.Menina;
using Gameplay.GameControllers.Enemies.ReekLeader.Audio;
using Gameplay.GameControllers.Enemies.Roller.Audio;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Entities.Audio;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

internal static class EnemyIdleAudioSync
{
    private static readonly AccessTools.FieldRef<CowardTrapperAudio, EventInstance> CowardIdle =
        AccessTools.FieldRefAccess<CowardTrapperAudio, EventInstance>("_idleEventInstance");
    private static readonly AccessTools.FieldRef<FlyingPortraitAudio, EventInstance> PortraitFloating =
        AccessTools.FieldRefAccess<FlyingPortraitAudio, EventInstance>("_floatingEventInstance");
    private static readonly AccessTools.FieldRef<HomingTurretAudio, EventInstance> TurretIdle =
        AccessTools.FieldRefAccess<HomingTurretAudio, EventInstance>("_idleEventInstance");
    private static readonly AccessTools.FieldRef<ReekLeaderAudio, EventInstance> ReekIdle =
        AccessTools.FieldRefAccess<ReekLeaderAudio, EventInstance>("_idleEventInstance");

    private static readonly HashSet<EntityAudio> PlayedIdleOneShots = new();
    private static readonly Dictionary<ReekLeaderAudio, IntPtr> RecoveredReekLoops = new();
    private static readonly List<ReekLeaderAudio> RetiredReekLoops = new();
    private static readonly Dictionary<AnimationClip, float> StopTimes = new();

    private static readonly Dictionary<EntityAudio, IdleCueSample> IdleCueSamples = new();
    private static readonly Dictionary<KeyValuePair<AnimationClip, string>, bool> IdleCues = new();
    private static readonly List<EntityAudio> RetiredCueSamples = new();

    private struct IdleCueSample
    {
        internal AnimationClip Clip;
        internal int StateHash;
        internal float NormalizedTime;
        internal float NextCue;
    }

    internal static void Recover(Enemy enemy, Component component)
    {
        if (component is not EntityAudio audio)
            return;

        string cue = audio switch
        {
            RollerAudio or AxeRollerAudio => nameof(RollerAudio.PlayBreath),
            MeninaAudio => nameof(MeninaAudio.PlayIdle),
            _ => null
        };
        if (cue == null && audio is not (CowardTrapperAudio or FlyingPortraitAudio or HomingTurretAudio or ReekLeaderAudio))
            return;

        var animator = enemy.Animator;
        if (Core.Audio == null || !audio.isActiveAndEnabled || enemy.Dead || !EnemySync.CanRecoverIdleAudio(enemy) ||
            !EnemyNativeEffects.IsAudioFor(audio, enemy) || animator == null ||
            !animator.isActiveAndEnabled || animator.runtimeAnimatorController == null || animator.layerCount == 0)
        {
            LeaveIdle(audio);
            return;
        }

        var state = animator.GetCurrentAnimatorStateInfo(0);
        if (cue != null)
        {
            RecoverIdleCue(audio, animator, state, cue);
            return;
        }

        string idleState = audio is FlyingPortraitAudio ? "Base Layer.Hoover" : "Base Layer.Idle";
        if (!state.IsName(idleState) || (audio is ReekLeaderAudio && HasReachedIdleStop(animator, state)))
        {
            LeaveIdle(audio);
            return;
        }
        if (animator.IsInTransition(0) || audio.AudioManager == null || audio.Mute)
            return;

        ref EventInstance instance = ref GetIdleInstance(audio);
        if (EnemyLoopAudioSync.IsPlaying(instance))
        {
            RememberOneShot(audio, instance);
            return;
        }
        if (PlayedIdleOneShots.Contains(audio))
            return;

        // Discovery retries until the native event is actually playing.
        switch (audio)
        {
            case CowardTrapperAudio coward:
                coward.PlayIdle();
                break;
            case FlyingPortraitAudio portrait:
                // PlayFloating expects an empty field, including after FMOD has stopped playback.
                if (instance.isValid())
                {
                    instance.release();
                    instance.clearHandle();
                }
                portrait.PlayFloating();
                break;
            case HomingTurretAudio turret:
                turret.PlayIdle();
                break;
            case ReekLeaderAudio reek:
                if (instance.isValid())
                    reek.StopIdle();
                reek.PlayIdle();
                if (instance.isValid())
                    RecoveredReekLoops[reek] = instance.handle;
                break;
        }
        if (!EnemyLoopAudioSync.IsPlaying(instance))
            return;

        RememberOneShot(audio, instance);
#if COOP_DEBUG_TOOLS
        ModLog.Info($"[CoopDiag][Enemy idle audio] Recovered native cue for {enemy.name} in {idleState}");
#endif
    }

    private static ref EventInstance GetIdleInstance(EntityAudio audio)
    {
        switch (audio)
        {
            case CowardTrapperAudio coward: return ref CowardIdle(coward);
            case FlyingPortraitAudio portrait: return ref PortraitFloating(portrait);
            case HomingTurretAudio turret: return ref TurretIdle(turret);
            case ReekLeaderAudio reek: return ref ReekIdle(reek);
            default: throw new ArgumentOutOfRangeException(nameof(audio));
        }
    }

    private static void RememberOneShot(EntityAudio audio, EventInstance instance)
    {
        if (!PlayedIdleOneShots.Contains(audio) && instance.getDescription(out var description) == FMOD.RESULT.OK &&
            description.isOneshot(out bool oneShot) == FMOD.RESULT.OK && oneShot)
            PlayedIdleOneShots.Add(audio);
    }

    private static void RecoverIdleCue(EntityAudio audio, Animator animator, AnimatorStateInfo state, string cue)
    {
        AnimationClip clip = null;
        if (state.loop && !animator.IsInTransition(0) && audio.AudioManager != null && !audio.Mute)
        {
            float weight = 0f;
            foreach (var info in animator.GetCurrentAnimatorClipInfo(0))
            {
                if (info.clip == null || info.weight <= weight)
                    continue;
                clip = info.clip;
                weight = info.weight;
            }
        }
        float speed = Mathf.Abs(state.speed * state.speedMultiplier * animator.speed);
        if (clip == null || clip.length <= 0f || speed <= 0f ||
            (!state.IsName("Idle") && !state.IsName("Base Layer.Idle") &&
             clip.name.IndexOf("idle", StringComparison.OrdinalIgnoreCase) < 0) || !HasIdleCue(clip, cue))
        {
            IdleCueSamples.Remove(audio);
            return;
        }

        float now = Time.time;
        float period = clip.length / speed;
        if (!IdleCueSamples.TryGetValue(audio, out var sample) || sample.Clip != clip ||
            sample.StateHash != state.fullPathHash || (animator.fireEvents && sample.NormalizedTime != state.normalizedTime))
        {
            IdleCueSamples[audio] = new IdleCueSample
            {
                Clip = clip,
                StateHash = state.fullPathHash,
                NormalizedTime = state.normalizedTime,
                NextCue = now + period
            };
            return;
        }
        if (now < sample.NextCue)
            return;

        // Recover only the native sound when the idle animation cannot deliver its event.
        sample.NextCue = now + period;
        IdleCueSamples[audio] = sample;
        switch (audio)
        {
            case RollerAudio roller: roller.PlayBreath(); break;
            case AxeRollerAudio axeRoller: axeRoller.PlayBreath(); break;
            case MeninaAudio menina: menina.PlayIdle(); break;
        }
    }

    private static bool HasIdleCue(AnimationClip clip, string cue)
    {
        var key = new KeyValuePair<AnimationClip, string>(clip, cue);
        if (!IdleCues.TryGetValue(key, out bool hasCue))
        {
            hasCue = Array.Exists(clip.events, animationEvent => animationEvent.functionName == cue);
            IdleCues[key] = hasCue;
        }
        return hasCue;
    }

    private static bool HasReachedIdleStop(Animator animator, AnimatorStateInfo state)
    {
        float phase = state.loop ? Mathf.Repeat(state.normalizedTime, 1f) : state.normalizedTime;
        foreach (var info in animator.GetCurrentAnimatorClipInfo(0))
        {
            var clip = info.clip;
            if (clip == null)
                continue;
            if (!StopTimes.TryGetValue(clip, out float stop))
            {
                stop = float.PositiveInfinity;
                foreach (var cue in clip.events)
                    if (cue.functionName == "StopIdle")
                        stop = Mathf.Min(stop, cue.time);
                StopTimes[clip] = stop;
            }
            if (phase * clip.length >= stop)
                return true;
        }
        return false;
    }

    private static void LeaveIdle(EntityAudio audio)
    {
        PlayedIdleOneShots.Remove(audio);
        IdleCueSamples.Remove(audio);
        if (audio is ReekLeaderAudio reek && RecoveredReekLoops.TryGetValue(reek, out var handle))
        {
            RecoveredReekLoops.Remove(reek);
            if (reek != null && ReekIdle(reek).handle == handle)
                reek.StopIdle();
        }
    }

    internal static void Prune()
    {
        PlayedIdleOneShots.RemoveWhere(audio => audio == null || !audio.isActiveAndEnabled);
        foreach (var audio in IdleCueSamples.Keys)
            if (audio == null || !audio.isActiveAndEnabled)
                RetiredCueSamples.Add(audio);
        foreach (var audio in RetiredCueSamples)
            IdleCueSamples.Remove(audio);
        RetiredCueSamples.Clear();
        foreach (var audio in RecoveredReekLoops.Keys)
            if (audio == null || !audio.isActiveAndEnabled)
                RetiredReekLoops.Add(audio);
        foreach (var audio in RetiredReekLoops)
            LeaveIdle(audio);
        RetiredReekLoops.Clear();
    }

    internal static void ClearRoom()
    {
        PlayedIdleOneShots.Clear();
        RecoveredReekLoops.Clear();
        StopTimes.Clear();
        IdleCueSamples.Clear();
        IdleCues.Clear();
    }
}
