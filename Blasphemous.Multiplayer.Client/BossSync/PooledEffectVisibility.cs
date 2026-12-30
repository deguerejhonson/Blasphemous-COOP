using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

internal struct PooledEffectVisibility
{
    private Renderer[] _renderers;
    private bool[] _visible;

    internal bool IsCaptured => _renderers != null;

    internal void Capture(GameObject effect)
    {
        _renderers = effect.GetComponentsInChildren<Renderer>(true);
        _visible = new bool[_renderers.Length];
        for (int i = 0; i < _renderers.Length; i++)
            _visible[i] = _renderers[i].enabled;
    }

    internal void Hide()
    {
        if (_renderers == null)
            return;
        foreach (var renderer in _renderers)
            if (renderer != null && renderer.enabled)
                renderer.enabled = false;
    }

    internal void Restore()
    {
        if (_renderers == null)
            return;
        for (int i = 0; i < _renderers.Length; i++)
            if (_renderers[i] != null)
                _renderers[i].enabled = _visible[i];
        _renderers = null;
        _visible = null;
    }
}
