using System;
using System.Collections.Generic;
using System.Reflection;
using Framework.Util;
using Gameplay.GameControllers.Enemies.Stoners.Rock;
using Gameplay.GameControllers.Enemies.Swimmer.Attack;
using Gameplay.GameControllers.Bosses.HighWills.Attack;
using Gameplay.GameControllers.Bosses.PietyMonster;
using Gameplay.GameControllers.Bosses.PietyMonster.ThornProjectile;
using Gameplay.GameControllers.Enemies.BellGhost;
using Gameplay.GameControllers.Enemies.JarThrower.Attack;
using Gameplay.GameControllers.Enemies.Roller.Attack;
using Gameplay.GameControllers.Enemies.WallEnemy.Attack;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Entities.Weapon;
using Blasphemous.Multiplayer.Client.Players;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

internal static partial class UniversalProjectileSync
{
    // Keep private native entry points in a separate lazy class so that optional
    // weapons do not affect initialization of the ordinary projectile path.
    private static class NativeWeapon<T> where T : Weapon
    {
        internal static readonly Action<T, object, Collider2DParam> Enter =
            AccessTools.MethodDelegate<Action<T, object, Collider2DParam>>(
                AccessTools.DeclaredMethod(typeof(T), typeof(T) == typeof(PathFollowingProjectile) ||
                    typeof(T) == typeof(BoomerangBlade) || typeof(T) == typeof(StonersRock) ||
                    typeof(T) == typeof(SwimmerWeapon) ? "AttackAreaOnEnter" : "OnEnterAttackArea"));
    }

    private static class NativeWeaponHit<T> where T : Weapon
    {
        internal static readonly AccessTools.FieldRef<T, Hit> Read = AccessTools.FieldRefAccess<T, Hit>(
            typeof(T) == typeof(WallEnemyProjectile) ? "_rangedProjectileHit" :
            typeof(T) == typeof(RangedMine) ? "mineHit" :
            typeof(T) == typeof(JarWeapon) ? "_jarImpactHit" :
            typeof(T) == typeof(RollerProjectile) || typeof(T) == typeof(AxeRollerProjectile) ? "_projectileHit" : "_hit");
    }

    private static class ThornActions
    {
        internal static readonly Action<ThornProjectile> Break = AccessTools.MethodDelegate<Action<ThornProjectile>>(
            AccessTools.DeclaredMethod(typeof(ThornProjectile), "Break"));
        internal static readonly AccessTools.FieldRef<ThornProjectile, float> Damage =
            AccessTools.FieldRefAccess<ThornProjectile, float>("DamageAmount");
        internal static readonly AccessTools.FieldRef<ThornProjectile, string> Sound =
            AccessTools.FieldRefAccess<ThornProjectile, string>("HitSound");
    }

    private static bool IsThornOwner(Entity owner, bool executor) =>
        owner is PietyMonster && EnemySync.IsRoomSyncActive && EnemySync.IsEncounterExecutor == executor;

    internal static void TrackThorn(ThornProjectile thorn, PietyMonster owner)
    {
        if (!EnemySync.IsRoomSyncActive) return;
        ResetPooledFlight(thorn);
        ObserveFlight(thorn, thorn.Renderer, owner, true);
        if (EnemySync.IsEncounterExecutor && thorn.Renderer != null)
            PenitentParticleSync.Observe(thorn.gameObject, owner.PietyBehaviour?.SpitAttack?.SpitPrefab,
                enemy: true, fast: true);
    }

    private static AttackArea AreaOf(Weapon weapon) => weapon switch
    {
        ProjectileWeapon ordinary => ordinary.AttackArea,
        WallEnemyProjectile wall => wall.AttackArea,
        PathFollowingProjectile axe => axe.AttackArea,
        BoomerangBlade blade => blade.AttackArea,
        StonersRock rock => rock.AttackArea,
        SwimmerWeapon swimmer => swimmer.GetComponentInChildren<AttackArea>(true),
        RangedMine mine => mine.AttackArea,
        JarWeapon jar => jar.AttackArea,
        RollerProjectile roller => roller.AttackArea,
        AxeRollerProjectile thrown => thrown.AttackArea,
        ThornProjectile thorn => thorn.AttackArea,
        _ => null
    };

