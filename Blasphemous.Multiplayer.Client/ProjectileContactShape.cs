using System;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

internal struct ProjectileContactShape
{
    private enum Kind : byte { Box = 1, Circle, VerticalCapsule, HorizontalCapsule }

    private static readonly Collider2D[] Overlaps = new Collider2D[32];
    private static readonly RaycastHit2D[] Sweeps = new RaycastHit2D[32];

    private Kind _kind;
    internal int Sample;
    internal Vector2 Offset;
    internal Vector2 Size;
    internal float Angle;
    internal bool Enabled;

    internal static bool TrySample(Collider2D collider, Vector2 anchor, out ProjectileContactShape shape)
    {
        shape = default;
        var scale = collider.transform.lossyScale;
        var absScale = new Vector2(Mathf.Abs(scale.x), Mathf.Abs(scale.y));
        switch (collider)
        {
            case BoxCollider2D box when box.edgeRadius == 0f:
                shape._kind = Kind.Box;
                shape.Size = Vector2.Scale(box.size, absScale);
                break;
            case CircleCollider2D circle:
                shape._kind = Kind.Circle;
                shape.Size = Vector2.one * (2f * circle.radius * Mathf.Max(absScale.x, absScale.y));
                break;
            case CapsuleCollider2D capsule:
                shape._kind = capsule.direction == CapsuleDirection2D.Vertical
                    ? Kind.VerticalCapsule : Kind.HorizontalCapsule;
                shape.Size = Vector2.Scale(capsule.size, absScale);
                break;
            default:
                return false;
        }

        shape.Offset = (Vector2)collider.transform.TransformPoint(collider.offset) - anchor;
        shape.Angle = collider.transform.eulerAngles.z;
        shape.Enabled = shape.Size.x > 0f && shape.Size.y > 0f;
        return true;
    }

    internal bool FindContact(Collider2D body, Vector2 center, Vector2? from, out bool overlapping, out Vector2 contact)
    {
        return FindContact(body, center, from, out overlapping, out contact, out _);
    }

    internal bool FindContact(Collider2D body, Vector2 center, Vector2? from, out bool overlapping,
        out Vector2 contact, out RaycastHit2D firstHit)
    {
        firstHit = default;
        contact = center;
        overlapping = false;
        Vector2 start = from ?? center;
        Bounds bodyBounds = body.bounds;
        float radius = 0.5f * Size.magnitude;
        if (Mathf.Min(start.x, center.x) > bodyBounds.max.x + radius ||
            Mathf.Max(start.x, center.x) < bodyBounds.min.x - radius ||
            Mathf.Min(start.y, center.y) > bodyBounds.max.y + radius ||
            Mathf.Max(start.y, center.y) < bodyBounds.min.y - radius)
            return false;

        var filter = new ContactFilter2D { useTriggers = true };
        filter.SetLayerMask(1 << body.gameObject.layer);
        var direction = _kind == Kind.VerticalCapsule ? CapsuleDirection2D.Vertical : CapsuleDirection2D.Horizontal;
        int count = _kind == Kind.Box ? Physics2D.OverlapBox(center, Size, Angle, filter, Overlaps)
            : _kind == Kind.Circle ? Physics2D.OverlapCircle(center, Size.x * 0.5f, filter, Overlaps)
            : Physics2D.OverlapCapsule(center, Size, direction, Angle, filter, Overlaps);
        for (int i = 0; i < count; i++)
            overlapping |= Overlaps[i] == body;

        if (!from.HasValue)
            return overlapping;
        Vector2 motion = center - from.Value;
        float distance = motion.magnitude;
        if (distance <= 0.0001f)
            return overlapping;

        Vector2 heading = motion / distance;
        count = _kind == Kind.Box ? Physics2D.BoxCast(from.Value, Size, Angle, heading, filter, Sweeps, distance)
            : _kind == Kind.Circle ? Physics2D.CircleCast(from.Value, Size.x * 0.5f, heading, filter, Sweeps, distance)
            : Physics2D.CapsuleCast(from.Value, Size, direction, Angle, heading, filter, Sweeps, distance);
        for (int i = 0; i < count; i++)
        {
            if (Sweeps[i].collider != body)
                continue;
            firstHit = Sweeps[i];
            contact = from.Value + heading * firstHit.distance;
            return true;
        }
        return overlapping;
    }

    internal bool Compatible(ProjectileContactShape next) => _kind == next._kind && Enabled == next.Enabled;

    internal ProjectileContactShape Between(ProjectileContactShape next, float fraction)
    {
        if (!Compatible(next)) return this;
        var result = this;
        result.Offset = Vector2.Lerp(Offset, next.Offset, fraction);
        result.Size = Vector2.Lerp(Size, next.Size, fraction);
        result.Angle = Mathf.LerpAngle(Angle, next.Angle, fraction);
        return result;
    }

    internal byte[] Encode()
    {
        var bytes = new byte[26];
        bytes[0] = (byte)_kind;
        bytes[1] = Enabled ? (byte)1 : (byte)0;
        Buffer.BlockCopy(BitConverter.GetBytes(Sample), 0, bytes, 2, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(Offset.x), 0, bytes, 6, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(Offset.y), 0, bytes, 10, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(Size.x), 0, bytes, 14, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(Size.y), 0, bytes, 18, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(Angle), 0, bytes, 22, 4);
        return bytes;
    }

    internal static bool TryDecode(byte[] bytes, out ProjectileContactShape shape)
    {
        shape = default;
        if (bytes == null) return false;
        if (bytes.Length != 26 || bytes[0] > 4 || bytes[1] > 1)
            return false;
        var decoded = new ProjectileContactShape
        {
            _kind = (Kind)bytes[0], Enabled = bytes[1] == 1,
            Sample = BitConverter.ToInt32(bytes, 2),
            Offset = new Vector2(BitConverter.ToSingle(bytes, 6), BitConverter.ToSingle(bytes, 10)),
            Size = new Vector2(BitConverter.ToSingle(bytes, 14), BitConverter.ToSingle(bytes, 18)),
            Angle = BitConverter.ToSingle(bytes, 22)
        };
        if (decoded.Sample <= 0 || !IsFinite(decoded.Offset.x) || !IsFinite(decoded.Offset.y) ||
            !IsFinite(decoded.Size.x) || !IsFinite(decoded.Size.y) || !IsFinite(decoded.Angle) ||
            (decoded.Enabled && (decoded._kind == 0 || decoded.Size.x <= 0f || decoded.Size.y <= 0f)))
            return false;
        shape = decoded;
        return true;
    }

    private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
}
