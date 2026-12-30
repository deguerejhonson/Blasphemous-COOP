using System.Collections.Generic;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

/// <summary>
/// Renders received transform snapshots on a short delayed timeline, with bounded
/// extrapolation when a packet arrives late. It never changes snapshot authority.
/// </summary>
internal sealed class RemoteTransformSmoother : MonoBehaviour
{
    internal const float MaxInterpolationDelay = 0.09f;
    private const int MaxSnapshots = 8;
    private const float MaxSampleGap = 0.45f;
    private const float MaxExtrapolation = 0.12f;

    private struct Snapshot
    {
        internal float Time;
        internal Vector3 Position;
        internal Quaternion Rotation;
        internal Vector3 Scale;
    }

    private readonly List<Snapshot> _snapshots = new(MaxSnapshots);
    private bool _initialized;
    private bool _localPosition;
    private bool _manualUpdate;
    private bool _snapshotMode;
    private float _interpolationDelay;
    private float _sampleInterval;
    private bool _terminalSample;
    private bool _extrapolate;

    internal float LatestSampleTime => _snapshots.Count == 0 ? 0f : _snapshots[_snapshots.Count - 1].Time;
    internal float RenderTime => Time.unscaledTime - _interpolationDelay;

    internal void Snap(Vector3 position, Quaternion rotation, Vector3 scale, bool localPosition)
    {
        _localPosition = localPosition;
        _snapshots.Clear();
        _snapshots.Add(new Snapshot
        {
            Time = Time.unscaledTime,
            Position = position,
            Rotation = rotation,
            Scale = scale
        });
        _interpolationDelay = 0f;
        _sampleInterval = 0.1f;
        _snapshotMode = false;
        _terminalSample = false;
        _initialized = true;
        Apply(position, rotation, scale);
        enabled = true;
    }

    internal void SetTarget(Vector3 position, Quaternion rotation, Vector3 scale,
        bool localPosition, float duration, float snapDistance) =>
        SetSnapshotTarget(position, rotation, scale, localPosition,
            Mathf.Max(0.02f, duration), Mathf.Max(0.1f, duration * 1.5f), snapDistance);

    // A true result means playback started a new interpolation buffer.
    internal bool SetSnapshotTarget(Vector3 position, Quaternion rotation, Vector3 scale,
        bool localPosition, float sampleInterval, float interpolationDelay, float snapDistance, float? receivedAt = null,
        bool extrapolate = true, bool sourceTime = false)
    {
        float now = receivedAt ?? Time.unscaledTime;
        sampleInterval = Mathf.Clamp(sampleInterval, 1f / 60f, 0.25f);
        interpolationDelay = Mathf.Clamp(interpolationDelay, 0.02f, MaxInterpolationDelay);
        _extrapolate = extrapolate;

        bool hasSample = _snapshots.Count > 0;
        Snapshot latest = hasSample ? _snapshots[_snapshots.Count - 1] : default;
        // Delayed actors compare against the last received position when detecting real jumps.
        Vector3 reference = !_initialized ? position : !extrapolate && hasSample ? latest.Position : GetPosition();
        float gap = hasSample ? now - latest.Time : 0f;
        if (!_initialized || !_snapshotMode || _localPosition != localPosition ||
            (position - reference).sqrMagnitude > snapDistance * snapDistance || gap > MaxSampleGap)
        {
            Snap(position, rotation, scale, localPosition);
            _snapshotMode = true;
            _sampleInterval = sampleInterval;
            _interpolationDelay = interpolationDelay;
            if (receivedAt.HasValue)
            {
                Snapshot first = _snapshots[0];
                first.Time = now;
                _snapshots[0] = first;
            }
            return true;
        }

        _sampleInterval = sampleInterval;
        _interpolationDelay = interpolationDelay;
        float sampleTime = now;
        Snapshot previous = _snapshots[_snapshots.Count - 1];
        // Multiple queued packets can be applied during one game frame. Preserve their
        // sampling cadence instead of assigning every snapshot the same local timestamp.
        if (!sourceTime && sampleTime - previous.Time < sampleInterval * 0.5f)
            sampleTime = previous.Time + sampleInterval;

        AddSnapshot(new Snapshot
        {
            Time = sampleTime,
            Position = position,
            Rotation = rotation,
            Scale = scale
        });
        enabled = true;
        return false;
    }

