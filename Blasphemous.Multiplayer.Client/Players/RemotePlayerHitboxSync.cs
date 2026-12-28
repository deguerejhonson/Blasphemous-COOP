using System.Globalization;
using Blasphemous.ModdingAPI;
using Framework.Managers;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players;

internal static class RemotePlayerHitboxSync
{
    internal const string Prefix = "coop/player-hitbox/";
    private const float RefreshInterval = 0.5f;
    private const float ChangeTolerance = 0.001f;
    private static bool _hasSent;
    private static bool _lastEnabled;
    private static Vector2 _lastCenter;
    private static Vector2 _lastSize;
    private static float _nextRefresh;

    internal static void ResetLocalState()
    {
        _hasSent = false;
        _nextRefresh = 0f;
    }

    internal static void SendLocal(bool force = false)
    {
        var network = Main.Multiplayer?.NetworkManager;
        var penitent = Core.Logic?.Penitent;
        var collider = penitent?.DamageArea?.DamageAreaCollider as BoxCollider2D;
        if (network?.IsConnected != true || penitent == null || collider == null)
            return;

        Bounds bounds = collider.bounds;
        Vector2 center;
        Vector2 size;
        if (bounds.size.x > 0.01f && bounds.size.y > 0.01f)
        {
            center = (Vector2)(bounds.center - penitent.transform.position);
            size = bounds.size;
        }
        else
        {
            Vector3 scale = collider.transform.lossyScale;
            center = (Vector2)(collider.transform.TransformPoint(collider.offset) - penitent.transform.position);
            size = new Vector2(collider.size.x * Mathf.Abs(scale.x), collider.size.y * Mathf.Abs(scale.y));
        }
        bool enabled = collider.enabled && collider.gameObject.activeInHierarchy;
        float now = Time.unscaledTime;
        bool changed = !_hasSent || enabled != _lastEnabled ||
            (center - _lastCenter).sqrMagnitude > ChangeTolerance * ChangeTolerance ||
            (size - _lastSize).sqrMagnitude > ChangeTolerance * ChangeTolerance;
        if (!force && !changed && now < _nextRefresh)
            return;

        _hasSent = true;
        _lastEnabled = enabled;
        _lastCenter = center;
        _lastSize = size;
        _nextRefresh = now + RefreshInterval;
        string message = Prefix + (enabled ? "1" : "0") + "/" +
            center.x.ToString("R", CultureInfo.InvariantCulture) + "/" +
            center.y.ToString("R", CultureInfo.InvariantCulture) + "/" +
            size.x.ToString("R", CultureInfo.InvariantCulture) + "/" +
            size.y.ToString("R", CultureInfo.InvariantCulture);
        network.SendPlayerAudio(message);
    }

    internal static void Receive(OtherPlayerScript player, string message)
    {
        if (player == null || string.IsNullOrEmpty(message) ||
            !message.StartsWith(Prefix, System.StringComparison.Ordinal))
            return;

        string[] values = message.Substring(Prefix.Length).Split('/');
        if (values.Length != 5 || (values[0] != "0" && values[0] != "1") ||
            !TryRead(values[1], out float centerX) || !TryRead(values[2], out float centerY) ||
            !TryRead(values[3], out float width) || !TryRead(values[4], out float height) ||
            Mathf.Abs(centerX) > 8f || Mathf.Abs(centerY) > 8f ||
            width < 0.01f || width > 8f || height < 0.01f || height > 8f)
            return;

        player.ApplyNativeCollider(new Vector2(centerX, centerY), new Vector2(width, height), values[0] == "1");
    }

    private static bool TryRead(string value, out float result) =>
        float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result) &&
        !float.IsNaN(result) && !float.IsInfinity(result);
}
