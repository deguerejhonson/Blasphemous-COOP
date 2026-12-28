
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
internal static class EnemyProjectileSync
{
    internal const float ProjectileInterpolationDelay = 0.06f;
    private const float ClaimGracePeriod = 0.3f;

    private sealed class Flight
    {
        internal string Id;
        internal SpriteRenderer Renderer;
        internal Transform NativeRoot;
        internal string NativeVisualKey;
        internal GameObject NativeVisual;
        internal ProjectileVisualState VisualState;
        internal string LastSentVisualState;
        internal Queue<VisualChange> VisualChanges;
        internal Queue<SpriteAppearance> AppearanceChanges;
        internal RemoteTransformSmoother Smoother;

        internal Transform FrameTransform => Renderer != null ? Renderer.transform : NativeRoot;
        internal Material LastSentMaterial;
        internal Color32 LastSentTint;
        internal bool SentAppearance;
        internal float Expires;
        internal float? TerminalTime;
        internal float TerminalReceivedAt;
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
        internal bool Projectile;
        internal ProjectileWeapon Weapon;
        internal Entity Owner;
        internal Hit ClaimHit;
        internal bool AcceptsClaims;
        internal float ClaimDeadline;
        internal bool AllowRetiredContact;
        internal bool OverlappingPlayer;
        internal Vector2? PreviousContactCenter;
        internal Vector2 PreviousBodyCenter;
        internal int LastClaimSample;
        internal int SendSample;
        internal ContactSample[] ContactHistory;
        internal Dictionary<string, int> GuestClaims;
        internal ProjectileContactShape DisplayedCollider;
        internal readonly Queue<SpriteFrame> Frames = new();
    }

    private struct SpriteFrame
    {
        internal float Time;
        internal Sprite Sprite;
        internal bool Visible;
        internal bool FlipX;
        internal bool FlipY;
        internal int Layer;
        internal int Order;
        internal ProjectileContactShape Collider;
    }

    private struct SpriteAppearance
    {
        internal string MaterialName;
        internal Color Tint;
        internal float Time;
    }

    private const int ContactHistorySize = 48;

    private struct ContactSample
    {
        internal ProjectileContactShape Shape;
        internal Vector2 Center;
        internal float Time;
    }

    private struct VisualChange
    {
        internal float Time;
        internal byte[] State;
    }

    private struct PendingImpact
    {
        internal string ProjectileId;
        internal float ReceivedAt;
        internal Action Replay;
    }

    private sealed class Contact
    {
        internal Weapon Weapon;
        internal Entity Owner;
        internal IDamageable Target;
        internal string ShotId;
        internal bool HitLocalPlayer;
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
    private static readonly Dictionary<string, SpriteAppearance> PendingAppearance = new();
    private static readonly Dictionary<string, VisualChange> PendingVisuals = new();
    private static readonly Dictionary<string, Material> AppearanceMaterials = new();
    private static readonly List<PendingImpact> PendingImpacts = new();
    private static readonly List<string> ExpiredRemote = new();
    private static readonly Dictionary<string, Sprite> Sprites = new();
    private static readonly Dictionary<string, float> SpriteRetry = new();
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
        EnemySync.IsAuthoritativeEnemy(owner) || ExpositoWurmSync.IsAuthority(owner) || BurntFaceSync.IsAuthority(owner) ||
        ThreeAnguishesSync.IsAuthorityAttack(owner) || BossChoreographySync.IsAuthority(owner);

