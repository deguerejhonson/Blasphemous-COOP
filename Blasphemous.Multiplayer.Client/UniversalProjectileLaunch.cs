using System.Collections.Generic;
using Blasphemous.Multiplayer.Client.Players;
using Gameplay.GameControllers.Bosses.HighWills.Attack;
using Gameplay.GameControllers.Bosses.PietyMonster.ThornProjectile;
using Gameplay.GameControllers.Effects.Player.GhostTrail;
using Gameplay.GameControllers.Enemies.BellGhost;
using Gameplay.GameControllers.Enemies.PontiffHusk.Attack;
using Gameplay.GameControllers.Enemies.Projectiles;
using Gameplay.GameControllers.Enemies.RangedBoomerang;
using Gameplay.GameControllers.Enemies.Stoners.Rock;
using Gameplay.GameControllers.Enemies.Swimmer.Attack;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Entities.Weapon;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

internal static partial class UniversalProjectileSync
{
    // ReuseObject has already associated the pool instance with the animation
    // event's owner. SetHit runs after Init has resolved the actual target.
    [HarmonyPostfix, HarmonyPatch(typeof(BoomerangBlade), nameof(BoomerangBlade.SetHit))]
    private static void LaunchBlade(BoomerangBlade __instance)
    {
        if (!EnemySync.IsRoomSyncActive) return;
        var shot = __instance.GetComponent<BoomerangProjectile>();
        if (shot == null) return;
        var owner = EnemyNativeEffects.FindDetachedOwner(shot.gameObject) ?? EnemyNativeEffects.Owner;
        if (owner is not RangedBoomerang || (!IsTrackedAuthority(owner) && !IsTrackedReplica(owner))) return;
        ShotOwners[shot] = owner;
        ObserveFlight(__instance, shot.SpriteRenderer ?? __instance.GetComponentInChildren<SpriteRenderer>(true),
            owner, sendInitial: true);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(BoomerangBlade), nameof(BoomerangBlade.Recycle))]
    private static void RecycleBlade(BoomerangBlade __instance) => ResetPooledFlight(__instance);

    [HarmonyPostfix, HarmonyPatch(typeof(StonersRock), nameof(StonersRock.SetOwner))]
    private static void LaunchRock(StonersRock __instance, Enemy __0) => LaunchThrown(__instance, __0);

    [HarmonyPostfix, HarmonyPatch(typeof(SwimmerWeapon), nameof(SwimmerWeapon.SetOwner))]
    private static void LaunchSwimmer(SwimmerWeapon __instance, Entity __0) => LaunchThrown(__instance, __0);

    private static void LaunchThrown(Weapon weapon, Entity owner)
    {
        if (!EnemySync.IsRoomSyncActive || owner == null) return;
        // Both launchers set velocity after SetOwner. Sample it on the next room tick.
        ResetPooledFlight(weapon);
        ObserveFlight(weapon, weapon.GetComponentInChildren<SpriteRenderer>(true), owner);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(StonersRock), "BreakRock")]
    private static void BreakStone(StonersRock __instance)
    {
        if (__instance.IsBroken && Flights.TryGetValue(__instance, out var flight))
            flight.Spent = true; // Keep broadcasting the native break animation.
    }

    [HarmonyPostfix, HarmonyPatch(typeof(SwimmerWeapon), "AttackAreaOnEnter")]
    private static void SwimmerImpact(SwimmerWeapon __instance, bool __runOriginal)
    {
        if (__runOriginal && Flights.TryGetValue(__instance, out var flight))
        {
            flight.Spent = true;
            EndFlight(__instance);
        }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PontiffHuskRangedVariantAttack), "Shoot")]
    private static void LaunchMine(PontiffHuskRangedVariantAttack __instance, RangedMine __result)
    {
        if (!EnemySync.IsRoomSyncActive || __result == null) return;
        // The linked High Wills puzzle is spawned by RangedMineShooter and has its own lifecycle.
        var owner = EnemyNativeEffects.FindOwner(__instance);
        if (owner == null) return;
        ResetPooledFlight(__result);
        ObserveFlight(__result, __result.GetComponent<SpriteRenderer>(), owner);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(RangedMine), "OnTriggerEnter2D")]
    private static bool MineContact(RangedMine __instance, Collider2D __0)
    {
        if (!EnemySync.IsRoomSyncActive || __0 == null) return true;
        if (LocalMirrors.ContainsKey(__instance)) return false;
        if (!Flights.TryGetValue(__instance, out var flight)) return true;
        if (flight.AcceptsClaims && __0.GetComponentInParent<OtherPlayerScript>() != null) return false;
        return !flight.Spent;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(RangedMine), nameof(RangedMine.ExplodeMine))]
    private static void MineExplosion(RangedMine __instance) => RetireMineContact(__instance);

    [HarmonyPrefix, HarmonyPatch(typeof(RangedMine), nameof(RangedMine.DestroyMine))]
    private static void MineDestroyed(RangedMine __instance) => RetireMineContact(__instance);

    private static void RetireMineContact(RangedMine mine)
    {
        if (Flights.TryGetValue(mine, out var flight)) flight.Spent = true;
    }

    // The spiral moves its projectiles through dummy transforms instead of Shoot.
    [HarmonyPostfix, HarmonyPatch(typeof(BossSpiralProjectiles), "PrepareDummies")]
    private static void LaunchSpiral(BossSpiralProjectiles __instance, List<GameObject> ___currentProjectiles)
    {
        if (!EnemySync.IsRoomSyncActive || ___currentProjectiles == null) return;
        var owner = EnemyNativeEffects.FindOwner(__instance);
        if (owner == null) return;
        foreach (var instance in ___currentProjectiles)
            if (instance != null) ObserveBossProjectile(owner, instance.GetComponent<Projectile>());
    }

    internal static void ObserveProjectileTrail(GhostTrailGenerator generator, SpriteRenderer sprite, float alpha, float fade)
    {
        if (!EnemySync.IsRoomSyncActive || !EnemySync.IsEncounterExecutor || Flights.Count == 0) return;
        var thorn = generator.GetComponentInParent<ThornProjectile>();
        if (thorn != null) SendWeaponTrail(thorn, sprite, alpha, fade);
        else
        {
            var projectile = generator.GetComponentInParent<Projectile>();
            if (projectile != null) SendProjectileTrail(projectile, sprite, alpha, fade);
        }
    }

    // Observe the exact native object created by the collision, including sparks
    // instantiated outside the pool. Nested callbacks restore the previous owner.
    private static Enemy _secondaryOwner;
    [HarmonyPatch]
    private static class SecondaryVisual
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(BouncingProjectile), "CheckRebound");
            yield return AccessTools.DeclaredMethod(typeof(PathFollowingProjectile), "CheckCollisionInDirection");
        }

        private static void Prefix(Component __instance, out Enemy __state)
        {
            __state = _secondaryOwner;
            _secondaryOwner = null;
            if (!EnemySync.IsRoomSyncActive || !EnemySync.IsEncounterExecutor) return;
            var weapon = __instance as Weapon ?? __instance.GetComponentInChildren<ProjectileWeapon>(true);
            if (weapon != null && Flights.TryGetValue(weapon, out var flight))
                _secondaryOwner = flight.Owner as Enemy;
        }

        private static void Finalizer(Enemy __state) => _secondaryOwner = __state;
    }

    internal static void ObserveSecondary(GameObject effect, GameObject prefab)
    {
        if (_secondaryOwner != null && effect != null)
            ObserveNativeEffect(_secondaryOwner, effect, prefab, fastParticles: true);
    }
}
