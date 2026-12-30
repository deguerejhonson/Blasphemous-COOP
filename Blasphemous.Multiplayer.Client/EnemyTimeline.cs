using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

// All times here refer to the current room executor, including effects without
// a projectile. Never feed this estimate back into shot prediction or claims.
internal static class EnemyTimeline
{
    internal static readonly PresentationClock Clock = new();
    internal static bool Ready => Clock.Ready;
    internal static float RenderTime => Clock.RenderTime;
    internal static float Delay => Clock.Delay;
    internal static void Observe(float stamp) => Clock.Observe(stamp);
    internal static void Tick(float now) => Clock.Tick(now);
    internal static void Reset()
    {
        EnemySpritePlayback.Reset();
        Clock.Reset();
    }
}

internal sealed class PresentationClock
{
    private const float Minimum = 1f / 30f;
    private float _bossUntil = -1f;
    internal void ForBoss() => _bossUntil = Time.unscaledTime + 0.35f;
    private float _transit, _previous, _jitter, _latest, _arrival, _tick;
    internal float Delay { get; private set; }
    internal float RenderTime { get; private set; }
    internal bool Ready { get; private set; }

    internal void Reset()
    {
        _bossUntil = -1f;
        Ready = false;
        RenderTime = _jitter = 0f;
        Delay = Minimum;
    }

    internal void Observe(float stamp)
    {
        float now = Time.unscaledTime;
        float transit = now - stamp;
        // Weight each source tick once, regardless of how many actors were sent.
        if (Ready && stamp <= _latest)
            return;
        if (!Ready || now - _arrival > 0.75f)
        {
            _transit = transit;
            _jitter = 0f;
            Delay = now <= _bossUntil ? 0.08f : Minimum;
            _tick = now;
            RenderTime = Ready ? Mathf.Max(RenderTime, stamp - Delay) : stamp - Delay;
            Ready = true;
        }
        else
        {
            float variation = Mathf.Min(0.15f, Mathf.Abs(transit - _previous));
            _jitter = Mathf.Lerp(_jitter, variation, 0.1f);
            // Follow the fastest arrivals; let the baseline drift up slowly.
            _transit = Mathf.Min(transit, _transit + (now - _arrival) * 0.025f);
        }
        _latest = stamp;
        _arrival = now;
        _previous = transit;
    }

    internal void Tick(float now)
    {
        if (!Ready) return;
        float elapsed = Mathf.Max(0f, now - _tick);
        _tick = now;
        bool fighting = now <= _bossUntil;
        float target = Mathf.Min(fighting ? 0.13f : RemoteTransformSmoother.MaxInterpolationDelay,
            (fighting ? 0.08f : Minimum) + 2f * _jitter);
        Delay = Mathf.MoveTowards(Delay, target, elapsed * (target > Delay ? 0.25f : 0.05f));
        // Slew the presentation clock without reversing a played animation.
        float desired = now - _transit - Delay;
        RenderTime = Mathf.Clamp(desired, RenderTime, RenderTime + 1.15f * elapsed);
    }
}
