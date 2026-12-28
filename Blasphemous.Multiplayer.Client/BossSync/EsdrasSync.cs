using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.Players;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.BossFight;
using Gameplay.GameControllers.Bosses.EcclesiaBros.Esdras;
using Gameplay.GameControllers.Bosses.EcclesiaBros.Perpetua;
using Gameplay.GameControllers.Bosses.Quirce.Attack;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

internal static class EsdrasSync
{
    internal const string CampaignRoom = "D08Z01S01";
    internal const string BossRushRoom = "D22Z01S05";
    internal const string BossId = "BS12";
    internal const string ReadyMessage = "coop/esdras/ready";
    // The partner's native attack enum uses nonnegative values.
    internal const int SpearAtPoint = -1;

    private static readonly AccessTools.FieldRef<EsdrasBehaviour, PerpetuaFightSpawner> Summoner =
        AccessTools.FieldRefAccess<EsdrasBehaviour, PerpetuaFightSpawner>("perpetuaSummoner");
    private static readonly AccessTools.FieldRef<EsdrasBehaviour, BossAreaSummonAttack> Lightning =
        AccessTools.FieldRefAccess<EsdrasBehaviour, BossAreaSummonAttack>("lightningAttack");
    private static readonly AccessTools.FieldRef<EsdrasBehaviour, BossAreaSummonAttack> InstantLightning =
        AccessTools.FieldRefAccess<EsdrasBehaviour, BossAreaSummonAttack>("instantLightningAttack");
    private static readonly AccessTools.FieldRef<PerpetuaBehaviour, BossAreaSummonAttack> PartnerLightning =
        AccessTools.FieldRefAccess<PerpetuaBehaviour, BossAreaSummonAttack>("summonAttack");
    private static readonly HashSet<string> ReadyPlayers = new();

    private static BossFightManager _fight;
    private static bool _sentReady;
    private static bool _applyingEntrance;
    private static BossInstantProjectileAttack _visualSpear;

    private static string CurrentRoom => Core.LevelManager?.currentLevel?.LevelName;
    private static bool InCoop => IsRoom(CurrentRoom) && Main.Multiplayer?.NetworkManager.IsConnected == true;

    internal static bool IsRoom(string scene) => scene == CampaignRoom || scene == BossRushRoom;
    internal static bool IsEncounter(BossFightManager fight) => InCoop && fight?.Boss is Esdras;

    internal static BossFightManager FindFight()
    {
        if (!InCoop)
            return null;
        if (_fight == null || !_fight.gameObject.scene.isLoaded ||
            !BreakableSyncManager.IsRoomLayer(CurrentRoom, _fight.gameObject.scene.name))
            _fight = BossSyncManager.FindFight(CurrentRoom, BossId);
        return _fight;
    }

    internal static BossFightManager FindPartnerFight(Perpetua actor)
    {
        var fight = FindFight();
        return fight != null && actor != null && BossChoreographySync.GetPartner(fight.Boss) == actor ? fight : null;
    }

    internal static bool CanReleaseCombat(BossFightManager fight)
    {
        if (!IsEncounter(fight))
            return true;
        if (BossNativePresentation.IsPlaying(fight.Boss))
            return false;

        var multiplayer = Main.Multiplayer;
        if (!multiplayer.SteamSessionManager.IsHost)
        {
            if (!_sentReady)
            {
                multiplayer.NetworkManager.SendPlayerAudio(ReadyMessage);
                _sentReady = true;
            }
            return true;
        }

        foreach (var player in multiplayer.OtherPlayerManager.AllConnectedPlayers)
        {
            if (player == null || player.Team != multiplayer.PlayerTeam ||
                multiplayer.WorldResetManager.IsTeammateDead(player.Name))
                continue;
            if (player.CurrentScene != CurrentRoom || player.IsWatchingOtherRoom || !ReadyPlayers.Contains(player.Name))
                return false;
        }
        return true;
    }

    internal static void ReceiveReady(string playerName)
    {
        if (!InCoop || !Main.Multiplayer.SteamSessionManager.IsHost)
            return;

        var multiplayer = Main.Multiplayer;
        var player = multiplayer.OtherPlayerManager.FindConnectedPlayer(playerName);
        if (player != null && player.Team == multiplayer.PlayerTeam && player.CurrentScene == CurrentRoom &&
            !player.IsWatchingOtherRoom && ReadyPlayers.Add(playerName))
            ModLog.Info($"[CoopDiag][Esdras] {playerName} reached the native combat transition");
    }

    private static PerpetuaFightSpawner GetSummoner(BossFightManager fight) =>
        fight?.Boss is Esdras boss && boss.Behaviour != null ? Summoner(boss.Behaviour) : null;

    internal static void ApplyPartnerEntrance(BossFightManager fight, Enemy partner, BossSyncManager.BossState pose)
    {
        if (!IsEncounter(fight) || partner == null || partner.Dead || (pose.Visual & 2) == 0)
            return;
        var spawner = GetSummoner(fight);
        if (spawner == null || spawner.IsSpawned)
            return;

        _applyingEntrance = true;
        try
        {
            spawner.SpawnFightInPosition(pose.Position);
            ModLog.Info($"[CoopDiag][Esdras] Replayed Perpetva's entrance at {pose.Position}");
        }
        finally
        {
            _applyingEntrance = false;
        }
    }

