using System;
using Blasphemous.Multiplayer.Common;
using Blasphemous.Multiplayer.Client.Players;
using Framework.Managers;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

internal static partial class UniversalProjectileSync
{
    private static Vector3 Point(ProjectilePacket p) => new Vector3(p.X, p.Y, p.Z);
    private static bool NativeVisual(ProjectilePacket p) => (p.Flags & 8) != 0;

    private static void ApplyFrame(ProjectilePacket p, long order)
    {
        if (Remote.TryGetValue(p.Id, out var f))
        {
            if (p.Sequence <= f.ReceivedSequence) return;
            if (f.TerminalTime.HasValue)
            {
                if (p.Kind != ShotKind.Begin) return;
                RemoveRemote(p.Id);
                f = null;
            }
        }
        if (f == null)
        {
            if (Remote.Count >= 1024) return;
            var renderer = new GameObject("Co-op projectile").AddComponent<SpriteRenderer>();
            renderer.enabled = false;
            f = new Flight { Id = p.Id, Renderer = renderer, BaseMaterial = renderer.sharedMaterial,
                Samples = new System.Collections.Generic.List<ProjectilePacket>(12),
                Projectile = (p.Flags & 32) != 0, LaunchOrder = order, Resume = p.Kind != ShotKind.Begin,
                EnemyEffect = p.EnemyEffect };
            Remote.Add(p.Id, f);
        }
        float now = Time.unscaledTime;
        if (f.EnemyEffect)
        {
            if (p.Kind != ShotKind.Seed) EnemyTimeline.Observe(p.Stamp);
        }
        else
            ObserveClock(p.Stamp, now, p.Kind == ShotKind.Seed);
        if (p.Kind == ShotKind.Seed || (f.Samples.Count != 0 && p.Stamp - f.LastStamp > 0.25f))
        {
            f.Samples.Clear();
            f.Resume = true;
            f.PreviousContactCenter = null;
            f.OverlappingPlayer = false;
            f.RenderStamp = 0;
        }
        if (f.Samples.Count != 0 && p.Stamp < f.LastStamp) return;
        f.ReceivedSequence = p.Sequence;
        f.LastStamp = p.Stamp;
        f.Expires = now + 0.7f;
        if (f.Samples.Count == 12) f.Samples.RemoveAt(0);
        f.Samples.Add(p);
#if COOP_DEBUG_TOOLS
        // Keep a small sample of detailed traces and count every event.
        if ((p.Kind == ShotKind.Seed || p.Kind == ShotKind.Begin) && ++CoopFrameTiming.Launches <= 4)
            Blasphemous.ModdingAPI.ModLog.Info($"[CoopProjectile] {p.Kind} room={p.Room} version={p.Version} id={p.Id} seq={p.Sequence} stamp={p.Stamp:F3} arrival={now:F3} shape={p.Shape != null}");
#endif
    }

    private static void ScheduleRemoteEnd(ProjectilePacket p)
    {
        if (!Remote.TryGetValue(p.Id, out var f) || p.Sequence <= f.ReceivedSequence || f.TerminalTime.HasValue) return;
        f.ReceivedSequence = p.Sequence;
        f.TerminalTime = Mathf.Max(f.LastStamp, p.Stamp);
        if (p.Kind == ShotKind.Hit) f.TerminalPosition = Point(p);
    }

    private static void StartPlayback(Flight f, ProjectilePacket p)
    {
        f.Started = true;
        if (!f.Projectile || string.IsNullOrEmpty(p.Template)) return;
        f.Template = p.Template;
        f.Motion = p.Motion;
        try
        {
            bool needsTemplate = p.Motion is ShotMotion.Boomerang or ShotMotion.Accelerated ||
                p.State.Length != 0 || p.Motion is ShotMotion.Ballistic or ShotMotion.Mine;
            var prefab = needsTemplate ? ProjectileVisualPrefab.FindTemplate(p.Template) : null;
            if (prefab != null && !NativeVisual(p))
            {
                f.PrefabSprite = prefab.GetComponentInChildren<SpriteRenderer>(true);
                if (p.State.Length != 0)
                    AttachVisualParts(f, p);
            }
            if (p.Motion != ShotMotion.Sampled)
                f.Simulation = new NativeMotion(f.Renderer.transform, p, prefab);
        }
        catch (Exception ex)
        {
            Blasphemous.ModdingAPI.ModLog.Warn($"[CoopProjectile] fallback id={f.Id} motion={p.Motion} reason={ex.GetBaseException().Message}");
        }
#if COOP_DEBUG_TOOLS
        if (LoggedStarts.Add(p.Template))
            Blasphemous.ModdingAPI.ModLog.Info($"[CoopProjectile] start id={p.Id} motion={p.Motion} prefab={p.Template} simulated={f.Simulation != null} effects={f.Supplement != null} resume={f.Resume}");
#endif
    }