    private static Hit FlightHit(Weapon weapon) => weapon switch
    {
        ProjectileWeapon ordinary => NativeHit(ordinary),
        WallEnemyProjectile wall => NativeWeaponHit<WallEnemyProjectile>.Read(wall),
        PathFollowingProjectile axe => NativeWeaponHit<PathFollowingProjectile>.Read(axe),
        BoomerangBlade blade => NativeWeaponHit<BoomerangBlade>.Read(blade),
        RangedMine mine => NativeWeaponHit<RangedMine>.Read(mine),
        JarWeapon jar => NativeWeaponHit<JarWeapon>.Read(jar),
        RollerProjectile roller => NativeWeaponHit<RollerProjectile>.Read(roller),
        AxeRollerProjectile thrown => NativeWeaponHit<AxeRollerProjectile>.Read(thrown),
        // The native thorn creates its hit inside a Penitent tag check. A remote
        // avatar does not have the local Entity required by that branch.
        ThornProjectile thorn when thorn.AttackingEntity != null && !thorn.AttackingEntity.Dead && !thorn.IsBroken =>
            new Hit { AttackingEntity = thorn.AttackingEntity.gameObject, DamageAmount = ThornActions.Damage(thorn),
                HitSoundId = ThornActions.Sound(thorn) },
        _ => default
    };

    private static void DispatchContact(Flight flight, Collider2D body, Hit hit)
    {
        var weapon = flight.Weapon;
        var area = AreaOf(weapon);
        var args = new Collider2DParam { Collider2DArg = IsThrown(weapon) ? NativeContactMarker() : body };
        switch (weapon)
        {
            case ProjectileWeapon ordinary: NativeEnter(ordinary, area, args); break;
            case WallEnemyProjectile wall: NativeWeapon<WallEnemyProjectile>.Enter(wall, area, args); break;
            case PathFollowingProjectile axe: NativeWeapon<PathFollowingProjectile>.Enter(axe, area, args); break;
            case BoomerangBlade blade: NativeWeapon<BoomerangBlade>.Enter(blade, area, args); break;
            case StonersRock rock:
                flight.Spent = true;
                NativeWeapon<StonersRock>.Enter(rock, area, args);
                break;
            case SwimmerWeapon swimmer:
                flight.Spent = true;
                NativeWeapon<SwimmerWeapon>.Enter(swimmer, area, args);
                break;
            case RangedMine mine:
                flight.Spent = true;
                mine.Attack(hit);
                mine.ExplodeMine();
                break;
            case RollerProjectile roller:
                flight.Spent = true;
                NativeWeapon<RollerProjectile>.Enter(roller, area, args);
                break;
            case AxeRollerProjectile thrown:
                flight.Spent = true;
                NativeWeapon<AxeRollerProjectile>.Enter(thrown, area, args);
                break;
            case JarWeapon jar:
                // Penitent branch of OnEnter calls Attack and returns without CRASH.
                flight.Spent = true;
                jar.Attack(hit);
                break;
            case ThornProjectile thorn:
                flight.Spent = true;
                thorn.Attack(hit);
                ThornActions.Break(thorn);
                break;
        }
    }

    private static bool IsThrown(Weapon weapon) => weapon is StonersRock || weapon is SwimmerWeapon;

    // These callbacks build the actual hit inside a CompareTag("Penitent") branch.
    // Use a disabled tag-only collider. HitFirstPlayer supplies the validated player
    // to Weapon.AttackDamageableEntities. Never retag a live player or run its triggers.
    private static Collider2D _tagMarker;
    private static Collider2D NativeContactMarker()
    {
        if (_tagMarker != null) return _tagMarker;
        var marker = new GameObject("Co-op native contact");
        marker.SetActive(false);
        marker.tag = "Penitent";
        _tagMarker = marker.AddComponent<BoxCollider2D>();
        _tagMarker.enabled = false;
        return _tagMarker;
    }

