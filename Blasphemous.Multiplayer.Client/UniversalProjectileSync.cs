
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Client.BossSync;
using Blasphemous.Multiplayer.Common;
using Blasphemous.ModdingAPI;
using Framework.FrameworkCore;
using Framework.Managers;
using Framework.Util;
using Gameplay.GameControllers.Bosses.BurntFace;
using Gameplay.GameControllers.Bosses.CommonAttacks;
using Gameplay.GameControllers.Enemies.BellGhost;
using Gameplay.GameControllers.Enemies.JarThrower.Animator;
using Gameplay.GameControllers.Enemies.JarThrower.Attack;
using Gameplay.GameControllers.Enemies.Projectiles;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Entities.Weapon;
using Gameplay.GameControllers.Penitent;
using Gameplay.GameControllers.Penitent.Damage;
using HarmonyLib;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using Gameplay.GameControllers.Effects.Entity.BlobShadow;
using System.Text;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Blasphemous.Multiplayer.Client;

[HarmonyPatch]
internal static partial class UniversalProjectileSync
{
    private const float ClaimGracePeriod = 0.3f;

    private sealed class Flight
    {
        internal string Id;
        internal SpriteRenderer Renderer;
        internal Transform NativeRoot;
        internal string NativeVisualKey;
        internal GameObject NativeVisual;
        internal ProjectileVisualState VisualState;
        internal List<ProjectilePacket> Samples;
        internal int ReceivedSequence, AppliedSequence;
        internal float NextKey, LastStamp, RenderStamp;
        internal Vector2 LastVelocity;
        internal ProjectileContactShape LastShape;
        internal string LastState;
        internal bool Predictable, Projected, Linear;
        internal Material BaseMaterial;
        internal string AppliedMaterial;
        internal int FirstSequence;
        internal bool Resume;
        internal int SegmentEnd, PreviousSample;
        internal bool WasProjected;
        internal Vector3? TerminalPosition;

        internal Transform FrameTransform => Renderer != null ? Renderer.transform : NativeRoot;
        internal float Expires;
        internal float? TerminalTime;
        internal bool TerminalSent;
        internal string LaunchEnemyKey;
        internal int LaunchStateHash;
        internal long LaunchOrder;
        internal float LaunchNormalizedTime;
        internal float LaunchAnimatorSpeed;
        internal bool HitPlayer;
        internal Vector3 HitPosition;
        internal Vector3 LastSentPosition;
        internal int LastSentFrame = -1;
        internal Vector3 VisualOffset;
        internal bool Spent;
        internal bool Visible;
        internal bool Projectile, EnemyEffect;
        internal Animator EffectAnimator;
        internal EnemySpritePlayback EffectClip;
        internal int EffectClipKey;
        internal Projectile Source;
        internal Rigidbody2D PhysicsBody;
        internal ShotMotion Motion;
        internal string Template, LastVisual, LastMaterial;
        internal uint LastTint;
        internal int LastAppearance, LastOrder, LastLayer;
        internal byte LastStage;
        internal float LastRotation;
        internal Vector2 LastScale;
        internal NativeMotion Simulation;
        internal bool Started, MissingVisualLogged;
        internal SpriteRenderer PrefabSprite;
        internal GameObject Supplement;
        internal Weapon Weapon;
        internal Entity Owner;
        internal Hit ClaimHit;
        internal bool AcceptsClaims;
        internal float ClaimDeadline;
        internal bool AllowRetiredContact;
        internal WallStop Wall;
        internal bool OverlappingPlayer;
        internal Vector2? PreviousContactCenter;
        internal Vector2 PreviousBodyCenter;
        internal int LastClaimSample;
        internal int SendSample;
        internal ContactSample[] ContactHistory;
        internal Dictionary<string, int> GuestClaims;
        internal ProjectileContactShape DisplayedCollider;
    }

    private const int ContactHistorySize = 48;

    private struct ContactSample
    {
        internal ProjectileContactShape Shape;
        internal Vector2 Center;
        internal float Time;
    }

    private sealed class Contact
    {
        internal Weapon Weapon;
        internal Entity Owner;
        internal IDamageable Target;
        internal string ShotId;
        internal bool HitLocalPlayer;
        internal Collider2D Obstacle;
        internal Vector3? ValidatedPoint;
        internal Entity DamageBoss;
        internal Vector3 VisualOffset;
    }

    private sealed class LocalMirror
    {
        internal Renderer[] Renderers;
        internal bool[] WasVisible;
        internal Light[] Lights;
        internal bool[] LightsWereVisible;
    }

    private sealed class Impact
    {
        internal string Id;
        internal string Sound;
        internal Vector3 Position;
        internal Entity Owner;
        internal GameObject Explosion;
        internal GameObject CollisionEffect;
        internal List<GameObject> Extras;
        internal Vector3 VisualOffset;
    }

    private sealed class NativeEffect
    {
        internal Enemy Owner;
        internal readonly List<Flight> Visuals = new();
    }

    private sealed class Destruction
    {
        internal Impact Previous;
        internal GameObject Explosion;
        internal bool HadExtras;
        internal bool Suppressed;
    }

#if COOP_DEBUG_TOOLS
    private static readonly HashSet<string> LoggedLaunches = new();
    private static readonly HashSet<string> LoggedStarts = new();
#endif
    private static readonly Dictionary<Component, Flight> Flights = new();
    private static readonly Dictionary<string, Flight> ClaimableFlights = new();
    private static readonly Queue<Flight> RetiredFlights = new();
    private static readonly Dictionary<Component, LocalMirror> LocalMirrors = new();
    private static readonly Dictionary<Projectile, Enemy> ShotOwners = new();
    private static readonly Dictionary<GameObject, NativeEffect> NativeEffects = new();
    private static readonly HashSet<SpriteRenderer> EffectRenderers = new();
    private static readonly List<GameObject> EndedEffects = new();
    private static readonly List<Flight> ImpactEffects = new();
    private static readonly Dictionary<string, Flight> Remote = new();
    private static readonly Dictionary<string, Material> AppearanceMaterials = new();
    private static readonly List<ProjectilePacket> PendingImpacts = new();
    private static readonly List<string> ExpiredRemote = new();
    private static readonly HashSet<string> LoggedEnemyAudioSend = new();
    private static readonly HashSet<string> LoggedEnemyAudioPlay = new();
    private static readonly AccessTools.FieldRef<ProjectileWeapon, Hit> NativeHit =
        AccessTools.FieldRefAccess<ProjectileWeapon, Hit>("weaponHit");
    private static readonly Action<ProjectileWeapon, object, Collider2DParam> NativeEnter =
        AccessTools.MethodDelegate<Action<ProjectileWeapon, object, Collider2DParam>>(
            AccessTools.DeclaredMethod(typeof(ProjectileWeapon), "AttackAreaOnEnter"));
    private static Contact _validatedContact;
    private static Contact _contact;
    private static Impact _impact;
    private static int _nextId;
    private static int _shootDepth;
    private static float _nextImpactFrame;
    private static float _nextAppearanceLookup;

    internal static Entity CurrentOwner => _contact?.Owner;
    internal static bool IsCapturingImpact => _impact != null;
    internal static string CurrentImpactId => _impact?.Id;
    internal static string CurrentImpactSound => _impact?.Sound;

    internal static IEnumerable<ProjectileWeapon> TrackedEnemyProjectiles
    {
        get
        {
            foreach (var component in Flights.Keys)
                if (component is ProjectileWeapon weapon && weapon != null)
                    yield return weapon;
            foreach (var component in LocalMirrors.Keys)
                if (component is ProjectileWeapon weapon && weapon != null && !Flights.ContainsKey(component))
                    yield return weapon;
        }
    }

    internal static Entity GetHitOwner(GameObject source) =>
        source != null ? OwnerOf(source.GetComponentInParent<Projectile>()) ?? GetEffectOwner(source) : null;