    // Use the game's hierarchy for secondary renderers, particles, lights and
    // trails. The primary sprite is already driven by the authoritative samples.
    private static void AttachVisualParts(Flight f, ProjectilePacket p)
    {
        var stage = ProjectileVisualPrefab.Create(p.Template, f.Renderer.transform);
        if (stage == null) return;
        var primary = stage.GetComponentInChildren<SpriteRenderer>(true);
        if (primary == null)
        {
            UnityEngine.Object.Destroy(stage);
            return;
        }
        f.Supplement = stage;
        f.PrefabSprite = primary;
        f.VisualState = new ProjectileVisualState(stage.transform);
        var relative = stage.transform.InverseTransformPoint(primary.transform.position);
        var rotation = Quaternion.Inverse(stage.transform.rotation) * primary.transform.rotation;
        stage.transform.localRotation = Quaternion.Inverse(rotation);
        stage.transform.localPosition = -(stage.transform.localRotation * relative);
        primary.enabled = false;
        ProjectileVisualPrefab.Show(stage);
    }

    private static bool Display(Flight f, ProjectilePacket p)
    {
        var renderer = f.Renderer;
        if (NativeVisual(p))
        {
            if (f.NativeVisual == null)
            {
                f.NativeVisual = ProjectileVisualPrefab.Create(p.Visual, renderer.transform);
                if (f.NativeVisual == null) return false;
                f.VisualState = new ProjectileVisualState(f.NativeVisual.transform);
                ProjectileVisualPrefab.Show(f.NativeVisual);
            }
            if (p.State != f.LastState && Protocol.TryReadProjectileVisual(p.State, out var flags))
            {
                f.VisualState.Apply(flags);
                f.LastState = p.State;
            }
        }
        else
        {
            if (f.Supplement != null && f.PrefabSprite != null && f.LastState != p.State && Protocol.TryReadProjectileVisual(p.State, out var flags))
            {
                f.VisualState.Apply(flags);
                f.PrefabSprite.enabled = false;
                f.LastState = p.State;
            }
            var nativeSprite = f.PrefabSprite != null ? f.PrefabSprite.sprite : null;
            var sprite = nativeSprite != null && nativeSprite.name == p.Visual ? nativeSprite : VfxSpriteIndex.Projectile(p.Visual);
            if (sprite == null) sprite = nativeSprite;
            if (renderer.sprite != sprite) renderer.sprite = sprite;
            bool enabled = sprite != null && (p.Flags & 4) == 0;
            if (renderer.enabled != enabled) renderer.enabled = enabled;
            if (sprite == null)
            {
#if COOP_DEBUG_TOOLS
                if (!f.MissingVisualLogged)
                    Blasphemous.ModdingAPI.ModLog.Warn($"[CoopProjectile] missing id={f.Id} prefab={p.Template} sprite={p.Visual}");
                f.MissingVisualLogged = true;
#endif
                return false;
            }
            renderer.flipX = (p.Flags & 1) != 0;
            renderer.flipY = (p.Flags & 2) != 0;
            renderer.sortingLayerID = p.Layer;
            renderer.sortingOrder = p.Order;
            renderer.color = new Color32((byte)p.Tint, (byte)(p.Tint >> 8), (byte)(p.Tint >> 16), (byte)(p.Tint >> 24));
            if (f.AppliedMaterial != p.Material)
            {
                if (p.Material.Length == 0)
                {
                    renderer.sharedMaterial = f.BaseMaterial;
                    f.AppliedMaterial = "";
                }
                else
                {
                    if ((!AppearanceMaterials.TryGetValue(p.Material, out var mat) || mat == null) &&
                        Time.unscaledTime >= _nextAppearanceLookup)
                    {
                        _nextAppearanceLookup = Time.unscaledTime + 0.75f;
                        foreach (var loaded in Resources.FindObjectsOfTypeAll<Material>())
                            if (loaded != null) AppearanceMaterials[loaded.name] = loaded;
                        AppearanceMaterials.TryGetValue(p.Material, out mat);
                    }
                    if (mat != null)
                    {
                        renderer.sharedMaterial = mat;
                        f.AppliedMaterial = p.Material;
                    }
                }
            }
        }
        if (f.EnemyEffect)
        {
            f.EffectClip ??= new EnemySpritePlayback();
            f.EffectClip.Anchor(renderer.sprite, p.Animation, p.Phase, p.Speed, p.Stamp);
        }
        f.Visible = true;
        f.AppliedSequence = p.Sequence;
        return true;
    }

