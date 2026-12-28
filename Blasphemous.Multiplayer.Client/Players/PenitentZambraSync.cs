using System.Globalization;
using Blasphemous.Multiplayer.Client.Players;
using Framework.Managers;
using Gameplay.GameControllers.Penitent.Prayers;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

internal sealed class PenitentZambraSync : MonoBehaviour
{
    private const string Route = "zambra/";
    internal const string Prefix = PenitentSkillVisualSync.Prefix + Route;
    private const float RefreshInterval = 0.2f;
    private const float Timeout = 0.65f;

    private static GameObject _nativeEffect;
    private static Animator _nativeAnimator;
    private static float _nextRefresh;
    private static bool _sent;
    private static bool _lastCrouched;

    private Transform _anchor;
    private Animator _animator;
    private Vector3 _standingOffset;
    private int _stateHash;
    private float _expires;

    internal static void Track(GameObject effect)
    {
        if (effect == null)
            return;

        _nativeEffect = effect;
        _nativeAnimator = effect.GetComponent<Animator>();
        _nextRefresh = 0f;
    }

    internal static void Retire(GameObject effect)
    {
        if (ReferenceEquals(_nativeEffect, null) || !ReferenceEquals(effect, _nativeEffect))
            return;

        _nativeEffect = null;
        _nativeAnimator = null;
        if (_sent)
            PenitentSkillVisualSync.Send(Route + "off");
        _sent = false;
    }

    internal static void ClearRoom()
    {
        _sent = false;
        _nextRefresh = 0f;
    }

    internal static void UpdateLocal()
    {
        if (_nativeEffect == null || !_nativeEffect.activeInHierarchy)
        {
            Retire(_nativeEffect);
            return;
        }
        var penitent = Core.Logic?.Penitent;
        if (_nativeAnimator == null || penitent == null)
            return;

        bool crouched = penitent.IsCrouched;
        if (_sent && crouched == _lastCrouched && Time.unscaledTime < _nextRefresh)
            return;

        var state = _nativeAnimator.GetCurrentAnimatorStateInfo(0);
        if (state.fullPathHash == 0)
            return;

        float phase = state.loop ? Mathf.Repeat(state.normalizedTime, 1f) : Mathf.Clamp01(state.normalizedTime);
        PenitentSkillVisualSync.Send(Route + string.Format(CultureInfo.InvariantCulture,
            "on/{0}/{1}/{2:0.####}", crouched ? 1 : 0, state.fullPathHash, phase));
        _sent = true;
        _lastCrouched = crouched;
        _nextRefresh = Time.unscaledTime + RefreshInterval;
    }

    internal static void Receive(OtherPlayerScript player, string message)
    {
        string payload = message.Substring(Prefix.Length);
        var replica = player.GetComponent<PenitentZambraSync>();
        if (payload == "off")
        {
            if (replica != null)
                replica.RemoveVisual();
            return;
        }

        string[] fields = payload.Split('/');
        if (fields.Length != 4 || fields[0] != "on" || (fields[1] != "0" && fields[1] != "1") ||
            !int.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int stateHash) ||
            stateHash == 0 || !InteractableSoundSync.TryNumber(fields[3], out float phase) ||
            phase < 0f || phase > 1f || player.VisualRoot == null)
            return;

        if (replica == null)
            replica = player.gameObject.AddComponent<PenitentZambraSync>();
        replica.Apply(player.VisualRoot, fields[1] == "1", stateHash, phase);
    }

    private void Apply(Transform parent, bool crouched, int stateHash, float phase)
    {
        if (_anchor == null && !CreateVisual(parent))
            return;

        _anchor.localPosition = crouched ? Vector3.zero : _standingOffset;
        _expires = Time.unscaledTime + Timeout;
        if (_stateHash == stateHash || !_animator.HasState(0, stateHash))
            return;

        _animator.Play(stateHash, 0, phase);
        _animator.Update(0f);
        _stateHash = stateHash;
    }

    private bool CreateVisual(Transform parent)
    {
        // Use the prefab's controller so sprite references resolve even if the observer never cast Zambra.
        var prayer = Core.Logic?.Penitent?.GetComponentInChildren<ZambraTearsHarvestPrayer>(true);
        var prefab = prayer != null ? prayer.ZambraEffectPrefab : null;
        if (prefab == null)
            return false;

        var effect = prefab.GetComponent<TearHarvestEffect>();
        var nativeRenderer = prefab.GetComponent<SpriteRenderer>();
        var nativeAnimator = prefab.GetComponent<Animator>();
        if (effect == null || nativeRenderer == null || nativeAnimator == null ||
            nativeAnimator.runtimeAnimatorController == null)
            return false;

        _standingOffset = (Vector3)effect.Offset;
        _anchor = new GameObject("Remote Zambra anchor").transform;
        _anchor.SetParent(parent, false);
        var visual = new GameObject("Remote Zambra");
        visual.layer = nativeRenderer.gameObject.layer;
        visual.transform.SetParent(_anchor, false);
        visual.transform.localRotation = prefab.transform.localRotation;
        visual.transform.localScale = prefab.transform.localScale;

        // The native TearHarvestEffect script moves the original to the local Penitent.
        var renderer = visual.AddComponent<SpriteRenderer>();
        renderer.sprite = nativeRenderer.sprite;
        renderer.sharedMaterials = nativeRenderer.sharedMaterials;
        renderer.color = nativeRenderer.color;
        renderer.sortingLayerID = nativeRenderer.sortingLayerID;
        renderer.sortingOrder = nativeRenderer.sortingOrder;
        renderer.maskInteraction = nativeRenderer.maskInteraction;
        renderer.flipX = nativeRenderer.flipX;
        renderer.flipY = nativeRenderer.flipY;

        _animator = visual.AddComponent<Animator>();
        _animator.runtimeAnimatorController = nativeAnimator.runtimeAnimatorController;
        _animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        _animator.updateMode = nativeAnimator.updateMode;
        _animator.speed = nativeAnimator.speed;
        _animator.Rebind();
        return true;
    }

    private void LateUpdate()
    {
        if (_anchor != null && Time.unscaledTime >= _expires)
            RemoveVisual();
    }

    private void OnDisable() => RemoveVisual();

    private void RemoveVisual()
    {
        if (_anchor != null)
        {
            _anchor.gameObject.SetActive(false);
            Destroy(_anchor.gameObject);
        }
        _anchor = null;
        _animator = null;
        _stateHash = 0;
    }
}