    private static bool IsTrackedAuthority(Entity owner) =>
        IsThornOwner(owner, true) || EnemySync.IsAuthoritativeEnemy(owner) || ExpositoWurmSync.IsAuthority(owner) || BurntFaceSync.IsAuthority(owner) ||
        ThreeAnguishesSync.IsAuthorityAttack(owner) || BossChoreographySync.IsAuthority(owner);

    private static bool IsTrackedReplica(Entity owner) =>
        IsThornOwner(owner, false) || EnemySync.IsReplicatedProjectileOwner(owner) || ExpositoWurmSync.IsReplica(owner) || BurntFaceSync.IsReplica(owner) ||
        ThreeAnguishesSync.IsReplicaAttack(owner) || BossChoreographySync.IsReplica(owner);

    internal static Enemy GetEffectOwner(GameObject effect)
    {
        for (Transform node = effect != null ? effect.transform : null; node != null; node = node.parent)
            if (NativeEffects.TryGetValue(node.gameObject, out var found))
                return found.Owner;
        return null;
    }

    internal static void ObserveNativeEffect(Enemy owner, GameObject effect, GameObject prefab,
        bool fastParticles = false, bool immediate = false)
    {
        if (effect == null || NativeEffects.ContainsKey(effect) || NativeEffects.Count >= 128 ||
            effect.GetComponent<BlobShadow>() != null ||
            effect.GetComponentInChildren<ProjectileWeapon>(true) != null ||
            effect.GetComponentInChildren<JarWeapon>(true) != null || HasSpecialWeapon(effect))
            return;
        var native = new NativeEffect { Owner = owner };
        NativeEffects.Add(effect, native);
        PenitentParticleSync.Observe(effect, prefab, enemy: true, immediate: immediate, fast: fastParticles);
        foreach (var renderer in effect.GetComponentsInChildren<SpriteRenderer>(true))
        {
            if (EffectRenderers.Count >= 192)
                break;
            if (renderer.GetComponentInParent<BlobShadow>() != null || !EffectRenderers.Add(renderer))
                continue;
            var flight = new Flight { Renderer = renderer, Id = (++_nextId).ToString(CultureInfo.InvariantCulture) };
            flight.EnemyEffect = true;
            flight.EffectAnimator = renderer.GetComponent<Animator>();
            native.Visuals.Add(flight);
            // Use the actual spawn as Begin; the regular sampler skips this frame.
            if (renderer.enabled && renderer.gameObject.activeInHierarchy && renderer.sprite != null)
                SendFrame(flight);
        }
    }

    internal static void RetireNativeEffect(GameObject effect)
    {
        if (!NativeEffects.TryGetValue(effect, out var native))
            return;
        PenitentParticleSync.Retire(effect);
        foreach (var flight in native.Visuals)
        {
            EndVisual(flight);
            EffectRenderers.Remove(flight.Renderer);
        }
        NativeEffects.Remove(effect);
    }

    internal static Entity OwnerOf(Projectile projectile) => projectile != null
        ? ShotOwners.TryGetValue(projectile, out var owner) ? owner : projectile.owner
        : null;

