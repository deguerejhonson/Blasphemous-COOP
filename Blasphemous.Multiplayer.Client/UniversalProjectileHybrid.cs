using System;
using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Common;
using Gameplay.GameControllers.Bosses.HighWills.Attack;
using Gameplay.GameControllers.Enemies.Projectiles;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

internal static partial class UniversalProjectileSync
{
    // Optional native fields stay isolated. Failure to bind a particular enemy
    // must never disable room motion, clock sync or the ordinary projectile path.
    private static class ReturnState
    {
        internal static readonly AccessTools.FieldRef<BoomerangProjectile, Vector3> Origin =
            AccessTools.FieldRefAccess<BoomerangProjectile, Vector3>("originPosition");
        internal static readonly AccessTools.FieldRef<BoomerangProjectile, Vector3> Target =
            AccessTools.FieldRefAccess<BoomerangProjectile, Vector3>("targetPosition");
        internal static readonly AccessTools.FieldRef<BoomerangProjectile, float> Speed =
            AccessTools.FieldRefAccess<BoomerangProjectile, float>("_maxSpeed");
        internal static readonly AccessTools.FieldRef<BoomerangProjectile, float> Counter =
            AccessTools.FieldRefAccess<BoomerangProjectile, float>("_counter");
    }

    private static class AccelerationState
    {
        internal static readonly AccessTools.FieldRef<AcceleratedProjectile, Vector2> Acceleration =
            AccessTools.FieldRefAccess<AcceleratedProjectile, Vector2>("_accel");
    }

    private static void ConfigureMotion(Flight flight)
    {
        var weapon = flight.Weapon;
        if (weapon == null) return;
        var root = ProjectileVisualPrefab.Root(weapon);
        flight.Template = ProjectileVisualPrefab.Key(weapon, root);
        flight.Source = root.GetComponent<Projectile>();
        flight.Motion = flight.Source switch
        {
            BoomerangProjectile => ShotMotion.Boomerang,
            AcceleratedProjectile => ShotMotion.Accelerated,
            BouncingProjectile => ShotMotion.Bounce,
            HomingProjectile => ShotMotion.Guided,
            CurvedProjectile => ShotMotion.Curve,
            SplineFollowingProjectile => ShotMotion.Spline,
            StraightProjectile straight when straight.GetType() == typeof(StraightProjectile) ||
                straight.GetType() == typeof(TargetedProjectile) || straight is ParriableProjectile ||
                straight is BulletTimeProjectile => ShotMotion.Straight,
            _ => ShotMotion.Sampled
        };
        if (IsThrown(weapon))
        {
            flight.PhysicsBody = weapon.GetComponentInParent<Rigidbody2D>();
            if (flight.PhysicsBody != null) flight.Motion = ShotMotion.Ballistic;
        }
        if (weapon is RangedMine) flight.Motion = ShotMotion.Mine;
        if (weapon is Gameplay.GameControllers.Bosses.PietyMonster.ThornProjectile.ThornProjectile)
            flight.Motion = ShotMotion.Curve;
        if (flight.Renderer != null && weapon is not Gameplay.GameControllers.Bosses.PietyMonster.ThornProjectile.ThornProjectile &&
            (root.GetComponentInChildren<TrailRenderer>(true) != null ||
            root.GetComponentInChildren<Light>(true) != null || root.GetComponentsInChildren<SpriteRenderer>(true).Length > 1 ||
            root.GetComponentInChildren<ParticleSystem>(true) != null))
            flight.VisualState = new ProjectileVisualState(root);
    }