    [HarmonyPatch(typeof(PerpetuaFightSpawner), nameof(PerpetuaFightSpawner.SpawnFightInPosition))]
    private static class PartnerEntrance
    {
        private static bool Prefix(PerpetuaFightSpawner __instance) =>
            _applyingEntrance || !InCoop || Main.Multiplayer.SteamSessionManager.IsHost ||
            __instance != GetSummoner(FindFight());
    }

    [HarmonyPatch(typeof(PerpetuaBehaviour), "LaunchLightningSpear")]
    private static class SpearLaunch
    {
        private static bool Prefix(PerpetuaBehaviour __instance, Vector3 __0)
        {
            var fight = FindPartnerFight(__instance.Perpetua);
            if (fight == null)
                return true;
            if (!fight.IsFightStarted || !Main.Multiplayer.SteamSessionManager.IsHost)
                return false;

            string point = string.Format(CultureInfo.InvariantCulture, "{0:R}/{1:R}", __0.x, __0.y);
            Main.Multiplayer.NetworkManager.SendBossChoreography(CurrentRoom, BossId, BossChoreographySync.PartnerActor,
                SpearAtPoint, false, target: point);
            return true;
        }
    }

    internal static void ReplaySpear(Perpetua actor, string point)
    {
        var attack = actor.Behaviour?.instantProjectileAttack;
        if (attack == null || string.IsNullOrEmpty(point))
            return;
        var coordinates = point.Split('/');
        if (coordinates.Length != 2 || !InteractableSoundSync.TryNumber(coordinates[0], out float x) ||
            !InteractableSoundSync.TryNumber(coordinates[1], out float y))
            return;

        _visualSpear = attack;
        try
        {
            attack.Shoot(new Vector2(x, y + 16f), Vector2.down);
        }
        finally
        {
            _visualSpear = null;
        }
    }

    [HarmonyPatch(typeof(BossInstantProjectileAttack), "DamageArea")]
    private static class SpearDamage
    {
        private static bool Prefix(BossInstantProjectileAttack __instance, out LayerMask? __state)
        {
            __state = null;
            if (__instance == _visualSpear)
                return false;
            if (!InCoop || !Main.Multiplayer.SteamSessionManager.IsHost)
                return true;

            var partner = BossChoreographySync.GetPartner(FindFight()?.Boss) as Perpetua;
            var local = Core.Logic?.Penitent;
            if (partner?.Behaviour?.instantProjectileAttack == __instance && local != null)
            {
                __state = __instance.damageMask;
                __instance.damageMask = __instance.damageMask.value | (1 << local.gameObject.layer);
            }
            return true;
        }

        private static void Finalizer(BossInstantProjectileAttack __instance, LayerMask? __state)
        {
            if (__state.HasValue)
                __instance.damageMask = __state.Value;
        }
    }

    private static Enemy FindLightningOwner(BossAreaSummonAttack attack)
    {
        var fight = FindFight();
        if (fight?.IsFightStarted != true || fight.Boss.Dead || fight.Boss is not Esdras boss)
            return null;

        if (boss.Behaviour != null && (attack == Lightning(boss.Behaviour) || attack == InstantLightning(boss.Behaviour)))
            return boss;

        var partner = BossChoreographySync.GetPartner(boss) as Perpetua;
        return partner != null && !partner.Dead && partner.Behaviour != null && attack == PartnerLightning(partner.Behaviour)
            ? partner : null;
    }

    [HarmonyPatch]
    private static class ReplicaLightningAreas
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var method in AccessTools.GetDeclaredMethods(typeof(BossAreaSummonAttack)))
                if (method.Name == "SummonAreas" || method.Name == "SummonAreaOnPoint")
                    yield return method;
        }

        private static bool Prefix(BossAreaSummonAttack __instance) =>
            !InCoop || Main.Multiplayer.SteamSessionManager.IsHost || !EnemySync.IsRoomSyncActive ||
            FindLightningOwner(__instance) == null;
    }

    [HarmonyPatch(typeof(BossAreaSummonAttack), "InstantiateArea")]
    private static class HostLightningAreas
    {
        private static void Postfix(BossAreaSummonAttack __instance, GameObject __0, GameObject __result)
        {
            if (!InCoop || !Main.Multiplayer.SteamSessionManager.IsHost || !EnemySync.HasAuthoritativeTargets ||
                __result == null || FindLightningOwner(__instance) is not Enemy owner)
                return;

            EnemyProjectileSync.RetireNativeEffect(__result);
            EnemyProjectileSync.ObserveNativeEffect(owner, __result, __0, fastParticles: true);
        }
    }

    internal static void ClearRoom()
    {
        _fight = null;
        _sentReady = false;
        ReadyPlayers.Clear();
    }
}
