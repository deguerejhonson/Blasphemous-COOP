using Gameplay.GameControllers.Bosses;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using System.Collections.Generic;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync
{
    // Some boss attacks query AttackArea directly instead of going through
    // Weapon.GetDamageableEntities. Add overlapping remote players at the
    // shared collision query so those attacks use the normal IDamageable path.
    [HarmonyPatch(typeof(AttackArea), nameof(AttackArea.OverlappedEntities))]
    internal static class BossAttackAreaOverlapPatch
    {
        private static void Postfix(AttackArea __instance, ref GameObject[] __result)
        {
            if (__instance == null || !Main.Multiplayer.NetworkManager.IsConnected ||
                !Main.Multiplayer.SteamSessionManager.IsHost)
                return;

            Enemy boss = __instance.Entity as Enemy ?? __instance.GetComponentInParent<Enemy>();
            boss = (Enemy)ExpositoWurmSync.DamageOwner(__instance.Entity, __instance.gameObject) ?? boss;
            boss = (Enemy)ThreeAnguishesSync.DamageOwner(__instance.Entity, __instance.gameObject) ?? boss;
            boss = (Enemy)TenPiedadSync.DamageOwner(__instance.Entity, __instance.gameObject) ?? boss;
            boss = BossChoreographySync.DamageOwner(boss, __instance.gameObject) as Enemy ?? boss;
            bool isBoss = Main.Multiplayer.BossSyncManager.IsCurrentBoss(boss);
            if (boss == null || (!isBoss && !EnemySync.IsAuthoritativeEnemy(boss)))
                return;

            Collider2D attackCollider = __instance.GetComponent<Collider2D>();
            if (attackCollider == null || !attackCollider.enabled || !attackCollider.gameObject.activeInHierarchy)
                return;

            List<GameObject> overlapped = null;

            foreach (Players.OtherPlayerScript player in Main.Multiplayer.OtherPlayerManager.AllActivePlayers)
            {
                if (player == null || (overlapped != null ? overlapped.Contains(player.gameObject)
                    : __result != null && System.Array.IndexOf(__result, player.gameObject) >= 0))
                    continue;

                Collider2D playerCollider = player.GetComponent<Collider2D>();
                if (playerCollider == null || !playerCollider.enabled || !playerCollider.gameObject.activeInHierarchy ||
                    !attackCollider.Distance(playerCollider).isOverlapped)
                    continue;

                overlapped ??= __result != null ? new List<GameObject>(__result) : new List<GameObject>();
                overlapped.Add(player.gameObject);
            }

            if (overlapped != null)
                __result = overlapped.ToArray();
            else if (__result == null)
                __result = new GameObject[0];
        }
    }
}