    // The transform and its contact shape always come from one pair of source samples.
    private static bool Advance(Flight f, float time)
    {
        var samples = f.Samples;
        if (samples.Count == 0 || f.Renderer == null) return false;
        if (!f.Visible && !f.Resume && time < samples[0].Stamp) return false;
        if (!f.EnemyEffect && !f.Visible && !f.Resume && f.LaunchOrder != 0 && samples[0].Kind == ShotKind.Begin && samples[0].Animation != 0)
        {
            var launch = samples[0];
            EnemySync.ApplyProjectileLaunchAnimation(launch.Launcher, launch.Animation, launch.Phase, f.LaunchOrder);
            f.LaunchOrder = 0;
        }
        time = Mathf.Max(time, f.RenderStamp);
        while (samples.Count > 1 && samples[1].Stamp <= time) samples.RemoveAt(0);
        var a = samples[0];
        if (!f.Started) StartPlayback(f, a);
        var b = samples.Count > 1 ? samples[1] : a;
        float u = b.Stamp > a.Stamp ? Mathf.Clamp01((time - a.Stamp) / (b.Stamp - a.Stamp)) : 0f;
        Vector3 pos = Vector3.Lerp(Point(a), Point(b), u);
        f.Projected = false;
        if (a == b && time > a.Stamp)
        {
            if (f.TerminalPosition.HasValue)
                pos = Vector3.Lerp(pos, f.TerminalPosition.Value,
                    (time - a.Stamp) / Mathf.Max(0.001f, f.TerminalTime.Value - a.Stamp));
            else if (MayProject(f, a))
            {
                pos += new Vector3(a.Vx, a.Vy, 0f) * Mathf.Min(time - a.Stamp, MaxPrediction);
                f.Projected = true;
            }
        }
        if (f.Simulation != null && !f.Resume && !f.TerminalTime.HasValue &&
            a.Motion == f.Motion && (a != b || f.Projected) && time >= a.Stamp &&
            time - a.Stamp <= 0.06f && a.Stage == b.Stage)
        {
            try
            {
                pos = f.Simulation.Evaluate(a, b, pos, time, u);
            }
            catch (Exception ex)
            {
                f.Simulation = null;
                Blasphemous.ModdingAPI.ModLog.Warn($"[CoopProjectile] motion correction id={f.Id} reason={ex.GetBaseException().Message}");
            }
        }
        var tr = f.Renderer.transform;
        if (f.WasProjected)
        {
            var delta = (Vector2)(pos - tr.position);
            // A backwards correction is not an attack across the intervening space.
            if (Vector2.Dot(delta, f.LastVelocity) < 0f || delta.sqrMagnitude > 2.25f)
                f.PreviousContactCenter = null;
        }
        f.WasProjected = f.Projected;
        f.LastVelocity = new Vector2(a.Vx, a.Vy);
        tr.position = pos;
        tr.rotation = Quaternion.Euler(0f, 0f, Mathf.LerpAngle(a.Rotation, b.Rotation, u));
        tr.localScale = new Vector3(Mathf.Lerp(a.ScaleX, b.ScaleX, u), Mathf.Lerp(a.ScaleY, b.ScaleY, u), 1f);
        if (f.AppliedSequence != a.Sequence && !Display(f, a))
        {
            f.DisplayedCollider = default;
            f.PreviousContactCenter = null;
            return false;
        }
        f.EffectClip?.Render(f.Renderer, time);
        if (f.Resume || time - f.RenderStamp > 0.12f ||
            (f.FirstSequence != 0 && a.Sequence - f.FirstSequence > 6))
        {
            f.PreviousContactCenter = null;
            f.OverlappingPlayer = false;
        }
        f.Resume = false;
        f.RenderStamp = time;
#if COOP_DEBUG_TOOLS
        if (f.Projectile && (f.FirstSequence == 0 || (a.Sequence % 30 == 0 && f.FirstSequence != a.Sequence))
            && ++CoopFrameTiming.Displays <= 4)
            Blasphemous.ModdingAPI.ModLog.Info($"[CoopProjectile] show id={f.Id} samples={a.Sequence}-{b.Sequence} u={u:F2} ageMs={(Time.unscaledTime + _offset - a.Stamp) * 1000f:F0} predict={f.Projected} clock={_measured} position={pos}");
#endif
        f.FirstSequence = a.Sequence;
        f.SegmentEnd = b.Sequence;
        ProjectileContactShape.TryDecode(a.Shape, out var shape);
        if (b != a && ProjectileContactShape.TryDecode(b.Shape, out var next))
            shape = shape.Between(next, u);
        if (!f.DisplayedCollider.Compatible(shape)) f.PreviousContactCenter = null;
        f.DisplayedCollider = shape;
        return true;
    }

#if COOP_DEBUG_TOOLS
    internal static int RemoteVisualCount => Remote.Count;
#endif

