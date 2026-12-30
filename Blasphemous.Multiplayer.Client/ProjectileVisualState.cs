using System;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

internal sealed class ProjectileVisualState
{
    private const int HeaderSize = 2;
    private const int MaxComponents = 96;
    private readonly Transform _root;
    private readonly Renderer[] _renderers;
    private readonly ParticleSystem[] _emitters;
    private readonly byte[] _scratch;
    private string _encoded;

    internal ProjectileVisualState(Transform root)
    {
        _root = root;
        _renderers = root.GetComponentsInChildren<Renderer>(true);
        _emitters = root.GetComponentsInChildren<ParticleSystem>(true);
        if (_renderers.Length + _emitters.Length <= MaxComponents)
        {
            _scratch = new byte[HeaderSize + _renderers.Length + _emitters.Length];
            _scratch[0] = (byte)_renderers.Length;
            _scratch[1] = (byte)_emitters.Length;
        }
    }

    internal string Capture()
    {
        if (_scratch == null)
            return null;

        bool changed = _encoded == null;
        int index = HeaderSize;
        foreach (var renderer in _renderers)
            changed |= SetFlag(index++, renderer != null && renderer.enabled && renderer.gameObject.activeInHierarchy ? 1 : 0);
        foreach (var emitter in _emitters)
        {
            int mode = 0;
            if (emitter != null && emitter.gameObject.activeInHierarchy)
            {
                if (emitter.isPaused)
                    mode = 3;
                else if (emitter.isEmitting)
                    mode = 2;
                else if (emitter.IsAlive(false))
                    mode = 1;
            }
            changed |= SetFlag(index++, mode);
        }

        if (changed)
            _encoded = Convert.ToBase64String(_scratch).Replace('/', '_');
        return _encoded;
    }

    private bool SetFlag(int index, int value)
    {
        if (_scratch[index] == value)
            return false;
        _scratch[index] = (byte)value;
        return true;
    }

    internal void Apply(byte[] state)
    {
        if (_scratch == null || state.Length != _scratch.Length ||
            state[0] != _renderers.Length || state[1] != _emitters.Length)
            return;

        int index = HeaderSize;
        foreach (var renderer in _renderers)
        {
            bool enabled = state[index++] == 1;
            if (renderer == null)
                continue;
            if (enabled)
                ActivateBranch(renderer.transform);
            if (renderer.enabled != enabled)
                renderer.enabled = enabled;
        }

        foreach (var emitter in _emitters)
        {
            byte mode = state[index++];
            if (emitter == null)
                continue;
            if (mode != 0)
                ActivateBranch(emitter.transform);
            switch (mode)
            {
                case 0 when emitter.isPlaying || emitter.isPaused || emitter.IsAlive(false):
                    emitter.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                    break;
                case 1 when emitter.isPlaying || emitter.isPaused:
                    emitter.Stop(false, ParticleSystemStopBehavior.StopEmitting);
                    break;
                case 2 when !emitter.isEmitting:
                    emitter.Play(false);
                    break;
                case 3 when !emitter.isPaused:
                    emitter.Pause(false);
                    break;
            }
        }
    }

    private void ActivateBranch(Transform node)
    {
        for (; node != null && node != _root; node = node.parent)
            if (!node.gameObject.activeSelf)
                node.gameObject.SetActive(true);
    }
}
