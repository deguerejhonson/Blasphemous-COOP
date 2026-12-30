using Blasphemous.Multiplayer.Common;
using CreativeSpore.SmartColliders;
using Framework.Managers;
using Gameplay.GameControllers.Enemies.BellGhost;
using System.Collections.Generic;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

internal static partial class UniversalProjectileSync
{
    private const byte WallSample = 64;

    private sealed class WallStop
    {
        internal Vector2 Surface, Normal, Center;
    }

    // Only a solid that actually triggered native destruction can close a single-hit
    // flight this way. TTL, sword deflection and player hits must never open this path.
    private static void CaptureWallStop(Flight flight, ProjectileWeapon weapon, Collider2D obstacle, ref Vector3 terminal)
    {
        if (!flight.AcceptsClaims || flight.ContactHistory == null || flight.Spent ||
            !StopsOnContact(weapon, obstacle.gameObject.layer)) return;
        var player = Core.Logic?.Penitent;
        var body = player?.DamageArea?.DamageAreaCollider;
        if (body == null || !StopsOnContact(weapon, body.gameObject.layer)) return;
        var platform = player.PlatformCharacterController?.GetComponent<SmartPlatformCollider>();
        if (platform == null) return;
        int solidLayers = platform.LayerCollision;
        if ((solidLayers & (1 << obstacle.gameObject.layer)) == 0 ||
            !TrySampleCollider(flight, terminal, out var shape) || !shape.Enabled) return;

        Vector2 current = (Vector2)terminal + shape.Offset;
        Vector2 end = current;
        // A physics callback can follow a rendered pose already touching the wall.
        // Walk back only over contiguous recent poses to find the actual entry.
        for (int i = flight.SendSample; i > 0 && flight.SendSample - i < 6; i--)
        {
            var prior = flight.ContactHistory[i % ContactHistorySize];
            if (prior.Shape.Sample != i || !prior.Shape.Compatible(shape) ||
                Time.unscaledTime - prior.Time > 0.12f) break;
            if ((end - prior.Center).sqrMagnitude <= 0.00000001f) continue;
            if (!shape.FindContact(obstacle, end, prior.Center, out _, out var center, out var hit))
                break;
            if (hit.collider == obstacle && hit.distance > 0f &&
                Vector2.Dot(hit.normal, end - prior.Center) < 0f)
            {
                flight.Wall = new WallStop { Surface = hit.point, Normal = hit.normal, Center = center };
                terminal += (Vector3)(center - current);
                SendFrame(flight, terminal);
#if COOP_DEBUG_TOOLS
                Blasphemous.ModdingAPI.ModLog.Info($"[CoopDiag][Projectile contact] wall shot={flight.Id} sample={flight.SendSample} center={center} surface={hit.point} normal={hit.normal}");
#endif
                return;
            }
            end = prior.Center;
        }
#if COOP_DEBUG_TOOLS
        Blasphemous.ModdingAPI.ModLog.Info($"[CoopDiag][Projectile contact] wall unresolved shot={flight.Id} sample={flight.SendSample} center={current}");
#endif
    }

    private sealed class BodyHistory
    {
        internal readonly ProjectilePacket[] Poses = new ProjectilePacket[ContactHistorySize];
        internal int Latest;
        internal float LastArrival;
    }

    private static readonly Dictionary<string, BodyHistory> Bodies = new();
    private static ProjectilePacket _localBody, _priorBody;
    private static int _bodyCounter, _sentBody;
    private static float _bodyRefresh;
    private static bool _refreshBody;

    private static void ClearContacts()
    {
        Bodies.Clear();
        _localBody = _priorBody = null;
        _sentBody = 0;
        _bodyRefresh = 0f;
    }

    internal static void ForgetObserver(string name)
    {
        Bodies.Remove(name);
        foreach (var flight in ClaimableFlights.Values) flight.GuestClaims?.Remove(name);
    }

    // Only one body stream per observer, independent of the number of shots.
    // Preserve the exact local posture before a claim, including the end of a dash.
    private static void TrackBody(Collider2D body)
    {
        bool needed = false;
        foreach (var f in Remote.Values)
            if (f.Samples.Count != 0 && f.Samples[f.Samples.Count - 1].Shape != null)
            {
                needed = true;
                break;
            }
        if (!needed || Main.Multiplayer.SpectatorCameraManager.IsViewingOtherRoom)
        {
            _localBody = _priorBody = null;
            return;
        }
        var bounds = body != null ? body.bounds : default;
        byte active = (byte)(body != null && bounds.size.x > 0f && bounds.size.y > 0f ? 1 : 0);
        bool change = _localBody == null || active != _localBody.Flags ||
            Mathf.Abs(bounds.size.y - _localBody.ScaleY) > 0.02f || Mathf.Abs(bounds.size.x - _localBody.ScaleX) > 0.02f;
        _priorBody = _localBody;
        _localBody = new ProjectilePacket { Kind = ShotKind.Body, Sequence = ++_bodyCounter, Flags = active, Stamp = Time.unscaledTime,
            X = bounds.center.x, Y = bounds.center.y, ScaleX = bounds.size.x, ScaleY = bounds.size.y };
        _refreshBody = change || Time.unscaledTime >= _bodyRefresh;
    }