    internal static void UpdateGuest()
    {
        float now = Time.unscaledTime;
        UpdateClock(now);
        var player = Core.Logic?.Penitent;
        var body = player != null && !player.Dead && !player.Status.Invulnerable && !player.Status.Unattacable ?
            player.DamageArea?.DamageAreaCollider : null;
        if (body != null && (!body.enabled || !body.gameObject.activeInHierarchy)) body = null;
        TrackBody(body);
        ExpiredRemote.Clear();
        foreach (var entry in Remote)
        {
            var f = entry.Value;
            float time = PlaybackTime(f, now);
            string parent = ImpactParent(f.Id);
            if (parent != null && Remote.TryGetValue(parent, out var source) && source.TerminalTime.HasValue &&
                PlaybackTime(source, now) < source.TerminalTime.Value && now < f.Expires)
                continue;
            // Preserve a live one-frame launch/impact received in the same batch.
            // Never generate retrospective damage for this presentation-only frame.
            if (!f.Visible && !f.Resume && f.TerminalTime.HasValue && time >= f.TerminalTime.Value &&
                now < f.Expires && time - f.TerminalTime.Value <= 0.1f &&
                Advance(f, f.Samples[0].Stamp))
                continue;
            if (now >= f.Expires || (f.TerminalTime.HasValue && time >= f.TerminalTime.Value))
            {
                // A reliable final pose and Hit often arrive in the same update.
                // Only sweep from a pose actually played with an eligible local body.
                if (now < f.Expires && f.TerminalTime.HasValue && f.Visible && !f.Resume &&
                    f.PreviousContactCenter.HasValue && body != null &&
                    f.Samples.Count != 0 && (f.Samples[f.Samples.Count - 1].Flags & WallSample) != 0 &&
                    Advance(f, f.TerminalTime.Value) && f.PreviousContactCenter.HasValue)
                    TryClaimContact(f, body);
                ExpiredRemote.Add(entry.Key);
                continue;
            }
            if (Advance(f, time)) TryClaimContact(f, body);
        }
        if (_refreshBody && _localBody != null) SendBody(false);
        foreach (string id in ExpiredRemote) RemoveRemote(id);
        ReplayEffects(now);
    }
}
