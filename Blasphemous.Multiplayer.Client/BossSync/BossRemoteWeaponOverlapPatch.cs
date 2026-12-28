using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Entities.Weapon;
using HarmonyLib;
using Blasphemous.ModdingAPI;
using System.Collections.Generic;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync
{
    // Boss weapon masks and Unity's contact filters can still omit the remote
    // player proxy. Do a direct geometric overlap check on the host and include
    // that player in the normal damage pipeline when a boss attack intersects.
    [HarmonyPatch(typeof(Weapon), nameof(Weapon.GetDamageableEntities))]
    internal static class BossRemoteWeaponOverlapPatch
    {
        private static void Postfix(Weapon __instance, ref List<IDamageable> __result)
        {
            if (__instance == null || !Main.Multiplayer.NetworkManager.IsConnected ||
                !Main.Multiplayer.SteamSessionManager.IsHost)
                return;
            var owner = (Entity)ExpositoWurmSync.DamageOwner(__instance.WeaponOwner, __instance.gameObject) ??
                __instance.WeaponOwner;
            owner = (Entity)BurntFaceSync.DamageOwner(owner, __instance.gameObject) ?? owner;
            owner = (Entity)ThreeAnguishesSync.DamageOwner(owner, __instance.gameObject) ?? owner;
            owner = (Entity)TenPiedadSync.DamageOwner(owner, __instance.gameObject) ?? owner;
            owner = BossChoreographySync.DamageOwner(owner, __instance.gameObject);
            bool isBoss = Main.Multiplayer.BossSyncManager.IsCurrentBoss(owner);
            if (!isBoss && !EnemySync.IsAuthoritativeEnemy(__instance.WeaponOwner))
                return;

            if (__result == null)
                __result = new List<IDamageable>();

            Players.OtherPlayerManager players = Main.Multiplayer.OtherPlayerManager;
            foreach (Players.OtherPlayerScript player in players.AllActivePlayers)
            {
                if (player == null)
                    continue;

                Collider2D playerCollider = player.GetComponent<Collider2D>();
                if (playerCollider == null || !playerCollider.enabled || !playerCollider.gameObject.activeInHierarchy)
                    continue;

                foreach (AttackArea attackArea in __instance.GetComponentsInChildren<AttackArea>(true))
                {
                    Collider2D attackCollider = attackArea != null ? attackArea.GetComponent<Collider2D>() : null;
                    if (attackCollider == null || !attackCollider.enabled || !attackCollider.gameObject.activeInHierarchy)
                        continue;

                    if (!attackCollider.Distance(playerCollider).isOverlapped)
                        continue;

                    if (!__result.Contains(player))
                    {
                        __result.Add(player);
                        if (isBoss)
                            ModLog.Info($"Boss weapon overlap included remote player {player.name}: {__instance.name}");
                    }
                    break;
                }
            }
        }
    }
}