    private static bool IsTrackedReplica(Entity owner) =>
        EnemySync.IsReplicatedProjectileOwner(owner) || ExpositoWurmSync.IsReplica(owner) || BurntFaceSync.IsReplica(owner) ||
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
            effect.GetComponentInChildren<JarWeapon>(true) != null)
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
            native.Visuals.Add(flight);
            if (immediate && renderer.enabled && renderer.gameObject.activeInHierarchy && renderer.sprite != null)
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
        }
    }

    internal static void SendProjectileTrail(Projectile projectile, SpriteRenderer sprite, float alpha, float fade)
    {
        var weapon = projectile.GetComponentInChildren<ProjectileWeapon>(true);
        if (weapon == null || !Flights.TryGetValue(weapon, out var flight) || !flight.Visible || flight.TerminalSent)
            return;

        string route = "shot-trail/" + flight.Id + "/";
        // Reserve space for the room version and its separators in the shared event envelope.
        int envelopeLength = EnemySync.EventPrefix.Length + (Core.LevelManager?.currentLevel?.LevelName?.Length ?? 0) + 13 + route.Length;
        string sample = PenitentSkillVisualSync.BuildWorldTrail(sprite, alpha, fade, envelopeLength);
        EnemySync.TrySendRoomEvent(route + sample);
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
                    Weapon = weapon as ProjectileWeapon,
                    Owner = owner
                };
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
            if (flight.Spent || (guest != null && guest.IsDead) || (local != null && local.Dead))
                return false;

            flight.Spent = true;
            MarkPlayerContact(flight, collider, __instance.transform.position);
            _contact = new Contact { Weapon = __instance, Owner = owner, Target = target, ShotId = flight.Id };
            if (guest != null && !collider.CompareTag("Penitent"))
            {
                // This native branch only recognizes the local Penitent's tag.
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
        _contact = new Contact { Weapon = weapon, Owner = owner, Target = target, ShotId = flight?.Id };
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
            SendTerminal(shot, shot.HitPlayer ? shot.HitPosition :
                (visual != null ? visual.position : __instance.transform.position));
            _impact = new Impact
            {
                Id = shot.Id,
                Owner = shot.Owner,
                Position = shot.HitPlayer ? shot.HitPosition : __instance.transform.position,
                Sound = ___explosion != null ? ___explosionSound : null,
                Explosion = ___explosion,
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
        Send("shot-impact-sound/" + id + "/" + string.Format(CultureInfo.InvariantCulture,
            "{0:R}/{1:R}/{2:R}/{3}", point.x, point.y, point.z, Encode(sound)));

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
            (_impact.Explosion != __0 && _impact.Extras?.Contains(__0) != true))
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

    private static void SendFrame(Flight flight)
    {
        if (flight.TerminalSent || flight.LastSentFrame == Time.frameCount)
            return;
        var renderer = flight.Renderer;
        var sprite = renderer != null && (renderer.enabled || flight.Projectile) ? renderer.sprite : null;
        Transform transform = flight.FrameTransform;
        if (transform == null || (sprite == null && flight.NativeVisualKey == null))
            return;

        // The existing frame and snapshot can carry a prefab identity instead of a sprite name.
        string visualId = sprite != null ? (renderer.enabled ? "" : "!") + Encode(sprite.name) : "~" + flight.NativeVisualKey;
        Vector3 p = transform.position + flight.VisualOffset, scale = transform.lossyScale;
        bool launch = flight.Projectile && !flight.Visible;
        string baseMessage = (launch ? "shot-spawn/" : "shot-frame/") + flight.Id + "/" + string.Format(CultureInfo.InvariantCulture,
            "{0:0.###}/{1:0.###}/{2:0.###}/{3:0.##}/{4:0.###}/{5:0.###}/{6}/{7}/{8}/{9}/{10}",
            p.x, p.y, p.z, transform.eulerAngles.z, scale.x, scale.y, renderer != null && renderer.flipX ? 1 : 0,
            renderer != null && renderer.flipY ? 1 : 0, renderer != null ? renderer.sortingLayerID : 0,
            renderer != null ? renderer.sortingOrder : 0, visualId);
        string launchPose = launch && flight.LaunchEnemyKey != null && flight.LaunchStateHash != 0
            ? "/" + flight.LaunchEnemyKey + "/" + flight.LaunchStateHash.ToString(CultureInfo.InvariantCulture) +
                "/" + flight.LaunchNormalizedTime.ToString("R", CultureInfo.InvariantCulture) +
                "/" + flight.LaunchAnimatorSpeed.ToString("R", CultureInfo.InvariantCulture)
            : string.Empty;

        // Collider data takes precedence over the optional launch animation when the envelope is full.
        // Sprite-less replicas can lack their template on a peer. Keep their native hit resolution
        // on the executor even when the remote visual is available.
        ProjectileContactShape collider = default;
        bool hasCollider = flight.NativeVisualKey == null && TrySampleCollider(flight, p, out collider);
        collider.Sample = flight.SendSample + 1;
        string contact = (flight.AcceptsClaims || (launch && hasCollider))
            ? "/" + collider.Encode() : string.Empty;
        bool sentContact = contact.Length != 0 &&
            (EnemySync.TrySendRoomEvent(baseMessage + launchPose + contact) ||
             (launchPose.Length != 0 && EnemySync.TrySendRoomEvent(baseMessage + contact)));
        if (!sentContact && !(launchPose.Length != 0 && EnemySync.TrySendRoomEvent(baseMessage + launchPose)) &&
            !EnemySync.TrySendRoomEvent(baseMessage))
            return;

        if (launch && sentContact)
        {
            flight.AcceptsClaims = true;
            ClaimableFlights.Add(flight.Id, flight);
        }
        if (flight.AcceptsClaims)
        {
            Hit hit = NativeHit(flight.Weapon);
            if (hit.DamageAmount > 0f && !float.IsInfinity(hit.DamageAmount))
                flight.ClaimHit = hit;
            if (sentContact)
            {
                flight.SendSample = collider.Sample;
                flight.ContactHistory ??= new ContactSample[ContactHistorySize];
                flight.ContactHistory[collider.Sample % ContactHistorySize] = new ContactSample
                {
                    Shape = collider,
                    Center = (Vector2)p + collider.Offset,
                    Time = Time.unscaledTime
                };
            }
        }

        flight.LastSentFrame = Time.frameCount;
        flight.LastSentPosition = p;
        flight.Visible = true;
        if (flight.NativeRoot != null)
        {
            flight.VisualState ??= new ProjectileVisualState(flight.NativeRoot);
            string state = flight.VisualState.Capture();
            if (state != null && state != flight.LastSentVisualState &&
                EnemySync.TrySendRoomEvent(Protocol.ProjectileVisualMessage + "/" + flight.Id + "/" + state))
                flight.LastSentVisualState = state;
        }
        if (renderer != null && (flight.Projectile || flight.Owner is BurntFace or Gameplay.GameControllers.Bosses.Snake.Snake ||
            PontiffSync.IsBoss(flight.Owner as Enemy)))
            SendAppearance(flight, renderer);
    }

    private static void SendAppearance(Flight flight, SpriteRenderer renderer)
    {
        var material = renderer.sharedMaterial;
        Color32 tint = renderer.color;
        if (flight.SentAppearance && flight.LastSentMaterial == material && flight.LastSentTint.Equals(tint))
            return;

        string name = material != null ? material.name : string.Empty;
        const string instanceSuffix = " (Instance)";
        if (name.EndsWith(instanceSuffix, StringComparison.Ordinal))
            name = name.Substring(0, name.Length - instanceSuffix.Length);
        if (!EnemySync.TrySendRoomEvent(Protocol.ProjectileAppearanceMessage + "/" + flight.Id + "/" +
            Encode(name) + "/" + ColorUtility.ToHtmlStringRGBA(tint)))
            return;

        flight.LastSentMaterial = material;
        flight.LastSentTint = tint;
        flight.SentAppearance = true;
    }

    private static bool TrySampleCollider(Flight flight, Vector3 spritePosition, out ProjectileContactShape shot)
    {
        shot = default;
        var weapon = flight.Weapon;
        if (weapon == null || (!flight.AcceptsClaims && flight.Visible))
            return false;

        var area = weapon.AttackArea;
        var collider = area?.WeaponCollider;
        var body = Core.Logic?.Penitent?.DamageArea?.DamageAreaCollider;
        if (collider == null || body == null || !ProjectileContactShape.TrySample(collider, spritePosition, out shot))
            return false;

        int layer = body.gameObject.layer;
        shot.Enabled &= collider.enabled && collider.gameObject.activeInHierarchy &&
            (area.enemyLayerMask.value & (1 << layer)) != 0;
        return true;
    }

    private static void EndVisual(Flight flight)
    {
        if (flight.Visible)
            Send("shot-end/" + flight.Id);
        flight.Visible = false;
        flight.SentAppearance = false;
    }

    internal static bool Receive(string sender, string[] parts, long order)
    {
        string id = parts[2];
        if (parts[1] == Protocol.ProjectileAppearanceMessage)
        {
            if (parts.Length == 5 && parts[4].Length == 8 && ColorUtility.TryParseHtmlString("#" + parts[4], out Color tint))
            {
                string name = Decode(parts[3]);
                if (name != null)
                {
                    var appearance = new SpriteAppearance { MaterialName = name, Tint = tint };
                    string parent = ImpactParent(id);
                    if (parent != null)
                        QueueImpact(parent, () => ApplyAppearance(id, appearance));
                    else if (!Remote.TryGetValue(id, out var flight))
                        ApplyAppearance(id, appearance);
                    else if (!flight.TerminalTime.HasValue)
                    {
                        appearance.Time = Mathf.Max(Time.unscaledTime, flight.Smoother.LatestSampleTime);
                        flight.AppearanceChanges ??= new Queue<SpriteAppearance>();
                        if (flight.AppearanceChanges.Count >= 12)
                            flight.AppearanceChanges.Dequeue();
                        flight.AppearanceChanges.Enqueue(appearance);
                    }
                }
            }
        }
        else if (parts[1] == Protocol.ProjectileVisualMessage)
        {
            if (parts.Length == 4 && Protocol.TryReadProjectileVisual(parts[3], out var state))
            {
                var change = new VisualChange { Time = Time.unscaledTime, State = state };
                if (Remote.TryGetValue(id, out var flight))
                {
                    if (!flight.TerminalTime.HasValue)
                        QueueVisualChange(flight, change);
                }
                else if (PendingVisuals.Count < 128 || PendingVisuals.ContainsKey(id))
                    PendingVisuals[id] = change;
            }
        }
        else if (parts[1] == "shot-impact-sound" && parts.Length == 7 &&
            InteractableSoundSync.TryNumber(parts[3], out float soundX) &&
            InteractableSoundSync.TryNumber(parts[4], out float soundY) &&
            InteractableSoundSync.TryNumber(parts[5], out float soundZ))
        {
            string sound = Decode(parts[6]);
            if (!string.IsNullOrEmpty(sound))
                QueueImpact(id, () => PlaySound(sender, sound, new Vector3(soundX, soundY, soundZ), path: true));
        }
        else if (parts[1] == "shot-impact-particle" &&
            (parts.Length == 18 || (parts.Length == 5 && parts[3] == "end")))
        {
            string payload = PenitentParticleSync.Prefix + "fast/" + string.Join("/", parts, 3, parts.Length - 3);
            float receivedAt = Time.unscaledTime;
            QueueImpact(id, () =>
            {
                var player = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(sender);
                if (player != null)
                    PenitentParticleSync.Receive(player, payload, receivedAt, ProjectileInterpolationDelay);
            });
        }
        else if (parts[1] == "shot-trail" && (parts.Length == 18 || parts.Length == 19))
        {
            if (Remote.TryGetValue(id, out var shot) && shot.Renderer != null && !shot.TerminalTime.HasValue)
                PenitentSkillVisualSync.ReceiveWorldTrail(shot.Renderer, string.Join("/", parts, 3, parts.Length - 3),
                    ProjectileInterpolationDelay);
        }
        else if (parts[1] == "shot-hit" && parts.Length == 6 &&
            InteractableSoundSync.TryNumber(parts[3], out float hitX) &&
            InteractableSoundSync.TryNumber(parts[4], out float hitY) &&
            InteractableSoundSync.TryNumber(parts[5], out float hitZ))
            ScheduleRemoteEnd(id, new Vector3(hitX, hitY, hitZ));
        else if (parts[1] == "shot-end" && parts.Length == 3)
        {
            string parent = ImpactParent(id);
            if (parent != null)
                QueueImpact(parent, () => RemoveRemote(id));
            else
                ScheduleRemoteEnd(id);
        }
        else if ((parts[1] == "shot-spawn" && (parts.Length == 14 || parts.Length == 15 ||
                     parts.Length == 18 || parts.Length == 19)) ||
                 (parts[1] == "shot-frame" && (parts.Length == 14 || parts.Length == 15)))
        {
            string parent = ImpactParent(id);
            float receivedAt = Time.unscaledTime;
            if (parent != null)
                QueueImpact(parent, () => ApplyFrame(parts, receivedAt, order, impactEffect: true));
            else
                ApplyFrame(parts, receivedAt, order, impactEffect: false);
        }
        else
            return false;
        return true;
    }

    private static string ImpactParent(string id)
    {
        int separator = id.IndexOf("fx", StringComparison.Ordinal);
        return separator > 0 ? id.Substring(0, separator) : null;
    }

    private static void QueueImpact(string projectileId, Action replay)
    {
        PendingImpacts.Add(new PendingImpact
        {
            ProjectileId = projectileId,
            ReceivedAt = Time.unscaledTime,
            Replay = replay
        });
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

    private static void ApplyFrame(string[] part, float receivedAt, long messageOrder, bool impactEffect)
    {
        if (!InteractableSoundSync.TryNumber(part[3], out float x) ||
            !InteractableSoundSync.TryNumber(part[4], out float y) ||
            !InteractableSoundSync.TryNumber(part[5], out float z) ||
            !InteractableSoundSync.TryNumber(part[6], out float rotation) ||
            !InteractableSoundSync.TryNumber(part[7], out float scaleX) ||
            !InteractableSoundSync.TryNumber(part[8], out float scaleY) ||
            !int.TryParse(part[11], out int layer) || !int.TryParse(part[12], out int order))
            return;

        bool nativeVisual = part[13].StartsWith("~", StringComparison.Ordinal);
        bool hiddenSprite = part[13].StartsWith("!", StringComparison.Ordinal);
        string visualId = nativeVisual || hiddenSprite ? part[13].Substring(1) : part[13];
        string name = nativeVisual ? visualId : Decode(visualId);
        if (name == null || (nativeVisual && (name.Length != 8 ||
            !uint.TryParse(name, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))))
            return;
        string id = part[2];
        if (!Remote.TryGetValue(id, out var flight))
        {
            var copy = new GameObject("Co-op projectile");
            var smoother = copy.AddComponent<RemoteTransformSmoother>();
            smoother.SetManualUpdate(true);
            var renderer = copy.AddComponent<SpriteRenderer>();
            renderer.enabled = false;
            flight = new Flight { Id = id, Renderer = renderer, Smoother = smoother };
            Remote.Add(id, flight);
            if (PendingAppearance.TryGetValue(id, out var appearance))
            {
                PendingAppearance.Remove(id);
                ApplyAppearance(id, appearance);
            }
        }
        if (flight.TerminalTime.HasValue)
            return;
        ProjectileContactShape collider = default;
        if (part.Length == 15 || part.Length == 19)
            ProjectileContactShape.TryDecode(part[part.Length - 1], out collider);

        if (!flight.Visible && (part.Length == 18 || part.Length == 19) &&
            int.TryParse(part[15], NumberStyles.Integer, CultureInfo.InvariantCulture, out int stateHash) &&
            InteractableSoundSync.TryNumber(part[16], out float normalizedTime) &&
            InteractableSoundSync.TryNumber(part[17], out float animatorSpeed))
        {
            flight.LaunchEnemyKey = part[14];
            flight.LaunchStateHash = stateHash;
            flight.LaunchOrder = messageOrder;
            flight.LaunchNormalizedTime = normalizedTime;
            flight.LaunchAnimatorSpeed = animatorSpeed;
        }
        Sprite sprite = null;
        if (nativeVisual)
        {
            if (flight.NativeVisual == null)
            {
                flight.NativeVisual = ProjectileVisualPrefab.Create(name, flight.Renderer.transform);
                if (flight.NativeVisual != null)
                    flight.VisualState = new ProjectileVisualState(flight.NativeVisual.transform);
            }
        }
        else if (!Sprites.TryGetValue(name, out sprite))
        {
            if (!SpriteRetry.TryGetValue(name, out float next) || Time.unscaledTime >= next)
            {
                foreach (var loaded in Resources.FindObjectsOfTypeAll<Sprite>())
                    if (loaded != null && (!Sprites.TryGetValue(loaded.name, out var cached) || cached == null))
                        Sprites[loaded.name] = loaded;
                if (!Sprites.TryGetValue(name, out sprite))
                    SpriteRetry[name] = Time.unscaledTime + 0.75f;
                else
                    SpriteRetry.Remove(name);
            }
        }

        flight.Expires = Time.unscaledTime + 0.7f;
        bool restarted = flight.Smoother.SetSnapshotTarget(new Vector3(x, y, z), Quaternion.Euler(0f, 0f, rotation),
            new Vector3(scaleX, scaleY, 1f), localPosition: false,
            sampleInterval: impactEffect ? 1f / 30f : EnemySync.SnapshotInterval,
            interpolationDelay: ProjectileInterpolationDelay,
            snapDistance: impactEffect ? 12f : float.PositiveInfinity, receivedAt: receivedAt);
        if (restarted)
        {
            flight.Frames.Clear();
            flight.DisplayedCollider = default;
            flight.PreviousContactCenter = null;
            flight.OverlappingPlayer = false;
        }
        if (PendingVisuals.TryGetValue(id, out var visualChange))
        {
            PendingVisuals.Remove(id);
            QueueVisualChange(flight, visualChange);
        }
        if (sprite != null || flight.NativeVisual != null)
        {
            flight.Frames.Enqueue(new SpriteFrame
            {
                Time = flight.Smoother.LatestSampleTime, Sprite = sprite, Visible = !hiddenSprite,
                FlipX = part[9] == "1", FlipY = part[10] == "1", Layer = layer, Order = order,
                Collider = collider
            });
            if (flight.Frames.Count > 12)
                flight.Frames.Dequeue();
            if (impactEffect)
            {
                flight.Smoother.Advance();
                AdvanceSprite(flight, flight.Smoother.RenderTime);
            }
        }
    }

    private static void QueueVisualChange(Flight flight, VisualChange change)
    {
        change.Time = Mathf.Max(change.Time, flight.Smoother.LatestSampleTime);
        flight.VisualChanges ??= new Queue<VisualChange>();
        if (flight.VisualChanges.Count >= 12)
            flight.VisualChanges.Dequeue();
        flight.VisualChanges.Enqueue(change);
    }

    private static void AdvanceVisualState(Flight flight, float renderTime)
    {
        if (!flight.Visible)
            return;
        if (flight.AppearanceChanges != null)
            while (flight.AppearanceChanges.Count != 0 && flight.AppearanceChanges.Peek().Time <= renderTime)
                ApplyAppearance(flight.Id, flight.AppearanceChanges.Dequeue());
        if (flight.VisualState != null && flight.VisualChanges != null)
            while (flight.VisualChanges.Count != 0 && flight.VisualChanges.Peek().Time <= renderTime)
                flight.VisualState.Apply(flight.VisualChanges.Dequeue().State);
    }

    internal static void UpdateGuest()
    {
        var player = Core.Logic?.Penitent;
        var body = player != null && !player.Dead ? player.DamageArea?.DamageAreaCollider : null;
        if (body != null && (!body.enabled || !body.gameObject.activeInHierarchy))
            body = null;

        ExpiredRemote.Clear();
        foreach (var entry in Remote)
        {
            var flight = entry.Value;
            float renderTime = flight.Smoother.RenderTime;
            if (!flight.Visible && flight.Frames.Count != 0 && flight.Frames.Peek().Time <= renderTime)
            {
                // The launch frame remains visible even if spawn and impact arrived in one batch.
                float launchTime = flight.Frames.Peek().Time;
                flight.Smoother.AdvanceTo(launchTime);
                AdvanceSprite(flight, launchTime);
                AdvanceVisualState(flight, renderTime);
                TryClaimContact(flight, body);
                continue;
            }
            flight.Smoother.Advance();
            if (flight.TerminalTime.HasValue ? renderTime >= flight.TerminalTime.Value : Time.unscaledTime >= flight.Expires)
            {
                ExpiredRemote.Add(entry.Key);
                continue;
            }
            AdvanceSprite(flight, renderTime);
            AdvanceVisualState(flight, renderTime);
            TryClaimContact(flight, body);
        }
        foreach (string id in ExpiredRemote)
            RemoveRemote(id);

        int remaining = 0;
        float now = Time.unscaledTime;
        for (int i = 0; i < PendingImpacts.Count; i++)
        {
            var effect = PendingImpacts[i];
            if (now < effect.ReceivedAt + ProjectileInterpolationDelay ||
                (Remote.TryGetValue(effect.ProjectileId, out var shot) && shot.TerminalTime.HasValue &&
                 shot.TerminalReceivedAt <= effect.ReceivedAt))
                PendingImpacts[remaining++] = effect;
            else
                effect.Replay();
        }
        PendingImpacts.RemoveRange(remaining, PendingImpacts.Count - remaining);
    }

    private static void TryClaimContact(Flight flight, Collider2D body)
    {
        var shape = flight.DisplayedCollider;
        if (body == null || !flight.Visible || !shape.Enabled)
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
        bool contact = shape.FindContact(body, center, sweepStart, out bool overlapping, out Vector2 point);
        if (sweepStart.HasValue)
        {
            Vector2 sweep = center - sweepStart.Value;
            if (sweep.sqrMagnitude > 0f)
            {
                float progress = Mathf.Clamp01(Vector2.Dot(point - sweepStart.Value, sweep) / sweep.sqrMagnitude);
                point = Vector2.Lerp(previous.Value, center, progress);
            }
        }
        flight.PreviousContactCenter = center;
        flight.PreviousBodyCenter = bodyCenter;
        bool entered = contact && !flight.OverlappingPlayer;
        if (entered && shape.Sample > flight.LastClaimSample)
        {
            string claim = string.Format(CultureInfo.InvariantCulture, "shot-claim/{0}/{1}/{2:0.###}/{3:0.###}",
                flight.Id, shape.Sample, point.x, point.y);
            if (!EnemySync.TrySendRoomEvent(claim))
                return;
            flight.LastClaimSample = shape.Sample;
        }
        flight.OverlappingPlayer = overlapping;
    }

    internal static void ReceiveClaim(string sender, string id, int sample, Vector2 point)
    {
        if (!EnemySync.HasAuthoritativeTargets || !ClaimableFlights.TryGetValue(id, out var flight) ||
            flight.ContactHistory == null || flight.HitPlayer ||
            (flight.ClaimDeadline > 0f && Time.unscaledTime > flight.ClaimDeadline))
            return;

        var contact = flight.ContactHistory[sample % ContactHistorySize];
        if (contact.Shape.Sample != sample || !contact.Shape.Enabled || Time.unscaledTime - contact.Time > 0.75f ||
            (flight.GuestClaims != null && flight.GuestClaims.TryGetValue(sender, out int previous) && previous >= sample))
            return;
        var before = flight.ContactHistory[(sample - 1) % ContactHistorySize];
        var after = flight.ContactHistory[(sample + 1) % ContactHistorySize];
        Vector2 start = before.Shape.Sample == sample - 1 && before.Shape.Enabled ? before.Center : contact.Center;
        Vector2 end = after.Shape.Sample == sample + 1 && after.Shape.Enabled ? after.Center : contact.Center;
        if (!NearContactSegment(point, start, contact.Center) && !NearContactSegment(point, contact.Center, end))
            return;

        var status = Main.Multiplayer.OtherPlayerManager.FindConnectedPlayer(sender);
        var player = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(sender);
        Collider2D body = player != null ? player.ProjectileTargetCollider : null;
        if (status == null || status.IsWatchingOtherRoom || status.Team != Main.Multiplayer.PlayerTeam ||
            status.CurrentScene != Core.LevelManager?.currentLevel?.LevelName || player == null || player.IsDead ||
            body == null || ((Vector2)body.transform.TransformPoint(body.offset) - point).sqrMagnitude >
                Mathf.Pow(3f + contact.Shape.Size.magnitude * 0.5f, 2f))
            return;

        var weapon = flight.Weapon;
        bool active = flight.ClaimDeadline == 0f && weapon != null &&
            Flights.TryGetValue(weapon, out var current) && ReferenceEquals(current, flight);
        if (!active && (flight.ClaimDeadline == 0f || !flight.AllowRetiredContact))
            return;
        Hit hit = active ? NativeHit(weapon) : flight.ClaimHit;
        if (!(hit.DamageAmount > 0f) || float.IsInfinity(hit.DamageAmount) ||
            float.IsNaN(hit.Force) || float.IsInfinity(hit.Force))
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
                NativeEnter(weapon, weapon.AttackArea, new Collider2DParam { Collider2DArg = body });
            }
            finally
            {
                if (targetObject != null && targetObject.layer != previousLayer)
                    targetObject.layer = previousLayer;
                _validatedContact = previousValidated;
                _contact = previousContact;
            }
        }
        else if (bossDamage)
            Main.Multiplayer.BossSyncManager.SendBossPlayerDamage(sender, boss, hit);
        else
            EnemySync.RelayPlayerHit(sender, flight.Owner, hit);
    }

    internal static bool TryRelayValidatedHit(OtherPlayerScript target, Hit hit)
    {
        var contact = _contact;
        if (!ReferenceEquals(contact?.Target, target) || !contact.ValidatedPoint.HasValue)
            return false;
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
        return (point - (start + travel * progress)).sqrMagnitude <= 0.25f;
    }

    private static void AdvanceSprite(Flight flight, float renderTime)
    {
        SpriteFrame? current = null;
        while (flight.Frames.Count != 0 && flight.Frames.Peek().Time <= renderTime)
            current = flight.Frames.Dequeue();
        if (!current.HasValue)
            return;
        var frame = current.Value;
        var renderer = flight.Renderer;
        renderer.sprite = frame.Sprite;
        renderer.flipX = frame.FlipX;
        renderer.flipY = frame.FlipY;
        renderer.sortingLayerID = frame.Layer;
        renderer.sortingOrder = frame.Order;
        flight.DisplayedCollider = frame.Collider;
        renderer.enabled = flight.NativeVisual == null && frame.Visible;
        if (!flight.Visible)
            ProjectileVisualPrefab.Show(flight.NativeVisual);
        if (!flight.Visible && flight.LaunchStateHash != 0)
            EnemySync.ApplyProjectileLaunchAnimation(flight.LaunchEnemyKey, flight.LaunchStateHash,
                flight.LaunchNormalizedTime, flight.LaunchOrder);
        flight.Visible = true;
    }

    private static void ApplyAppearance(string id, SpriteAppearance appearance)
    {
        if (!Remote.TryGetValue(id, out var flight))
        {
            if (PendingAppearance.Count < 256 || PendingAppearance.ContainsKey(id))
                PendingAppearance[id] = appearance;
            return;
        }

        var renderer = flight.Renderer;
        if (renderer == null)
            return;
        renderer.color = appearance.Tint;
        if (appearance.MaterialName.Length == 0)
            return;
        if ((!AppearanceMaterials.TryGetValue(appearance.MaterialName, out var material) || material == null) &&
            Time.unscaledTime >= _nextAppearanceLookup)
        {
            _nextAppearanceLookup = Time.unscaledTime + 0.75f;
            foreach (var loaded in Resources.FindObjectsOfTypeAll<Material>())
                if (loaded != null && (!AppearanceMaterials.TryGetValue(loaded.name, out var cached) || cached == null))
                    AppearanceMaterials[loaded.name] = loaded;
            AppearanceMaterials.TryGetValue(appearance.MaterialName, out material);
        }
        if (material != null)
            renderer.sharedMaterial = material;
    }

    private static void ScheduleRemoteEnd(string id, Vector3? position = null)
    {
        PendingAppearance.Remove(id);
        PendingVisuals.Remove(id);
        if (Remote.TryGetValue(id, out var flight) && !flight.TerminalTime.HasValue)
        {
            flight.TerminalReceivedAt = Time.unscaledTime;
            flight.TerminalTime = flight.Smoother.SetTerminalSnapshot(position);
        }
    }
    internal static void Clear()
    {
        foreach (var mirror in LocalMirrors.Values)
            RestoreRenderers(mirror);
        LocalMirrors.Clear();
        ShotOwners.Clear();
        foreach (var effect in NativeEffects.Keys)
            PenitentParticleSync.Retire(effect);
        NativeEffects.Clear();
        EffectRenderers.Clear();
        EndedEffects.Clear();
        SpriteRetry.Clear();
        foreach (var flight in Remote.Values)
        {
            if (flight.NativeVisual != null)
                flight.NativeVisual.SetActive(false);
            if (flight.Renderer != null)
                Object.Destroy(flight.Renderer.gameObject);
        }
        Remote.Clear();
        PendingAppearance.Clear();
        PendingVisuals.Clear();
        AppearanceMaterials.Clear();
        _nextAppearanceLookup = 0f;
        ProjectileVisualPrefab.Clear();
        PendingImpacts.Clear();
        ExpiredRemote.Clear();
        Flights.Clear();
        ClaimableFlights.Clear();
        RetiredFlights.Clear();
        ImpactEffects.Clear();
        Sprites.Clear();
        _validatedContact = null;
        _contact = null;
        _impact = null;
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
        if (shot.AcceptsClaims)
        {
            if (shot.Weapon != null)
            {
                shot.ClaimHit = NativeHit(shot.Weapon);
                var body = Core.Logic?.Penitent?.DamageArea?.DamageAreaCollider;
                shot.AllowRetiredContact = !shot.Weapon.destroyOnHit || (body != null &&
                    (shot.Weapon.pierceLayers.value & (1 << body.gameObject.layer)) != 0);
            }
            shot.ClaimDeadline = Time.unscaledTime + ClaimGracePeriod;
            RetiredFlights.Enqueue(shot);
        }
        if (shot.TerminalSent)
            return;
        var visual = shot.FrameTransform;
        if (shot.HitPlayer || visual != null)
            SendTerminal(shot, shot.HitPlayer ? shot.HitPosition : visual.position);
        else if (shot.Visible)
            Send("shot-end/" + shot.Id);
    }

    private static void SendTerminal(Flight flight, Vector3 point)
    {
        if (flight.TerminalSent)
            return;
        flight.TerminalSent = true;
        Send("shot-hit/" + flight.Id + "/" + string.Format(CultureInfo.InvariantCulture,
            "{0:R}/{1:R}/{2:R}", point.x, point.y, point.z));
    }

    private static void RemoveRemote(string id)
    {
        PendingAppearance.Remove(id);
        PendingVisuals.Remove(id);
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

    private static void Send(string message) => EnemySync.SendRoomEvent(message);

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