    private static bool SendBody(bool includePrevious)
    {
        if (_localBody == null) return false;
        if (_sentBody == _localBody.Sequence) return true;
        if (includePrevious && _priorBody != null && _priorBody.Sequence != _sentBody &&
            !SendPacket(_priorBody)) return false;
        if (!SendPacket(_localBody)) return false;
        _sentBody = _localBody.Sequence;
        _bodyRefresh = Time.unscaledTime + 0.05f;
        return true;
    }

    private static void ReceiveContact(ProjectilePacket p)
    {
        if (!EnemySync.HasAuthoritativeTargets) return;
        if (p.Kind == ShotKind.Claim)
        {
            ReceiveClaim(p);
            return;
        }
        var peer = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(p.Sender, logMissing: false);
        if (peer == null || peer.IsDead) return;
        if (!Bodies.TryGetValue(p.Sender, out var history))
            Bodies[p.Sender] = history = new BodyHistory();
        if (p.Sequence <= history.Latest) return;
        if (p.Flags != 0 && ((Vector2)peer.ArenaBody.center - new Vector2(p.X, p.Y)).sqrMagnitude > 9f) return;
        history.Latest = p.Sequence;
        history.LastArrival = Time.unscaledTime;
        history.Poses[p.Sequence % ContactHistorySize] = p;
    }

    private static bool ValidateContact(Flight flight, ProjectilePacket claim, Vector2 point)
    {
        if (!Bodies.TryGetValue(claim.Sender, out var history) || claim.BodyId != history.Latest ||
            Time.unscaledTime - history.LastArrival > 0.25f) return false;
        var body = history.Poses[claim.BodyId % ContactHistorySize];
        if (body == null || body.Sequence != claim.BodyId || body.Flags != 1 ||
            Mathf.Abs(body.Stamp - claim.Stamp) > 0.05f || body.ScaleX <= 0 || body.ScaleY <= 0) return false;
        var center = new Vector2(body.X, body.Y);
        if (claim.Fraction < 1f && claim.BodyId > 1)
        {
            var prior = history.Poses[(claim.BodyId - 1) % ContactHistorySize];
            if (prior != null && prior.Sequence == claim.BodyId - 1 && prior.Flags == 1 &&
                body.Stamp >= prior.Stamp && body.Stamp - prior.Stamp <= 0.1f)
                center = Vector2.Lerp(new Vector2(prior.X, prior.Y), center, claim.Fraction);
        }

        // Never extend the segment tolerance through a wall. The body must be
        // on the incoming side and the reported shot center at or before first contact.
        var wall = flight.Wall;
        if (wall != null && (Vector2.Dot(center - wall.Surface, wall.Normal) <= 0f ||
            Vector2.Dot(point - wall.Center, wall.Normal) < -0.001f)) return false;

        // Visual prediction never grants a hit. Check every native segment in the
        // bounded interval, including the real samples taken during the round trip.
        int last = claim.Last;
        if (last > flight.SendSample || flight.SendSample - claim.First >= ContactHistorySize) return false;
        if (claim.Flags == 1) last += Mathf.Min(4, Mathf.Max(0, flight.SendSample - last));
        ContactSample prev = default;
        for (int i = 0; i <= last - claim.First; i++)
        {
            int id = claim.First + i;
            var sample = flight.ContactHistory[id % ContactHistorySize];
            if (sample.Shape.Sample != id || Time.unscaledTime - sample.Time > 0.75f) return false;
            if (id > claim.Last && sample.Time - flight.ContactHistory[claim.Last % ContactHistorySize].Time > MaxPrediction + 0.02f)
                break;
            if (sample.Shape.Enabled)
            {
                Vector2 start = prev.Shape.Enabled && prev.Shape.Compatible(sample.Shape) ? prev.Center : sample.Center;
                if (NearContactSegment(point, start, sample.Center))
                {
                    float radius = sample.Shape.Size.magnitude * 0.5f + 0.08f;
                    if (Mathf.Abs(center.x - point.x) <= body.ScaleX * 0.5f + radius &&
                        Mathf.Abs(center.y - point.y) <= body.ScaleY * 0.5f + radius)
                        return true;
                }
            }
            prev = sample;
        }
        return false;
    }
}