    private static void DescribeMotion(Flight flight, ProjectilePacket p)
    {
        if (!flight.Projectile) return;
        p.Template = flight.Template ?? "";
        p.Motion = flight.Motion;
        try
        {
            if (flight.Source is BoomerangProjectile blade && p.Motion == ShotMotion.Boomerang)
            {
                Vector3 origin = ReturnState.Origin(blade);
                Vector3 target = ReturnState.Target(blade);
                p.OriginX = origin.x;
                p.OriginY = origin.y;
                p.TargetX = target.x;
                p.TargetY = target.y;
                p.Stage = (byte)blade._currentPhase;
                p.PhaseTime = Mathf.Max(0f, ReturnState.Counter(blade));
                p.LaunchSpeed = Mathf.Abs(ReturnState.Speed(blade));
            }
            else if (flight.Source is AcceleratedProjectile accelerated && p.Motion == ShotMotion.Accelerated)
            {
                Vector2 acceleration = AccelerationState.Acceleration(accelerated);
                p.AccelX = acceleration.x;
                p.AccelY = acceleration.y;
            }
            if (p.Motion == ShotMotion.Bounce && flight.Source is BouncingProjectile bounce)
                p.Gravity = -bounce.gravity;
            if (p.Motion == ShotMotion.Ballistic && flight.PhysicsBody != null)
                p.Gravity = flight.PhysicsBody.gravityScale * Physics2D.gravity.y;

            // Unity moves straight projectiles in world space. Guided shots and
            // tween-driven paths instead use the actual displacement of the sprite.
            if (p.Motion == ShotMotion.Ballistic && flight.PhysicsBody != null)
            {
                p.Vx = flight.PhysicsBody.velocity.x;
                p.Vy = flight.PhysicsBody.velocity.y;
            }
            else if (flight.Source != null &&
                (p.Motion == ShotMotion.Boomerang || p.Motion == ShotMotion.Accelerated ||
                 p.Motion == ShotMotion.Bounce || (p.Motion == ShotMotion.Straight && !flight.Visible)))
            {
                p.Vx = flight.Source.velocity.x;
                p.Vy = flight.Source.velocity.y;
            }
        }
        catch (Exception ex)
        {
            flight.Motion = p.Motion = ShotMotion.Sampled;
            ModLog.Warn($"[CoopProjectile] native state unavailable for {flight.Template}: {ex.GetBaseException().Message}");
        }
    }

    private static bool NeedsMotionEvent(Flight flight, ProjectilePacket p)
    {
        if (flight.LastStage != p.Stage) return true;
        Vector2 next = new Vector2(p.Vx, p.Vy);
        if (p.Motion == ShotMotion.Bounce &&
            (flight.LastVelocity.y < 0f && next.y > 0f || flight.LastVelocity.x * next.x < 0f)) return true;
        return flight.LastVelocity.sqrMagnitude > 0.01f && next.sqrMagnitude > 0.01f &&
            Vector2.Dot(flight.LastVelocity, next) < 0f;
    }

    private static bool CanSkipCorrection(Flight flight, ProjectilePacket p, ProjectileContactShape shape, float dt)
    {
        if (!flight.Projectile || p.Kind != ShotKind.Frame || dt <= 0f ||
            p.Motion == ShotMotion.Sampled || p.Visual != flight.LastVisual ||
            p.Tint != flight.LastTint || (p.Flags & 15) != flight.LastAppearance ||
            p.Material != flight.LastMaterial || p.Order != flight.LastOrder || p.Layer != flight.LastLayer ||
            Mathf.Abs(Mathf.DeltaAngle(p.Rotation, flight.LastRotation)) > 2f ||
            Mathf.Abs(p.ScaleX - flight.LastScale.x) > 0.002f || Mathf.Abs(p.ScaleY - flight.LastScale.y) > 0.002f ||
            (shape.Offset - flight.LastShape.Offset).sqrMagnitude > 0.0001f ||
            (shape.Size - flight.LastShape.Size).sqrMagnitude > 0.0001f ||
            Mathf.Abs(Mathf.DeltaAngle(shape.Angle, flight.LastShape.Angle)) > 2f) return false;

        float interval = flight.Predictable && p.Motion == ShotMotion.Straight ? 0.05f : 1f / 30f;
        if (dt + 0.0001f >= interval) return false;
        var predicted = (Vector2)flight.LastSentPosition + flight.LastVelocity * dt;
        return (predicted - new Vector2(p.X, p.Y)).sqrMagnitude < 0.0004f;
    }

    // This object is never activated. Awake, entity registration, collision,
    // damage, audio and AI callbacks must run only on the executor. We manually
    // call just the game's movement tick on a fresh component with no listeners.
    private sealed class NativeMotion
    {
        private readonly StraightProjectile _simulation;
        private readonly Action _step;
        private Vector3 _position;
        private int _checkpoint;
        private float _elapsed;
        private float _lastTime;