    private static bool HasSpecialWeapon(GameObject effect) =>
        effect.GetComponentInChildren<WallEnemyProjectile>(true) != null ||
        effect.GetComponentInChildren<PathFollowingProjectile>(true) != null ||
        effect.GetComponentInChildren<BoomerangBlade>(true) != null ||
        effect.GetComponentInChildren<StonersRock>(true) != null ||
        effect.GetComponentInChildren<SwimmerWeapon>(true) != null ||
        effect.GetComponentInChildren<RangedMine>(true) != null ||
        effect.GetComponentInChildren<ThornProjectile>(true) != null ||
        effect.GetComponentInChildren<RollerProjectile>(true) != null ||
        effect.GetComponentInChildren<AxeRollerProjectile>(true) != null;

    [HarmonyPatch]
    private static class SpecialLaunch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var type in new[] { typeof(WallEnemyProjectile), typeof(PathFollowingProjectile),
                typeof(RollerProjectile), typeof(AxeRollerProjectile) })
                yield return AccessTools.DeclaredMethod(type, "SetOwner");
            yield return AccessTools.DeclaredMethod(typeof(WallEnemyProjectile), "OnStart");
            yield return AccessTools.DeclaredMethod(typeof(PathFollowingProjectile), "OnUpdate");
            yield return AccessTools.DeclaredMethod(typeof(WallEnemyProjectile), "OnUpdate");
            yield return AccessTools.DeclaredMethod(typeof(RollerProjectile), "OnUpdate");
            yield return AccessTools.DeclaredMethod(typeof(AxeRollerProjectile), "OnUpdate");
        }
        private static void Postfix(Weapon __instance)
        {
            if (!EnemySync.IsRoomSyncActive || !__instance.gameObject.activeInHierarchy ||
                Flights.ContainsKey(__instance) || __instance.WeaponOwner == null) return;
            var renderer = __instance.GetComponentInChildren<SpriteRenderer>(true);
            if (__instance is WallEnemyProjectile wall && wall.SpriteRenderer != null) renderer = wall.SpriteRenderer;
            ObserveFlight(__instance, renderer, __instance.WeaponOwner, false);
        }
    }

    [HarmonyPatch]
    private static class ReuseSpecial
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var type in new[] { typeof(WallEnemyProjectile), typeof(PathFollowingProjectile),
                typeof(RollerProjectile), typeof(AxeRollerProjectile) })
                yield return AccessTools.DeclaredMethod(type, "OnObjectReuse");
        }
        private static void Prefix(Weapon __instance) => ResetPooledFlight(__instance);
    }

    [HarmonyPatch]
    private static class SpecialContact
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var type in new[] { typeof(WallEnemyProjectile), typeof(RollerProjectile), typeof(AxeRollerProjectile) })
                yield return AccessTools.DeclaredMethod(type, "OnEnterAttackArea");
            foreach (var type in new[] { typeof(PathFollowingProjectile), typeof(BoomerangBlade), typeof(ThornProjectile),
                typeof(StonersRock), typeof(SwimmerWeapon) })
                yield return AccessTools.DeclaredMethod(type, "AttackAreaOnEnter");
        }
        private static bool Prefix(Weapon __instance, Collider2DParam __1)
        {
            if (!EnemySync.IsRoomSyncActive || _validatedContact?.Weapon == __instance) return true;
            // A rock or swimmer shot must still run its native terrain response.
            if (LocalMirrors.ContainsKey(__instance))
                return IsThrown(__instance) && __1?.Collider2DArg != null &&
                    !__1.Collider2DArg.CompareTag("Penitent") &&
                    __1.Collider2DArg.GetComponentInParent<OtherPlayerScript>() == null;
            if (!Flights.TryGetValue(__instance, out var flight) || !flight.AcceptsClaims) return true;
            var body = __1?.Collider2DArg;
            return body == null || body.GetComponentInParent<OtherPlayerScript>() == null;
        }
    }
}
