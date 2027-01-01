using System;
using System.Collections.Generic;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

// Evaluate the game's sprite curves on an isolated target. A live enemy Animator
// can execute StateMachineBehaviours even with fireEvents disabled.
internal sealed class EnemySpritePlayback
{
    private static readonly List<AnimatorClipInfo> Active = new(2);
    private static readonly Dictionary<int, AnimationClip> Clips = new();
    private static readonly HashSet<int> Failed = new();
    private static SpriteRenderer _target;
    // Repeated effects can sample the same clip at exactly the same point.
    // Never round phases or share samples across different animation clips.
    private struct Pose
    {
        internal float Phase;
        internal Sprite Sprite;
    }
    private static readonly Dictionary<AnimationClip, Pose> Samples = new();
    private static int _sampleFrame = -1;
    private static float _scanAfter;
    private static readonly EnemySpritePlayback BossSampler = new();
    private AnimationClip _clip;
    private RuntimeAnimatorController _localController;
    private Dictionary<int, AnimationClip> _localClips;
    private float _phase, _rate, _stamp;
    private int _key;

    internal static int Capture(Animator animator, AnimatorStateInfo state, out float rate)
    {
        rate = 0f;
        if (animator.IsInTransition(0) || animator.layerCount != 1)
            return 0;
        Active.Clear();
        animator.GetCurrentAnimatorClipInfo(0, Active);
        if (Active.Count != 1 || Active[0].weight < 0.999f)
            return 0;
        var clip = Active[0].clip;
        if (clip == null || clip.length <= 0f)
            return 0;
        rate = animator.speed * state.speed * state.speedMultiplier * Time.timeScale / clip.length;
        if (!(rate >= 0f && rate <= 100f))
        {
            rate = 0f;
            return 0;
        }
        return Animator.StringToHash(clip.name);
    }

    internal static void Reset()
    {
        if (_target != null) UnityEngine.Object.Destroy(_target.gameObject);
        _target = null;
        BossSampler.Stop();
        Samples.Clear();
        Clips.Clear();
        Failed.Clear();
        Active.Clear();
        _scanAfter = 0f;
    }

    private static AnimationClip Resolve(int key)
    {
        if (Clips.TryGetValue(key, out var found)) return found;
        if (Time.unscaledTime < _scanAfter) return null;
        _scanAfter = Time.unscaledTime + 2f;
        Clips.Clear();
        foreach (var clip in Resources.FindObjectsOfTypeAll<AnimationClip>())
        {
            if (clip == null) continue;
            int hash = Animator.StringToHash(clip.name);
            // Ambiguous clip names must use the received sprite.
            Clips[hash] = Clips.ContainsKey(hash) ? null : clip;
        }
        Clips.TryGetValue(key, out found);
        return found;
    }

    // A live boss must keep its own Animator events. Only sample the exact clip
    // already bound to the same local state, using the isolated sprite target.
    internal static bool TryBossSprite(Animator animator, SpriteRenderer renderer, int hash,
        float phase, out Sprite sprite)
    {
        sprite = null;
        if (animator == null || renderer == null || !renderer.enabled || renderer.sprite == null ||
            animator.gameObject != renderer.gameObject || !animator.isActiveAndEnabled ||
            animator.runtimeAnimatorController == null || animator.layerCount != 1 ||
            animator.IsInTransition(0) || !(phase >= 0f && phase < 1000000f)) return false;
        var state = animator.GetCurrentAnimatorStateInfo(0);
        if (state.fullPathHash != hash) return false;
        Active.Clear();
        animator.GetCurrentAnimatorClipInfo(0, Active);
        if (Active.Count != 1 || Active[0].weight < 0.999f) return false;
        var clip = Active[0].clip;
        if (clip == null || clip.length <= 0f) return false;
        int key = Animator.StringToHash(clip.name);
        if (Failed.Contains(key)) return false;
        BossSampler._clip = clip;
        BossSampler._key = key;
        // Reject procedural sprites, child bindings and non-sprite clips.
        if (BossSampler.Sample(state.normalizedTime) != renderer.sprite) return false;
        sprite = phase == state.normalizedTime ? renderer.sprite : BossSampler.Sample(phase);
        return sprite != null;
    }

    // On a cache miss, use only unambiguous clips bound to this exact prefab.
    // Sampling runs on the isolated renderer, so no attack/death callbacks fire.
    internal Sprite SampleLocal(Animator animator, int key, float phase)
    {
        if (animator == null || animator.runtimeAnimatorController == null || key == 0 ||
            !(phase >= 0f && phase < 1000000f) || Failed.Contains(key))
            return null;
        if (_localController != animator.runtimeAnimatorController)
        {
            _localController = animator.runtimeAnimatorController;
            _localClips = new Dictionary<int, AnimationClip>();
            foreach (var clip in _localController.animationClips)
            {
                if (clip == null)
                    continue;
                int hash = Animator.StringToHash(clip.name);
                _localClips[hash] = _localClips.TryGetValue(hash, out var previous) && previous != clip ? null : clip;
            }
        }
        if (!_localClips.TryGetValue(key, out var match) || match == null)
            return null;
        _clip = match;
        _key = key;
        var sprite = Sample(phase);
        _clip = null;
        return sprite;
    }

    internal void Stop() => _clip = null;

    internal bool Anchor(Sprite reference, int key, float phase, float rate, float stamp)
    {
        _clip = null;
        if (key == 0 || reference == null || Failed.Contains(key) ||
            !(rate > 0f && rate <= 100f) || !(phase >= 0f && phase < 1000000f))
            return false;
        _key = key;
        _clip = Resolve(key);
        if (_clip == null) return false;
        _phase = phase;
        _rate = rate;
        _stamp = stamp;
        if (Sample(phase) == reference) return true;
        _clip = null;
        return false;
    }

    internal void Render(SpriteRenderer renderer, float time)
    {
        if (_clip == null || renderer == null || !renderer.enabled || time <= _stamp) return;
        // Do not invent another attack if its transition packet is late.
        float elapsed = Mathf.Min(time - _stamp, 0.065f);
        var sprite = Sample(_phase + elapsed * _rate);
        if (sprite != null && renderer.sprite != sprite) renderer.sprite = sprite;
    }

    private Sprite Sample(float phase)
    {
        try
        {
            if (_sampleFrame != Time.frameCount)
            {
                Samples.Clear();
                _sampleFrame = Time.frameCount;
            }
            float normalized = _clip.isLooping ? Mathf.Repeat(phase, 1f) : Mathf.Clamp01(phase);
            if (Samples.TryGetValue(_clip, out var pose) && pose.Phase == normalized && pose.Sprite != null)
                return pose.Sprite;

            if (_target == null)
            {
                var holder = new GameObject("Co-op sprite sampler") { hideFlags = HideFlags.HideAndDontSave };
                _target = holder.AddComponent<SpriteRenderer>();
            }
            _target.enabled = false;
            _target.sprite = null;
            _clip.SampleAnimation(_target.gameObject, normalized * _clip.length);
            _target.enabled = false;
            var result = _target.sprite;
            if (result != null)
                Samples[_clip] = new Pose { Phase = normalized, Sprite = result };
            return result;
        }
        catch (Exception error)
        {
            if (Failed.Add(_key))
                Blasphemous.ModdingAPI.ModLog.Warn($"[CoopEnemy] Clip {_key} using sprite frames: {error.Message}");
            _clip = null;
            return null;
        }
    }
}