    internal float SetTerminalSnapshot(Vector3? contactPoint)
    {
        var last = _snapshots[_snapshots.Count - 1];
        last.Time = Mathf.Max(Time.unscaledTime, last.Time + 0.001f);
        if (contactPoint.HasValue)
        {
            TrimPastContact(contactPoint.Value);
            last.Position = contactPoint.Value;
        }
        AddSnapshot(last);
        _terminalSample = true;
        return last.Time;
    }

    private void TrimPastContact(Vector3 contact)
    {
        int last = _snapshots.Count - 1;
        if (last < 1)
            return;
        Vector2 approach = _snapshots[last].Position - _snapshots[last - 1].Position;
        float renderTime = RenderTime;
        // A native update can sample the projectile past the contact before destruction.
        while (last > 0 && _snapshots[last].Time > renderTime &&
            Vector2.Dot((Vector2)(_snapshots[last].Position - contact), approach) > 0f)
            _snapshots.RemoveAt(last--);
    }

    private void AddSnapshot(Snapshot snapshot)
    {
        _snapshots.Add(snapshot);
        if (_snapshots.Count > MaxSnapshots)
            _snapshots.RemoveAt(0);
    }

    internal void Stop()
    {
        _snapshots.Clear();
        _initialized = false;
        _snapshotMode = false;
        _terminalSample = false;
        enabled = false;
    }

    internal void SetManualUpdate(bool manualUpdate) => _manualUpdate = manualUpdate;

    internal void Advance() => AdvanceTo(RenderTime);

    private void LateUpdate()
    {
        if (!_manualUpdate)
            Advance();
    }

    internal void AdvanceTo(float renderTime)
    {
        if (!_initialized || !_snapshotMode || _snapshots.Count == 0)
            return;

        while (_snapshots.Count > 2 && _snapshots[1].Time <= renderTime)
            _snapshots.RemoveAt(0);

        Snapshot first = _snapshots[0];
        if (_snapshots.Count == 1 || renderTime <= first.Time)
        {
            Apply(first.Position, first.Rotation, first.Scale);
            return;
        }

        for (int i = 1; i < _snapshots.Count; i++)
        {
            Snapshot next = _snapshots[i];
            if (renderTime > next.Time)
                continue;

            Snapshot previous = _snapshots[i - 1];
            float duration = Mathf.Max(0.001f, next.Time - previous.Time);
            float progress = Mathf.Clamp01((renderTime - previous.Time) / duration);
            Apply(Vector3.Lerp(previous.Position, next.Position, progress),
                Quaternion.Slerp(previous.Rotation, next.Rotation, progress),
                Vector3.Lerp(previous.Scale, next.Scale, progress));
            return;
        }

        Snapshot latest = _snapshots[_snapshots.Count - 1];
        if (!_extrapolate || _terminalSample || _snapshots.Count < 2)
        {
            Apply(latest.Position, latest.Rotation, latest.Scale);
            return;
        }

        Snapshot beforeLatest = _snapshots[_snapshots.Count - 2];
        float sampleDuration = Mathf.Max(0.001f, latest.Time - beforeLatest.Time);
        float extrapolation = Mathf.Clamp(renderTime - latest.Time, 0f, MaxExtrapolation);
        Vector3 velocity = (latest.Position - beforeLatest.Position) / sampleDuration;
        Apply(latest.Position + velocity * extrapolation, latest.Rotation, latest.Scale);
    }

    private Vector3 GetPosition() => _localPosition ? transform.localPosition : transform.position;

    private void Apply(Vector3 position, Quaternion rotation, Vector3 scale)
    {
        if (_localPosition)
            transform.localPosition = position;
        else
            transform.position = position;
        transform.rotation = rotation;
        transform.localScale = scale;
    }
}