        internal NativeMotion(Transform parent, ProjectilePacket p, GameObject template)
        {
            var node = new GameObject("Co-op motion");
            node.SetActive(false);
            node.transform.SetParent(parent, false);
            node.transform.position = Point(p);
            try
            {
                if (p.Motion == ShotMotion.Boomerang)
                {
                    var original = template != null ? template.GetComponent<BoomerangProjectile>() : null;
                    if (original == null) throw new InvalidOperationException("missing return curves");
                    var blade = node.AddComponent<BoomerangProjectile>();
                    blade.brakeDistance = original.brakeDistance;
                    blade.brakeSeconds = original.brakeSeconds;
                    blade.accelerationSeconds = original.accelerationSeconds;
                    blade.accelerationFactor = original.accelerationFactor;
                    blade.brakeCurve = original.brakeCurve;
                    blade.accelCurve = original.accelCurve;
                    blade.reactionChecker = node.AddComponent<ProjectileReaction>();
                    blade.Init(new Vector3(p.OriginX, p.OriginY), new Vector3(p.TargetX, p.TargetY), p.LaunchSpeed);
                    _simulation = blade;
                }
                else if (p.Motion == ShotMotion.Accelerated)
                {
                    // Calling AcceleratedProjectile.Init also mutates shared explosion
                    // prefabs. Restore its already-resolved acceleration instead.
                    var original = template != null ? template.GetComponent<AcceleratedProjectile>() : null;
                    if (original == null) throw new InvalidOperationException("missing acceleration settings");
                    var accelerated = node.AddComponent<AcceleratedProjectile>();
                    accelerated.velocityMultiplier = original.velocityMultiplier;
                    accelerated.clampsMaxSpeed = original.clampsMaxSpeed;
                    accelerated.maxSpeed = original.maxSpeed;
                    _simulation = accelerated;
                }
                else
                {
                    _simulation = node.AddComponent<StraightProjectile>();
                    var velocity = new Vector3(p.Vx, p.Vy);
                    _simulation.Init(velocity, velocity.magnitude);
                }
                _simulation.useOrientation = false;
                _simulation.timeToLive = 3600f;
                _simulation.ResetTTL();
                var method = AccessTools.Method(_simulation.GetType(), "OnUpdate", Type.EmptyTypes);
                _step = (Action)Delegate.CreateDelegate(typeof(Action), _simulation, method);
            }
            catch
            {
                UnityEngine.Object.Destroy(node);
                throw;
            }
        }

        internal Vector3 Evaluate(ProjectilePacket a, ProjectilePacket b, Vector3 reference, float time, float fraction)
        {
            if (_checkpoint != a.Sequence || _lastTime > time)
            {
                _checkpoint = a.Sequence;
                _lastTime = a.Stamp;
                _elapsed = 0f;
                _position = Point(a);
                if (a.Motion is ShotMotion.Curve or ShotMotion.Spline or ShotMotion.Guided or ShotMotion.Mine)
                {
                    // Resolve each local step from the executor's actual path. Never
                    // retarget the local Penitent or reroll a native tween on a peer.
                    Vector3 segment = Point(b) - Point(a);
                    _simulation.Init(segment, segment.magnitude / Mathf.Max(0.001f, b.Stamp - a.Stamp));
                }
                else _simulation.velocity = new Vector2(a.Vx, a.Vy);
                if (_simulation is BoomerangProjectile blade)
                {
                    blade._currentPhase = (BoomerangProjectile.BOOMERANG_PHASES)a.Stage;
                    ReturnState.Counter(blade) = a.PhaseTime;
                    blade.lastDistanceToTarget = Vector2.Distance(_position, new Vector2(a.TargetX, a.TargetY));
                }
                if (_simulation is AcceleratedProjectile accelerated)
                    AccelerationState.Acceleration(accelerated) = new Vector2(a.AccelX, a.AccelY);
            }
            float delta = Mathf.Min(time - _lastTime, 0.06f - _elapsed);
            _lastTime = time;
            if (delta > 0f && Time.deltaTime > 0f)
            {
                _simulation.transform.position = _position;
                _step();
                // OnUpdate uses scaled frame time. The network cursor can cover
                // only part of a frame at a new checkpoint or while correcting jitter.
                float ratio = Mathf.Clamp(delta / Time.deltaTime, 0f, 2f);
                _position += (_simulation.transform.position - _position) * ratio;
                if (a.Motion is ShotMotion.Ballistic or ShotMotion.Bounce)
                    _simulation.velocity += Vector2.up * (a.Gravity * delta);
                _elapsed += delta;
            }
            Vector3 error = _position - reference;
            if (!(error.sqrMagnitude <= 0.0225f)) return reference;
            // Exact endpoints win. Never bend a validated segment around a corner.
            return a == b ? _position : reference + Vector3.ClampMagnitude(error, 0.025f) * (1f - fraction);
        }
    }
}