    internal static Entity OwnerOf(ProjectileWeapon weapon)
    {
        var projectile = weapon.GetComponentInParent<Projectile>();
        if (projectile != null && ShotOwners.TryGetValue(projectile, out var registered))
            return registered;
        var source = weapon.AttackingEntity;
        var enemy = source != null ? source.GetComponentInParent<Enemy>() : null;
        return enemy != null ? enemy : OwnerOf(projectile);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(JarThrowerAnimator), "ThrowJar")]
    private static bool CanThrowJar(JarThrowerAnimator __instance) =>
        !EnemySync.IsReplicatedProjectileOwner(__instance.JarThrower);

    [HarmonyPatch]
    private static class NativeLaunch
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            foreach (var type in new[] { typeof(BossStraightProjectileAttack), typeof(BossCurvedProjectileAttack) })
                foreach (var method in AccessTools.GetDeclaredMethods(type))
                    if (method.Name == "Shoot" && typeof(Projectile).IsAssignableFrom(method.ReturnType))
                        yield return method;
        }

        private static void Prefix() => _shootDepth++;

        private static void Postfix(Component __instance, Projectile __result)
        {
            // Straight-projectile overloads reposition or rotate the result after the inner Shoot.
            if (_shootDepth != 1 || __result == null)
                return;
            Enemy enemy = (Enemy)ExpositoWurmSync.AttackOwner(__instance) ?? (Enemy)BurntFaceSync.AttackOwner(__instance) ??
                PontiffEffects.AttackOwner(__instance) ?? EnemyNativeEffects.FindOwner(__instance) ?? CrisantaSync.AttackOwner(__instance);
            ObserveBossProjectile(enemy, __result);
        }

        private static void Finalizer() => _shootDepth--;
    }

    [HarmonyPatch]
    private static class NativeSplineLaunch
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            foreach (var method in AccessTools.GetDeclaredMethods(typeof(Gameplay.GameControllers.Bosses.Quirce.Attack.BossSplineFollowingProjectileAttack)))
                if (method.Name == "Shoot" && method.ReturnType == typeof(void))
                    yield return method;
        }

        private static void Prefix() => _shootDepth++;

        private static void Postfix(Gameplay.GameControllers.Bosses.Quirce.Attack.BossSplineFollowingProjectileAttack __instance)
        {
            if (_shootDepth == 1)
                ObserveBossProjectile(EnemyNativeEffects.FindOwner(__instance), __instance.GetCurrentProjectile());
        }

        private static void Finalizer() => _shootDepth--;
    }

    internal static void ObserveBossProjectile(Enemy owner, Projectile shot)
    {
        if (shot == null || (!IsTrackedAuthority(owner) && !IsTrackedReplica(owner)))
            return;
        ShotOwners[shot] = owner;
        var weapon = shot.GetComponentInChildren<ProjectileWeapon>(true);
        if (weapon != null)
            ObserveFlight(weapon, destroyed: false);
        else
        {
            var jar = shot.GetComponentInChildren<JarWeapon>(true);
            if (jar != null)
                ObserveFlight(jar, shot.SpriteRenderer ?? jar.GetComponentInChildren<SpriteRenderer>(true),
                    owner, sendInitial: true);
            else if (shot.GetComponentInChildren<Weapon>(true) is Weapon special && AreaOf(special) != null)
                ObserveFlight(special, shot.SpriteRenderer ?? special.GetComponentInChildren<SpriteRenderer>(true),
                    owner, sendInitial: true);
        }
    }

    internal static void SendProjectileTrail(Projectile projectile, SpriteRenderer sprite, float alpha, float fade)
    {
        var weapon = projectile.GetComponentInChildren<ProjectileWeapon>(true);
        SendWeaponTrail(weapon, sprite, alpha, fade);
    }

    private static void SendWeaponTrail(Weapon weapon, SpriteRenderer sprite, float alpha, float fade)
    {
        if (weapon == null || !Flights.TryGetValue(weapon, out var flight) || !flight.Visible || flight.TerminalSent)
            return;

        string sample = PenitentSkillVisualSync.BuildWorldTrail(sprite, alpha, fade, 0);
        if (!string.IsNullOrEmpty(sample))
            SendPacket(new ProjectilePacket { Kind = ShotKind.Trail, Id = flight.Id, Extra = sample });
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(BossBoomerangProjectileAttack), "SetProjectileWeaponDamage", new[] { typeof(Projectile), typeof(int) })]
    private static void ObserveWurmBoomerang(BossBoomerangProjectileAttack __instance, Projectile __0)
    {
        var owner = ExpositoWurmSync.AttackOwner(__instance);
        if (owner == null || __0 == null || (!IsTrackedAuthority(owner) && !IsTrackedReplica(owner)))
            return;
        var blade = __0.GetComponentInChildren<BoomerangBlade>(true);
        if (blade == null)
            return;
        EndFlight(blade);
        RestoreMirror(blade);
        ShotOwners[__0] = owner;
        ObserveFlight(blade, __0.SpriteRenderer ?? blade.GetComponentInChildren<SpriteRenderer>(true),
            owner, sendInitial: true);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(BoomerangBlade), nameof(BoomerangBlade.Attack))]
    private static bool BlockReplicaBoomerang(BoomerangBlade __instance) =>
        !ExpositoWurmSync.IsReplica(GetHitOwner(__instance.gameObject));

    [HarmonyPatch]
    private static class NativeFlight
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(ProjectileWeapon), "SetOwner");
            yield return AccessTools.Method(typeof(ProjectileWeapon), "OnUpdate");
        }

        private static void Postfix(ProjectileWeapon __instance, bool ____destroyed)
        {
            if (_shootDepth == 0)
                ObserveFlight(__instance, ____destroyed);
        }
    }

    private static void ObserveFlight(ProjectileWeapon weapon, bool destroyed)
    {
        if (!EnemySync.IsRoomSyncActive || destroyed)
            return;
        ObserveFlight(weapon, weapon.SpriteRenderer, OwnerOf(weapon), sendInitial: true);
    }

    private static void ObserveFlight(Component weapon, SpriteRenderer sprite, Entity owner, bool sendInitial = false)
    {
        if (IsTrackedAuthority(owner))
        {
            if (!Flights.ContainsKey(weapon))
            {
                var root = sprite == null ? ProjectileVisualPrefab.Root(weapon) : null;
                if (root != null && !ProjectileVisualPrefab.HasVisual(root))
                    return;
                var flight = new Flight
                {
                    Id = (++_nextId).ToString(CultureInfo.InvariantCulture),
                    Renderer = sprite,
                    NativeRoot = root,
                    NativeVisualKey = root != null ? ProjectileVisualPrefab.Key(weapon, root) : null,
                    Projectile = true,
                    Weapon = weapon as Weapon,
                    Linear = weapon.GetComponentInParent<Projectile>()?.GetType() == typeof(StraightProjectile),
                    Owner = owner
                };
                ConfigureMotion(flight);
                CaptureLaunchAnimation(flight, owner);
                Flights.Add(weapon, flight);
                if (sendInitial)
                    SendFrame(flight);
            }
        }
        else if (!IsTrackedReplica(owner))
            RestoreMirror(weapon);
        else
        {
            if (!LocalMirrors.TryGetValue(weapon, out var mirror))
            {
                var root = sprite == null ? ProjectileVisualPrefab.Root(weapon) : null;
                Renderer[] renderers = root != null ? root.GetComponentsInChildren<Renderer>(true)
                    : weapon.GetComponentsInChildren<SpriteRenderer>(true);
                var lights = root != null ? root.GetComponentsInChildren<Light>(true) : null;
                if (root != null && renderers.Length == 0 && lights.Length == 0)
                    return;
                mirror = new LocalMirror
                {
                    Renderers = renderers, WasVisible = new bool[renderers.Length],
                    Lights = lights, LightsWereVisible = lights != null ? new bool[lights.Length] : null
                };
                for (int i = 0; i < renderers.Length; i++)
                    mirror.WasVisible[i] = renderers[i].enabled;
                if (lights != null)
                    for (int i = 0; i < lights.Length; i++)
                        mirror.LightsWereVisible[i] = lights[i].enabled;
                LocalMirrors.Add(weapon, mirror);
            }
            foreach (var renderer in mirror.Renderers)
                if (renderer != null && renderer.enabled)
                    renderer.enabled = false;
            if (mirror.Lights != null)
                foreach (var light in mirror.Lights)
                    if (light != null && light.enabled)
                        light.enabled = false;
        }
    }

    private static void CaptureLaunchAnimation(Flight flight, Entity owner)
    {
        if (owner is not Enemy enemy || !EnemySync.TryGetEnemyKey(enemy, out string key))
            return;
        var animator = enemy.Animator;
        if (animator == null || !animator.isActiveAndEnabled || animator.runtimeAnimatorController == null ||
            animator.layerCount == 0)
            return;
        var state = animator.GetCurrentAnimatorStateInfo(0);
        float speed = animator.speed;
        if (state.fullPathHash == 0 || float.IsNaN(state.normalizedTime) || float.IsInfinity(state.normalizedTime) ||
            float.IsNaN(speed) || float.IsInfinity(speed))
            return;
        flight.LaunchEnemyKey = key;
        flight.LaunchStateHash = state.fullPathHash;
        flight.LaunchNormalizedTime = state.normalizedTime;
        flight.LaunchAnimatorSpeed = speed;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(ProjectileWeapon), "OnObjectReuse")]
    private static void ResetPooledFlight(ProjectileWeapon __instance) => ResetPooledFlight((Component)__instance);

    [HarmonyPrefix]
    [HarmonyPatch(typeof(JarWeapon), "OnObjectReuse")]
    private static void ResetPooledJar(JarWeapon __instance) => ResetPooledFlight(__instance);

    [HarmonyPrefix]
    [HarmonyPatch(typeof(BoomerangBlade), "OnObjectReuse")]
    private static void ResetPooledBoomerang(BoomerangBlade __instance) => ResetPooledFlight(__instance);

    private static void ResetPooledFlight(Component weapon)
    {
        var projectile = weapon.GetComponentInParent<Projectile>();
        if (projectile != null)
            ShotOwners.Remove(projectile);
        RestoreMirror(weapon);
        EndFlight(weapon);
    }

    [HarmonyPatch(typeof(JarWeapon), "OnEnter")]
    private static class JarContact
    {
        private static bool Prefix(JarWeapon __instance, Collider2DParam __1, Hit ____jarImpactHit, out Contact __state)
        {
            __state = _contact;
            _contact = null;
            var owner = GetHitOwner(__instance.gameObject);
            if (IsTrackedReplica(owner))
                return false;
            if (!IsTrackedAuthority(owner) || !Flights.TryGetValue(__instance, out var flight))
                return true;

            var collider = __1?.Collider2DArg;
            if (collider == null)
                return true;
            var guest = collider.GetComponentInParent<OtherPlayerScript>();
            var local = collider.GetComponentInParent<Penitent>();
            IDamageable target = guest != null ? guest : local;
            if (target == null)
                return true;
            if (guest != null && flight.AcceptsClaims) return false;
            if (flight.Spent || (guest != null && guest.IsDead) || (local != null && local.Dead))
                return false;

            flight.Spent = true;
            MarkPlayerContact(flight, collider, __instance.transform.position);
            _contact = new Contact { Weapon = __instance, Owner = owner, Target = target, ShotId = flight.Id };
            if (guest != null)
            {
                // RemotePenitentTag keeps JarWeapon.OnEnter on the crash-only branch.
                Entity boss = BossChoreographySync.DamageOwner(owner, __instance.gameObject);
                if (Main.Multiplayer.BossSyncManager.IsCurrentBoss(boss))
                    Main.Multiplayer.BossSyncManager.SendBossPlayerDamage(guest.PlayerName, boss, ____jarImpactHit);
                else
                    EnemySync.RelayPlayerHit(guest.PlayerName, owner, ____jarImpactHit);
                // The non-Penitent path plays the crash without applying damage again.
            }
            return true;
        }

        private static void Finalizer(Contact __state) => _contact = __state;
    }

    [HarmonyPatch]
    private static class ProjectileContact
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(ProjectileWeapon), "AttackAreaOnEnter");
            yield return AccessTools.Method(typeof(ProjectileWeapon), "AttackArea_OnStay");
        }

        private static bool Prefix(ProjectileWeapon __instance, Collider2DParam __1, bool ____destroyed, out Contact __state) =>
            BeginContact(__instance, __1, ____destroyed, out __state);

        private static void Postfix(ProjectileWeapon __instance, bool ____destroyed)
        {
            if (_contact?.Weapon == __instance && _contact.HitLocalPlayer && !____destroyed)
                __instance.ForceDestroy();
        }

        private static void Finalizer(Contact __state) => _contact = __state;
    }

    [HarmonyPatch(typeof(Penitent), nameof(Penitent.Damage))]
    private static class LocalProjectileImpact
    {
        private static void Prefix(Penitent __instance, out float? __state)
        {
            __state = null;
            if (_contact == null || __instance != Core.Logic?.Penitent)
                return;

            bool targetedLocalPlayer = ReferenceEquals(_contact.Target, __instance);
            if (_contact.Target != null && !targetedLocalPlayer)
                return;

            // The native attack can find the Penitent in its overlap query even when
            // a different collider triggered the call. Check the actual damage layer.
            var damageCollider = __instance.DamageArea?.DamageAreaCollider;
            if (targetedLocalPlayer || (_contact.Weapon is ProjectileWeapon shot && damageCollider != null &&
                StopsOnContact(shot, damageCollider.gameObject.layer)))
                __state = __instance.CurrentLife;
        }

        private static void Postfix(Penitent __instance, float? __state)
        {
            if (_contact != null && __state.HasValue && __instance.CurrentLife < __state.Value)
                _contact.HitLocalPlayer = true;
        }
    }

    [HarmonyPatch(typeof(PenitentDamageArea), nameof(PenitentDamageArea.TakeDamage))]
    private static class NativeProjectileDamage
    {
        private static void Prefix(PenitentDamageArea __instance, Hit __0, out ProjectileWeapon __state)
        {
            __state = null;
            var player = Core.Logic?.Penitent;
            if (_contact != null || !EnemySync.IsRoomSyncActive || player == null || player.Dead ||
                __instance != player.DamageArea || __0.AttackingEntity == null)
                return;

            var body = __instance.DamageAreaCollider;
            if (body == null)
                return;
            var direct = __0.AttackingEntity.GetComponentInParent<ProjectileWeapon>();
            if (direct != null && IsTrackedAuthority(OwnerOf(direct)) &&
                StopsOnContact(direct, body.gameObject.layer))
            {
                ObserveFlight(direct, destroyed: false);
                if (Flights.TryGetValue(direct, out var directFlight))
                {
                    MarkPlayerContact(directFlight, body, direct.transform.position);
                    __state = direct;
                }
                return;
            }

            foreach (var projectile in Flights.Keys)
            {
                if (projectile is not ProjectileWeapon weapon || weapon == null || !weapon.isActiveAndEnabled ||
                    !StopsOnContact(weapon, body.gameObject.layer) ||
                    weapon.AttackArea?.WeaponCollider == null || !weapon.AttackArea.WeaponCollider.bounds.Intersects(body.bounds))
                    continue;
                Hit native = NativeHit(weapon);
                if (native.AttackingEntity != __0.AttackingEntity || native.DamageType != __0.DamageType ||
                    native.HitSoundId != __0.HitSoundId || native.DamageAmount != __0.DamageAmount)
                    continue;
                if (__state != null)
                {
                    __state = null;
                    return;
                }
                __state = weapon;
            }

            if (__state != null && Flights.TryGetValue(__state, out var matchedFlight))
                MarkPlayerContact(matchedFlight, body, __state.transform.position);
        }

        private static void Postfix(ProjectileWeapon __state, bool __runOriginal)
        {
            if (__runOriginal && __state != null && Flights.ContainsKey(__state))
                __state.ForceDestroy();
        }
    }

    private static bool BeginContact(ProjectileWeapon weapon, Collider2DParam collision, bool destroyed, out Contact previous)
    {
        previous = _contact;
        _contact = null;
        if (_validatedContact?.Weapon == weapon && !destroyed)
        {
            _contact = _validatedContact;
            return true;
        }
        if (!EnemySync.IsRoomSyncActive || destroyed)
            return true;

        var owner = OwnerOf(weapon);
        if (IsTrackedReplica(owner))
            return false;
        if (!IsTrackedAuthority(owner))
            return true;

        ObserveFlight(weapon, destroyed);
        var collider = collision?.Collider2DArg;
        IDamageable target = null;
        if (collider != null)
        {
            target = collider.GetComponentInParent<OtherPlayerScript>();
            if (target == null)
                target = collider.GetComponentInParent<Penitent>();
        }
        int layer = collider != null ? collider.gameObject.layer : 0;
        if (target != null && !StopsOnContact(weapon, layer))
            target = null;
        Flights.TryGetValue(weapon, out var flight);
        if (flight?.AcceptsClaims == true && collider != null && collider.GetComponentInParent<OtherPlayerScript>() != null)
            return false;

        bool firstRemoteContact = target is OtherPlayerScript && flight != null && !flight.HitPlayer;
        if (target != null && flight != null)
            MarkPlayerContact(flight, collider, weapon.transform.position);
#if COOP_DEBUG_TOOLS
        if (firstRemoteContact && flight != null && target is OtherPlayerScript remote && collider != null)
        {
            Bounds bounds = collider.bounds;
            Vector3 rootPosition = remote.transform.position;
            Vector3 presentationPosition = remote.GetPosition();
            ModLog.Info($"[CoopDiag][Projectile contact] authority shot={flight.Id} player={remote.PlayerName} " +
                $"time={Time.unscaledTime:F3} animationHash={remote.CurrentAnimationHash} projectile={weapon.transform.position} " +
                $"lastSent={flight.LastSentPosition} root={rootPosition} displayed={presentationPosition} " +
                $"presentationOffset={presentationPosition - rootPosition} bounds={bounds.center}/{bounds.size} contact={flight.HitPosition}");
        }
#endif
        _contact = new Contact { Weapon = weapon, Owner = owner, Target = target, ShotId = flight?.Id,
            Obstacle = target == null && collider != null && !collider.isTrigger ? collider : null };
        return true;
    }

    private static void MarkPlayerContact(Flight flight, Collider2D collider, Vector3 origin)
    {
        if (flight == null || collider == null)
            return;

        Vector3 point = collider.bounds.ClosestPoint(origin);
        if (flight.Visible)
        {
            Vector3 previous = flight.LastSentPosition;
            previous.z = collider.bounds.center.z;
            Vector3 approach = new Vector3(origin.x - previous.x, origin.y - previous.y, 0f);
            float distance = approach.magnitude;
            if (distance > 0.001f && !collider.bounds.Contains(previous) &&
                collider.bounds.IntersectRay(new Ray(previous, approach / distance), out float entry) && entry <= distance)
                point = previous + approach / distance * entry;
        }
        if (float.IsNaN(point.x) || float.IsInfinity(point.x) ||
            float.IsNaN(point.y) || float.IsInfinity(point.y))
            point = origin;

        flight.HitPlayer = true;
        flight.HitPosition = new Vector3(point.x, point.y, origin.z);
    }

    private static bool StopsOnContact(ProjectileWeapon weapon, int layer) =>
        weapon.destroyOnHit && !weapon.multiHit && (weapon.pierceLayers.value & (1 << layer)) == 0;

    [HarmonyPrefix]
    [HarmonyPatch(typeof(Weapon), "AttackDamageableEntities")]
    private static void HitFirstPlayer(Weapon __instance, List<IDamageable> ___DamageableEntities)
    {
        if (_contact?.Weapon == __instance && _contact.ValidatedPoint.HasValue && ___DamageableEntities != null)
        {
            ___DamageableEntities.Clear();
            ___DamageableEntities.Add(_contact.Target);
            return;
        }

        // Native overlap queries also run when the callback was triggered by a wall or the executor.
        if (Flights.TryGetValue(__instance, out var shot) && shot.AcceptsClaims)
            ___DamageableEntities?.RemoveAll(target => target is OtherPlayerScript);

        var contact = _contact;
        if (contact?.Weapon != __instance || contact.Target == null || ___DamageableEntities?.Contains(contact.Target) != true)
            return;

        // Preserve the native target checks and consume single-hit projectiles on the first player contact.
        for (int i = ___DamageableEntities.Count - 1; i >= 0; i--)
        {
            var target = ___DamageableEntities[i];
            if (target != contact.Target && (target is Penitent || target is OtherPlayerScript))
                ___DamageableEntities.RemoveAt(i);
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(ProjectileWeapon), "BulletDestruction")]
    private static void BeginImpact(ProjectileWeapon __instance, ref GameObject ___explosion,
        ref bool ___hasAdditionalExplosions, List<GameObject> ___additionalExplosions,
        string ___explosionSound, out Destruction __state)
    {
        __state = new Destruction { Previous = _impact };
        _impact = null;
        if (Flights.TryGetValue(__instance, out var shot))
        {
            if (!shot.Visible)
                SendFrame(shot);
            var visual = shot.FrameTransform;
            Vector3? validatedPoint = _contact?.Weapon == __instance ? _contact.ValidatedPoint : null;
            if (validatedPoint.HasValue)
            {
                shot.HitPlayer = true;
                shot.HitPosition = validatedPoint.Value;
            }
            Vector3 terminal = shot.HitPlayer ? shot.HitPosition :
                (visual != null ? visual.position : __instance.transform.position);
            if (!shot.HitPlayer && !shot.TerminalSent && _contact?.Weapon == __instance &&
                !_contact.HitLocalPlayer && _contact.Obstacle != null && visual != null)
                CaptureWallStop(shot, __instance, _contact.Obstacle, ref terminal);
            SendTerminal(shot, terminal);
            _impact = new Impact
            {
                Id = shot.Id,
                Owner = shot.Owner,
                Position = shot.HitPlayer ? shot.HitPosition : __instance.transform.position,
                Sound = ___explosion != null ? ___explosionSound : null,
                Explosion = ___explosion,
                CollisionEffect = __instance.GetComponentInParent<ParriableProjectile>()?.spawnOnCollision,
                Extras = ___hasAdditionalExplosions ? ___additionalExplosions : null,
                VisualOffset = validatedPoint.HasValue ? _contact.VisualOffset : Vector3.zero
            };
        }
        else if (LocalMirrors.ContainsKey(__instance))
        {
            __state.Suppressed = true;
            __state.Explosion = ___explosion;
            __state.HadExtras = ___hasAdditionalExplosions;
            ___explosion = null;
            ___hasAdditionalExplosions = false;
        }
    }

    [HarmonyFinalizer]
    [HarmonyPatch(typeof(ProjectileWeapon), "BulletDestruction")]
    private static void EndImpact(ProjectileWeapon __instance, ref GameObject ___explosion,
        ref bool ___hasAdditionalExplosions, Destruction __state)
    {
        if (__state == null)
            return;
        if (_impact != null && !string.IsNullOrEmpty(_impact.Sound))
            SendImpactSound(_impact.Id, _impact.Sound, _impact.Position);
        _impact = __state.Previous;
        if (__state.Suppressed)
        {
            ___explosion = __state.Explosion;
            ___hasAdditionalExplosions = __state.HadExtras;
        }
        RestoreMirror(__instance);
        EndFlight(__instance);
    }

    internal static void SendImpactSound(string id, string sound, Vector3 point) =>
        SendPacket(new ProjectilePacket { Kind = ShotKind.ImpactSound, Id = id, Extra = sound,
            X = point.x, Y = point.y, Z = point.z });

    internal static void SendImpactParticle(string id, string sample) =>
        SendPacket(new ProjectilePacket { Kind = ShotKind.ImpactParticle, Id = id, Extra = sample });

    [HarmonyPatch]
    private static class ProjectileImpactVisual
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(ProjectileWeapon), "CreateOnHitEffect");
            yield return AccessTools.Method(typeof(ProjectileWeapon), "CreateOnDamageEffect");
        }

        private static bool Prefix(ProjectileWeapon __instance, GameObject ___onHitEffect,
            GameObject ___onDamageEffect, System.Reflection.MethodBase __originalMethod, out Impact __state)
        {
            __state = _impact;
            if (LocalMirrors.ContainsKey(__instance))
                return false;
            Flights.TryGetValue(__instance, out var flight);
            string id = flight?.Id;
            if (id == null && _contact?.Weapon == __instance)
                id = _contact.ShotId;
            if (id != null)
                _impact = new Impact
                {
                    Id = id,
                    Owner = flight?.Owner ?? _contact?.Owner,
                    Explosion = __originalMethod.Name == "CreateOnHitEffect" ? ___onHitEffect : ___onDamageEffect,
                    VisualOffset = _contact?.Weapon == __instance ? _contact.VisualOffset : Vector3.zero
                };
            return true;
        }

        private static void Finalizer(Impact __state) => _impact = __state;
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(PoolManager), "ReuseObject", new[] { typeof(GameObject), typeof(Vector3), typeof(Quaternion), typeof(bool), typeof(int) })]
    private static void ObserveImpactEffect(GameObject __0, PoolManager.ObjectInstance __result)
    {
        if (_impact == null || __result == null ||
            (_impact.Explosion != __0 && _impact.CollisionEffect != __0 && _impact.Extras?.Contains(__0) != true))
            return;
        var effectObject = __result.GameObject;
        if (effectObject == null)
            return;
        PenitentParticleSync.Observe(effectObject, __0, enemy: true, immediate: true, fast: true, impactShot: _impact.Id,
            visualOffset: _impact.VisualOffset);
        foreach (var renderer in effectObject.GetComponentsInChildren<SpriteRenderer>(true))
        {
            var effect = new Flight
            {
                Id = _impact.Id + "fx" + (++_nextId).ToString(CultureInfo.InvariantCulture),
                Renderer = renderer,
                Owner = _impact.Owner,
                VisualOffset = _impact.VisualOffset,
                Expires = Time.unscaledTime + 1.5f
            };
            SendFrame(effect);
            ImpactEffects.Add(effect);
        }
    }

    internal static void SendFrames()
    {
        while (RetiredFlights.Count != 0 && RetiredFlights.Peek().ClaimDeadline <= Time.unscaledTime)
            ClaimableFlights.Remove(RetiredFlights.Dequeue().Id);

        foreach (var shot in new List<KeyValuePair<Component, Flight>>(Flights))
        {
            if (shot.Key == null || !shot.Key.gameObject.activeInHierarchy)
                EndFlight(shot.Key);
            else
                SendFrame(shot.Value);
        }
    }

    internal static void SendNativeEffectFrames()
    {
        foreach (var entry in NativeEffects)
        {
            if (entry.Key == null || !entry.Key.activeInHierarchy)
                EndedEffects.Add(entry.Key);
            else
            {
                var visuals = entry.Value.Visuals;
                for (int i = visuals.Count - 1; i >= 0; i--)
                {
                    var flight = visuals[i];
                    if (flight.Renderer == null || !flight.Renderer.gameObject.activeInHierarchy ||
                        !flight.Renderer.enabled || flight.Renderer.sprite == null)
                    {
                        EndVisual(flight);
                    }
                    else
                        SendFrame(flight);
                }
            }
        }
        foreach (var effect in EndedEffects)
            RetireNativeEffect(effect);
        EndedEffects.Clear();
    }

    internal static void SendImpactFrames()
    {
        if (Time.unscaledTime < _nextImpactFrame)
            return;
        _nextImpactFrame = Time.unscaledTime + 1f / 30f;

        for (int i = ImpactEffects.Count - 1; i >= 0; i--)
        {
            var effect = ImpactEffects[i];
            if (effect.Renderer == null || Time.unscaledTime >= effect.Expires)
            {
                EndVisual(effect);
                ImpactEffects.RemoveAt(i);
            }
            else if (!effect.Renderer.gameObject.activeInHierarchy || !effect.Renderer.enabled || effect.Renderer.sprite == null)
                EndVisual(effect);
            else
                SendFrame(effect);
        }
    }

    private static void SendFrame(Flight flight, Vector3? wallPosition = null)
    {
        if (flight.TerminalSent || (!wallPosition.HasValue && flight.LastSentFrame == Time.frameCount))
            return;
        var renderer = flight.Renderer;
        var sprite = renderer != null && (renderer.enabled || flight.Projectile) ? renderer.sprite : null;
        Transform transform = flight.FrameTransform;
        if (transform == null) return;
        if (sprite == null && flight.NativeVisualKey == null)
        {
            // Particle-only prefabs can still have an empty SpriteRenderer.
            // Keep the same anchor for the entire flight once Begin was sent.
            if (flight.Visible || !flight.Projectile || flight.Weapon == null || flight.VisualState == null) return;
            flight.NativeRoot = ProjectileVisualPrefab.Root(flight.Weapon);
            flight.NativeVisualKey = flight.Template;
            flight.Renderer = null;
            renderer = null;
            transform = flight.NativeRoot;
        }

        Vector3 p = transform.position + flight.VisualOffset, scale = transform.lossyScale;
        float now = Time.unscaledTime, dt = now - flight.LastStamp;
        bool begin = !flight.Visible;
        ProjectileContactShape shape = default;
        bool sampled = TrySampleCollider(flight, p, out shape);
        // Preserve the native collider offset when clipping the sprite to the solid.
        if (wallPosition.HasValue) p = wallPosition.Value;
        Vector2 velocity = !wallPosition.HasValue && !begin && dt > 0.001f && dt < 0.15f
            ? (Vector2)(p - flight.LastSentPosition) / dt : Vector2.zero;
        bool stable = flight.Linear && !begin && dt > 0.001f && dt < 0.1f &&
            velocity.sqrMagnitude > 0.01f && velocity.sqrMagnitude < 6400f &&
            (velocity - flight.LastVelocity).sqrMagnitude < 0.0025f * velocity.sqrMagnitude;
        bool sendShape = flight.AcceptsClaims || sampled;
        shape.Sample = flight.SendSample + 1;
        if (flight.NativeRoot != null) flight.VisualState ??= new ProjectileVisualState(flight.NativeRoot);
        string state = flight.VisualState?.Capture() ?? flight.LastState ?? "";
        bool key = wallPosition.HasValue || now >= flight.NextKey || !shape.Compatible(flight.LastShape) ||
            (flight.Linear && stable != flight.Predictable) || state != flight.LastState;
        var packet = new ProjectilePacket
        {
            Kind = begin ? ShotKind.Begin : key ? ShotKind.Key : ShotKind.Frame,
            Id = flight.Id, Sequence = shape.Sample, X = p.x, Y = p.y, Z = p.z,
            Rotation = transform.eulerAngles.z, ScaleX = scale.x, ScaleY = scale.y,
            Vx = velocity.x, Vy = velocity.y,
            Flags = (byte)((renderer != null && renderer.flipX ? 1 : 0) |
                (renderer != null && renderer.flipY ? 2 : 0) | (renderer != null && !renderer.enabled ? 4 : 0) |
                (sprite == null ? 8 : 0) | (stable ? 16 : 0) | (flight.Projectile ? 32 : 0) |
                (wallPosition.HasValue ? WallSample : 0) | (flight.EnemyEffect ? ProjectilePacket.EnemyEffectFlag : 0)),
            Layer = renderer != null ? renderer.sortingLayerID : 0,
            Order = renderer != null ? renderer.sortingOrder : 0,
            Visual = sprite != null ? sprite.name : flight.NativeVisualKey,
            State = state, Shape = sendShape ? shape.Encode() : null,
            Launcher = flight.LaunchEnemyKey ?? "", Animation = flight.LaunchStateHash,
            Phase = flight.LaunchNormalizedTime, Speed = flight.LaunchAnimatorSpeed
        };
        if (renderer != null)
        {
            Color32 tint = renderer.color;
            packet.Tint = (uint)(tint.r | tint.g << 8 | tint.b << 16 | tint.a << 24);
            var material = renderer.sharedMaterial;
            string name = material != null ? material.name : "";
            const string suffix = " (Instance)";
            packet.Material = name.EndsWith(suffix, StringComparison.Ordinal) ?
                name.Substring(0, name.Length - suffix.Length) : name;
        }
        if (flight.EnemyEffect)
        {
            var animator = flight.EffectAnimator;
            if (animator != null && animator.isActiveAndEnabled && animator.runtimeAnimatorController != null &&
                animator.layerCount == 1)
            {
                var animation = animator.GetCurrentAnimatorStateInfo(0);
                if (!float.IsNaN(animation.normalizedTime) && !float.IsInfinity(animation.normalizedTime))
                {
                    packet.Animation = EnemySpritePlayback.Capture(animator, animation, out packet.Speed);
                    packet.Phase = animation.normalizedTime;
                }
            }
        }
        DescribeMotion(flight, packet);
        if (packet.Kind == ShotKind.Frame && NeedsMotionEvent(flight, packet))
            packet.Kind = ShotKind.Key;
        // Only decorative VFX use this filter. Never suppress the launch,
        // a changed sprite/transform, a reliable key or any projectile contact.
        if (flight.EnemyEffect && packet.Kind == ShotKind.Frame && dt > 0f && dt < 0.065f &&
            packet.Animation == flight.EffectClipKey && packet.Visual == flight.LastVisual &&
            packet.Tint == flight.LastTint && (packet.Flags & 15) == flight.LastAppearance &&
            packet.Material == flight.LastMaterial && packet.Order == flight.LastOrder &&
            packet.Layer == flight.LastLayer && p == flight.LastSentPosition &&
            Mathf.Abs(Mathf.DeltaAngle(packet.Rotation, flight.LastRotation)) < 0.01f &&
            new Vector2(packet.ScaleX, packet.ScaleY) == flight.LastScale)
            return;
        if (CanSkipCorrection(flight, packet, shape, dt)) return;
        if (!SendPacket(packet)) return;
#if COOP_DEBUG_TOOLS
        if (begin && flight.Projectile && LoggedLaunches.Add(packet.Template))
            ModLog.Info($"[CoopProjectile] launch id={flight.Id} owner={flight.Owner?.name} weapon={flight.Weapon?.GetType().Name} motion={packet.Motion} prefab={packet.Template} sprite={packet.Visual} shape={shape.Enabled}");
#endif
        flight.EffectClipKey = packet.Animation;
        flight.LastStage = packet.Stage;
        flight.LastRotation = packet.Rotation;
        flight.LastScale = new Vector2(packet.ScaleX, packet.ScaleY);
        flight.LastVisual = packet.Visual;
        flight.LastTint = packet.Tint;
        flight.LastAppearance = packet.Flags & 15;
        flight.LastOrder = packet.Order;
        flight.LastLayer = packet.Layer;
        flight.LastMaterial = packet.Material;
        if (!flight.AcceptsClaims && sampled)
        {
            flight.AcceptsClaims = true;
            ClaimableFlights[flight.Id] = flight;
        }
        if (sendShape)
        {
            Hit hit = flight.Weapon != null ? FlightHit(flight.Weapon) : default;
            if (hit.DamageAmount > 0f && !float.IsInfinity(hit.DamageAmount))
                flight.ClaimHit = hit;
            flight.ContactHistory ??= new ContactSample[ContactHistorySize];
            flight.ContactHistory[shape.Sample % ContactHistorySize] = new ContactSample
            {
                Shape = shape, Center = (Vector2)p + shape.Offset, Time = now
            };
        }
        if (packet.Kind != ShotKind.Frame) flight.NextKey = now + 0.2f;
        flight.LastState = state;
        flight.LastShape = shape;
        flight.LastStamp = now;
        flight.Predictable = stable;
        flight.LastVelocity = new Vector2(packet.Vx, packet.Vy);
        flight.SendSample = shape.Sample;
        flight.LastSentFrame = Time.frameCount;
        flight.LastSentPosition = p;
        flight.Visible = true;
    }

    private static bool TrySampleCollider(Flight flight, Vector3 spritePosition, out ProjectileContactShape shot)
    {
        shot = default;
        var weapon = flight.Weapon;
        if (weapon == null || flight.Spent)
            return false;

        var area = AreaOf(weapon);
        var mine = weapon as Gameplay.GameControllers.Bosses.HighWills.Attack.RangedMine;
        var collider = mine != null ? mine.Collider : area?.WeaponCollider;
        var body = Core.Logic?.Penitent?.DamageArea?.DamageAreaCollider;
        if (collider == null || body == null || !ProjectileContactShape.TrySample(collider, spritePosition, out shot))
            return false;

        int layer = body.gameObject.layer;
        shot.Enabled &= collider.enabled && collider.gameObject.activeInHierarchy &&
            (mine != null || (area.enemyLayerMask.value & (1 << layer)) != 0);
        return true;
    }

    private static void EndVisual(Flight flight)
    {
        if (flight.Visible)
            SendPacket(new ProjectilePacket { Kind = ShotKind.End, Id = flight.Id, Sequence = ++flight.SendSample });
        flight.Visible = false;
    }

    private static string ImpactParent(string id)
    {
        int separator = id.IndexOf("fx", StringComparison.Ordinal);
        return separator > 0 ? id.Substring(0, separator) : null;
    }

    internal static bool ReceiveSound(string sender, string[] parts)
    {
        if (parts == null || parts.Length < 2 || parts[1] != "shot-sound")
            return false;
        if (parts.Length != 8 ||
            !InteractableSoundSync.TryNumber(parts[2], out float x) ||
            !InteractableSoundSync.TryNumber(parts[3], out float y) ||
            !InteractableSoundSync.TryNumber(parts[4], out float z) ||
            !InteractableSoundSync.TryNumber(parts[7], out float delay) || delay < 0f || delay > 5f)
            return true;

        string sound = Decode(parts[5]);
        if (string.IsNullOrEmpty(sound))
            return true;

        var position = new Vector3(x, y, z);
        bool path = parts[6] == "1";
        if (delay > 0f)
            Main.Instance.StartCoroutine(PlaySoundAfterDelay(sender, sound, position, path, delay, EnemyLoopAudioSync.RoomEpoch));
        else
            PlaySound(sender, sound, position, path);
        return true;
    }

    private static void TryClaimContact(Flight flight, Collider2D body)
    {
        var shape = flight.DisplayedCollider;
        if (body == null || !flight.Visible || !shape.Enabled ||
            (flight.NativeVisual == null && !flight.Renderer.enabled))
        {
            flight.PreviousContactCenter = null;
            flight.OverlappingPlayer = false;
            return;
        }

        Vector2 center = (Vector2)flight.Renderer.transform.position + shape.Offset;
        Vector2 bodyCenter = body.transform.TransformPoint(body.offset);
        Vector2? previous = flight.PreviousContactCenter;
        Vector2 bodyMotion = bodyCenter - flight.PreviousBodyCenter;
        // The physics query uses the current body, so express the previous projectile pose relative to it.
        Vector2? sweepStart = previous.HasValue && bodyMotion.sqrMagnitude <= 9f ? previous.Value + bodyMotion : (Vector2?)null;
        float progress = 1f;
        bool contact = shape.FindContact(body, center, sweepStart, out bool overlapping, out Vector2 point);
        if (sweepStart.HasValue)
        {
            Vector2 sweep = center - sweepStart.Value;
            if (sweep.sqrMagnitude > 0f)
            {
                progress = Mathf.Clamp01(Vector2.Dot(point - sweepStart.Value, sweep) / sweep.sqrMagnitude);
                point = Vector2.Lerp(previous.Value, center, progress);
            }
        }
        int first = sweepStart.HasValue ? flight.PreviousSample : shape.Sample;
        flight.PreviousSample = shape.Sample;
        flight.PreviousContactCenter = center;
        flight.PreviousBodyCenter = bodyCenter;
        bool entered = contact && !flight.OverlappingPlayer;
        if (entered && flight.SegmentEnd > flight.LastClaimSample)
        {
            if (first <= 0 || flight.SegmentEnd - first > 12 || !SendBody(true) ||
                !SendPacket(new ProjectilePacket { Kind = ShotKind.Claim, Id = flight.Id, First = first,
                    Last = flight.SegmentEnd, Fraction = progress, BodyId = _localBody.Sequence,
                    Flags = (byte)(flight.Projected ? 1 : 0), X = point.x, Y = point.y }))
                return;
            flight.LastClaimSample = flight.SegmentEnd;
#if COOP_DEBUG_TOOLS
            ModLog.Info($"[CoopDiag][Projectile contact] claim shot={flight.Id} sample={shape.Sample} point={point}");
#endif
        }
        flight.OverlappingPlayer = overlapping;
    }

    private static void ReceiveClaim(ProjectilePacket claim)
    {
        string sender = claim.Sender, id = claim.Id;
        int sample = claim.Last;
        var point = new Vector2(claim.X, claim.Y);
        if (!EnemySync.HasAuthoritativeTargets || !ClaimableFlights.TryGetValue(id, out var flight) ||
            flight.ContactHistory == null || flight.HitPlayer ||
            (flight.ClaimDeadline > 0f && Time.unscaledTime > flight.ClaimDeadline))
            return;

        if ((flight.GuestClaims != null && flight.GuestClaims.TryGetValue(sender, out int previous) && previous >= sample) ||
            !ValidateContact(flight, claim, point)) return;

        var status = Main.Multiplayer.OtherPlayerManager.FindConnectedPlayer(sender);
        var player = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(sender, logMissing: false);
        Collider2D body = player != null ? player.ProjectileTargetCollider : null;
        if (status == null || status.IsWatchingOtherRoom || status.Team != Main.Multiplayer.PlayerTeam ||
            status.CurrentScene != Core.LevelManager?.currentLevel?.LevelName || player == null || player.IsDead ||
            body == null) return;

        var weapon = flight.Weapon;
        bool active = flight.ClaimDeadline == 0f && weapon != null &&
            Flights.TryGetValue(weapon, out var current) && ReferenceEquals(current, flight);
        if (!active && (flight.ClaimDeadline == 0f || !flight.AllowRetiredContact))
            return;
        if (flight.Spent || (flight.TerminalSent && active)) return;
        Hit hit = active ? FlightHit(weapon) : flight.ClaimHit;
        if (!(active && IsThrown(weapon)) && (!(hit.DamageAmount > 0f) || float.IsInfinity(hit.DamageAmount) ||
            float.IsNaN(hit.Force) || float.IsInfinity(hit.Force)))
            return;

        Entity boss = BossChoreographySync.DamageOwner(flight.Owner, hit.AttackingEntity);
        bool bossDamage = Main.Multiplayer.BossSyncManager.IsCurrentBoss(boss);
        if (!bossDamage && !EnemySync.IsAuthoritativeEnemy(flight.Owner))
            return;

        (flight.GuestClaims ??= new Dictionary<string, int>())[sender] = sample;
        if (active)
        {
            var previousContact = _contact;
            var previousValidated = _validatedContact;
            var impactPoint = new Vector3(point.x, point.y, flight.LastSentPosition.z);
            _contact = _validatedContact = new Contact
            {
                Weapon = weapon, Owner = flight.Owner, Target = player, ShotId = id,
                DamageBoss = bossDamage ? boss : null,
                ValidatedPoint = impactPoint, VisualOffset = impactPoint - weapon.transform.position
            };
            var targetObject = body.gameObject;
            int previousLayer = targetObject.layer;
            var nativeBody = Core.Logic?.Penitent?.DamageArea?.DamageAreaCollider;
            try
            {
                if (nativeBody != null && nativeBody.gameObject.layer != previousLayer)
                    targetObject.layer = nativeBody.gameObject.layer;
                DispatchContact(flight, body, hit);
            }
            finally
            {
                if (targetObject != null && targetObject.layer != previousLayer)
                    targetObject.layer = previousLayer;
                _validatedContact = previousValidated;
                _contact = previousContact;
            }
        }
        else
        {
            // The native wall impact has already run. Never re-enter a pooled weapon.
            if (flight.Wall != null) flight.Spent = true;
            if (bossDamage)
                Main.Multiplayer.BossSyncManager.SendBossPlayerDamage(sender, boss, hit);
            else
                EnemySync.RelayPlayerHit(sender, flight.Owner, hit);
        }
#if COOP_DEBUG_TOOLS
        ModLog.Info($"[CoopDiag][Projectile contact] accepted shot={id} player={sender} sample={sample} active={active} terminal={flight.TerminalSent} wall={flight.Wall != null}");
#endif
    }

    internal static bool TryRelayValidatedHit(OtherPlayerScript target, Hit hit)
    {
        var contact = _contact;
        if (!ReferenceEquals(contact?.Target, target) || !contact.ValidatedPoint.HasValue)
            return false;
        if (!(hit.DamageAmount > 0f) || float.IsInfinity(hit.DamageAmount) ||
            float.IsNaN(hit.Force) || float.IsInfinity(hit.Force)) return true;
        if (contact.DamageBoss != null)
            Main.Multiplayer.BossSyncManager.SendBossPlayerDamage(target.PlayerName, contact.DamageBoss, hit);
        else
            EnemySync.RelayPlayerHit(target.PlayerName, contact.Owner, hit);
        return true;
    }

    private static bool NearContactSegment(Vector2 point, Vector2 start, Vector2 end)
    {
        Vector2 travel = end - start;
        float progress = travel.sqrMagnitude > 0f
            ? Mathf.Clamp01(Vector2.Dot(point - start, travel) / travel.sqrMagnitude) : 0f;
        return (point - (start + travel * progress)).sqrMagnitude <= 0.0225f;
    }

    internal static void Clear()
    {
        foreach (var mirror in LocalMirrors.Values)
            RestoreRenderers(mirror);
        LocalMirrors.Clear();
        ShotOwners.Clear();
        if (_tagMarker != null) Object.Destroy(_tagMarker.gameObject);
        _tagMarker = null;
        foreach (var effect in NativeEffects.Keys)
            PenitentParticleSync.Retire(effect);
        NativeEffects.Clear();
        EffectRenderers.Clear();
        EndedEffects.Clear();
        foreach (var flight in Remote.Values)
        {
            if (flight.NativeVisual != null)
                flight.NativeVisual.SetActive(false);
            if (flight.Renderer != null)
                Object.Destroy(flight.Renderer.gameObject);
        }
        Remote.Clear();
        Loading.Clear();
        ResetPlayback();
        AppearanceMaterials.Clear();
        _nextAppearanceLookup = 0f;
        ProjectileVisualPrefab.Clear();
        PendingImpacts.Clear();
        ExpiredRemote.Clear();
        Flights.Clear();
        ClaimableFlights.Clear();
        RetiredFlights.Clear();
        ImpactEffects.Clear();
        VfxSpriteIndex.Clear();
        _validatedContact = null;
        _contact = null;
        _impact = null;
        _secondaryOwner = null;
#if COOP_DEBUG_TOOLS
        LoggedLaunches.Clear();
        LoggedStarts.Clear();
#endif
        _nextImpactFrame = 0f;
    }

    internal static void ResetNativeEffects()
    {
        foreach (var effect in new List<GameObject>(NativeEffects.Keys))
            if (effect != null)
                effect.SetActive(false);
        foreach (var part in new List<Component>(Flights.Keys))
        {
            var projectile = part != null ? part.GetComponentInParent<Projectile>() : null;
            if (projectile != null)
                projectile.gameObject.SetActive(false);
            else if (part is Weapon weapon && weapon != null && (IsThrown(weapon) || weapon is Gameplay.GameControllers.Bosses.HighWills.Attack.RangedMine))
                weapon.gameObject.SetActive(false);
        }
    }

    private static void RestoreMirror(Component weapon)
    {
        if (LocalMirrors.TryGetValue(weapon, out var mirror))
        {
            RestoreRenderers(mirror);
            LocalMirrors.Remove(weapon);
        }
    }

    private static void RestoreRenderers(LocalMirror mirror)
    {
        for (int i = 0; i < mirror.Renderers.Length; i++)
            if (mirror.Renderers[i] != null)
                mirror.Renderers[i].enabled = mirror.WasVisible[i];
        if (mirror.Lights != null)
            for (int i = 0; i < mirror.Lights.Length; i++)
                if (mirror.Lights[i] != null)
                    mirror.Lights[i].enabled = mirror.LightsWereVisible[i];
    }

    private static void EndFlight(Component weapon)
    {
        if (!Flights.TryGetValue(weapon, out var shot))
            return;
        Flights.Remove(weapon);
#if COOP_DEBUG_TOOLS
        if (shot.Projectile && !shot.Visible)
            ModLog.Warn($"[CoopProjectile] ended without Begin id={shot.Id} prefab={shot.Template} motion={shot.Motion}");
#endif
        if (shot.AcceptsClaims)
        {
            if (shot.Weapon is ProjectileWeapon ordinary && ordinary != null)
            {
                if (shot.Wall == null) shot.ClaimHit = NativeHit(ordinary);
                var body = Core.Logic?.Penitent?.DamageArea?.DamageAreaCollider;
                shot.AllowRetiredContact = shot.Wall != null || !ordinary.destroyOnHit || (body != null &&
                    (ordinary.pierceLayers.value & (1 << body.gameObject.layer)) != 0);
            }
            else if (shot.Weapon is PathFollowingProjectile || shot.Weapon is BoomerangBlade)
                shot.AllowRetiredContact = true;
            shot.ClaimDeadline = Time.unscaledTime + ClaimGracePeriod;
            RetiredFlights.Enqueue(shot);
        }
        if (shot.TerminalSent)
            return;
        var visual = shot.FrameTransform;
        if (shot.HitPlayer || visual != null)
            SendTerminal(shot, shot.HitPlayer ? shot.HitPosition : visual.position);
        else if (shot.Visible)
            SendPacket(new ProjectilePacket { Kind = ShotKind.End, Id = shot.Id, Sequence = ++shot.SendSample });
    }

    private static void SendTerminal(Flight flight, Vector3 point)
    {
        if (flight.TerminalSent)
            return;
        flight.TerminalSent = true;
        SendPacket(new ProjectilePacket { Kind = ShotKind.Hit, Id = flight.Id, Sequence = ++flight.SendSample,
            X = point.x, Y = point.y, Z = point.z });
    }

    private static void RemoveRemote(string id)
    {
        if (!Remote.TryGetValue(id, out var flight))
            return;
        if (flight.Renderer != null)
        {
            flight.Renderer.enabled = false;
            if (flight.NativeVisual != null)
                flight.NativeVisual.SetActive(false);
            PenitentSkillVisualSync.ClearWorldTrail(flight.Renderer);
            Object.Destroy(flight.Renderer.gameObject);
        }
        Remote.Remove(id);
    }


    internal static void SendSound(string sound, Vector3 point, bool path = true, float delay = 0f)
    {
        if (string.IsNullOrEmpty(sound) || !EnemySync.CanShareAudio)
            return;

        path |= sound.StartsWith("event:/", StringComparison.OrdinalIgnoreCase);
        string payload = "shot-sound/" + string.Format(CultureInfo.InvariantCulture, "{0:R}/{1:R}/{2:R}/{3}/{4}/{5:0.###}",
            point.x, point.y, point.z, Encode(sound), path ? 1 : 0, delay);
        if (!EnemySync.TrySendAudio(payload))
        {
            if (LoggedEnemyAudioSend.Add(sound))
                ModLog.Warn($"[CoopAudio][Enemy] Sound message too long; skipped '{sound}'");
            return;
        }

        if (LoggedEnemyAudioSend.Add(sound))
            ModLog.Info($"[CoopAudio][Enemy] Queued '{sound}' (path={path}) at {point}");
    }

    private static IEnumerator PlaySoundAfterDelay(string sender, string sound, Vector3 point, bool path, float delay, int roomEpoch)
    {
        yield return new WaitForSeconds(delay);
        if (EnemySync.CanShareAudio && EnemyLoopAudioSync.RoomEpoch == roomEpoch)
            PlaySound(sender, sound, point, path);
    }

    private static void PlaySound(string sender, string sound, Vector3 point, bool path)
    {
        if (!Audio.PlayerAudioSyncManager.PlayEnemySpatialKey(sound, point, path))
        {
            if (LoggedEnemyAudioPlay.Add("missing/" + sound))
                ModLog.Warn($"[CoopAudio][Enemy] Could not resolve '{sound}' (path={path})");
            return;
        }
        if (LoggedEnemyAudioPlay.Add(sender + "/" + sound))
            ModLog.Info($"[CoopAudio][Enemy] Played '{sound}' from {sender} at {point}");
    }

    private static string Encode(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).Replace('/', '_');

    private static string Decode(string value)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(value.Replace('_', '/'))); }
        catch (FormatException) { return null; }
    }
}

