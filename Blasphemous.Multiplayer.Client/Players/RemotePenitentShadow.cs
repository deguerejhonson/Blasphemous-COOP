
using System;
using System.Globalization;
using Framework.Managers;
using Gameplay.GameControllers.Effects.Entity.BlobShadow;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players;

[HarmonyPatch(typeof(BlobShadow), "LateUpdate")]
internal sealed class RemotePenitentShadow : MonoBehaviour
{
    internal const string Prefix = "coop/player-shadow/";
    private const float SampleInterval = 0.05f;
    private const float SampleTimeout = 0.4f;

    private static readonly AccessTools.FieldRef<BlobShadow, SpriteRenderer> NativeRenderer =
        AccessTools.FieldRefAccess<BlobShadow, SpriteRenderer>("blobSpriteRenderer");
    private static float _nextSample;
    private static bool _wasVisible;

    private OtherPlayerScript _player;
    private SpriteRenderer _renderer;
    private Vector3 _target;
    private float _lastSample;
    private float _nextTemplateLookup;
    private bool _visible;

    private static void Postfix(BlobShadow __instance, SpriteRenderer ___blobSpriteRenderer)
    {
        var multiplayer = Main.Multiplayer;
        var player = Core.Logic?.Penitent;
        if (multiplayer?.NetworkManager?.IsConnected != true || !multiplayer.CurrentlyInLevel ||
            player == null || __instance != player.Shadow ||
            Core.LevelManager?.InsideChangeLevel != false || Time.unscaledTime < _nextSample)
            return;

        _nextSample = Time.unscaledTime + SampleInterval;
        var renderer = ___blobSpriteRenderer;
        if (player.Dead || !player.Status.CastShadow || renderer == null ||
            !renderer.enabled || !renderer.gameObject.activeInHierarchy || renderer.sprite == null || renderer.color.a <= 0f)
        {
            if (_wasVisible)
                multiplayer.NetworkManager.SendPlayerAudio(Prefix + "off");
            _wasVisible = false;
            return;
        }

        _wasVisible = true;
        Transform pose = renderer.transform;
        Vector3 position = pose.position, scale = pose.lossyScale;
        Color32 tint = renderer.color;
        uint rgba = (uint)tint.r << 24 | (uint)tint.g << 16 | (uint)tint.b << 8 | tint.a;
        multiplayer.NetworkManager.SendPlayerAudio(Prefix + string.Format(CultureInfo.InvariantCulture,
            "{0:R}/{1:R}/{2:R}/{3:R}/{4:R}/{5:R}/{6}/{7}/{8:X8}",
            position.x, position.y, position.z, pose.eulerAngles.z, scale.x, scale.y,
            renderer.sortingLayerID, renderer.sortingOrder, rgba));
    }

    internal static void Receive(OtherPlayerScript player, string message)
    {
        var shadow = player.GetComponent<RemotePenitentShadow>();
        if (message == Prefix + "off")
        {
            if (shadow != null)
                shadow._visible = false;
            return;
        }

        string[] v = message.Substring(Prefix.Length).Split('/');
        if (v.Length != 9 ||
            !InteractableSoundSync.TryNumber(v[0], out float x) ||
            !InteractableSoundSync.TryNumber(v[1], out float y) ||
            !InteractableSoundSync.TryNumber(v[2], out float z) ||
            !InteractableSoundSync.TryNumber(v[3], out float angle) ||
            !InteractableSoundSync.TryNumber(v[4], out float sx) ||
            !InteractableSoundSync.TryNumber(v[5], out float sy) ||
            !int.TryParse(v[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out int layer) ||
            !int.TryParse(v[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out int order) ||
            !uint.TryParse(v[8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgba))
            return;

        if (shadow == null)
        {
            shadow = player.gameObject.AddComponent<RemotePenitentShadow>();
            shadow._player = player;
        }
        if (!shadow.EnsureRenderer())
            return;

        shadow._target = new Vector3(x, y, z);
        if (!shadow._visible || Time.unscaledTime - shadow._lastSample > SampleTimeout)
            shadow._renderer.transform.position = shadow._target;
        shadow._lastSample = Time.unscaledTime;
        shadow._visible = true;

        var renderer = shadow._renderer;
        renderer.transform.rotation = Quaternion.Euler(0f, 0f, angle);
        renderer.transform.localScale = new Vector3(sx, sy, 1f);
        renderer.color = new Color32((byte)(rgba >> 24), (byte)(rgba >> 16), (byte)(rgba >> 8), (byte)rgba);
        renderer.sortingLayerID = layer;
        renderer.sortingOrder = order;
    }

    private bool EnsureRenderer()
    {
        if (_renderer != null)
            return true;

        var source = Core.Logic?.Penitent?.Shadow;
        var template = source != null ? NativeRenderer(source) : null;
        if (template == null || template.sprite == null)
        {
            if (Time.unscaledTime < _nextTemplateLookup)
                return false;
            _nextTemplateLookup = Time.unscaledTime + 0.5f;
            foreach (var native in Resources.FindObjectsOfTypeAll<BlobShadow>())
            {
                var candidate = NativeRenderer(native);
                if (candidate != null && candidate.sprite != null)
                {
                    template = candidate;
                    break;
                }
            }
            if (template == null || template.sprite == null)
                return false;
        }

        var child = new GameObject("Remote Penitent Shadow");
        child.transform.SetParent(transform, false);
        _renderer = child.AddComponent<SpriteRenderer>();
        _renderer.sprite = template.sprite;
        _renderer.sharedMaterial = template.sharedMaterial;
        _renderer.enabled = false;
        return true;
    }

    private void LateUpdate()
    {
        if (_renderer == null)
            return;

        _renderer.enabled = _visible && Time.unscaledTime - _lastSample <= SampleTimeout &&
            _player.ShowsWorldShadow;
        if (_renderer.enabled)
            _renderer.transform.position = _target;
    }
}

