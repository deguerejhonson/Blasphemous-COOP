using System;
using System.Reflection;
using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Common;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.CommonAttacks;
using Gameplay.GameControllers.Bosses.PontiffOldman;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

internal static class PontiffChargerSync
{
    private static readonly MethodInfo SpawnCharger = AccessTools.DeclaredMethod(typeof(PontiffOldmanBehaviour), "SpawnNewCharger");
    private static PontiffOldman _owner;
    private static string _enemyKey;
    private static int _nextSpawn;
    private static int _remoteSpawn;
    private static int _remoteSeed;

    internal static void ClearRoom()
    {
        _owner = null;
        _enemyKey = null;
        _nextSpawn = _remoteSpawn = _remoteSeed = 0;
    }

    internal static void Replay(PontiffOldman boss, int spawn, int seed)
    {
        if (boss.Behaviour == null || spawn <= 0)
            return;
        try
        {
            _remoteSpawn = spawn;
            _remoteSeed = seed;
            SpawnCharger.Invoke(boss.Behaviour, null);
        }
        catch (Exception exception)
        {
            ModLog.Warn($"[CoopBoss] Could not replay Escribar's summon: {exception.GetBaseException().Message}");
        }
        finally
        {
            _remoteSpawn = _remoteSeed = 0;
        }
    }

    [HarmonyPatch(typeof(PontiffOldmanBehaviour), "SpawnNewCharger")]
    private static class ChargerSpawner
    {
        private static bool Prefix(PontiffOldmanBehaviour __instance, out UnityEngine.Random.State? __state)
        {
            __state = null;
            var multiplayer = Main.Multiplayer;
            if (multiplayer?.NetworkManager.IsConnected != true ||
                EnemyNativeEffects.FindOwner(__instance) is not PontiffOldman boss ||
                multiplayer.BossSyncManager.FindChoreographyEncounter(boss)?.IsFightStarted != true)
                return true;

            bool host = multiplayer.SteamSessionManager.IsHost;
            if (!host && _remoteSpawn == 0)
                return false;

            string id = BossSyncManager.GetBossId(boss);
            int spawn = host ? ++_nextSpawn : _remoteSpawn;
            int seed = host ? UnityEngine.Random.Range(0, int.MaxValue) : _remoteSeed;
            __state = UnityEngine.Random.state;
            UnityEngine.Random.InitState(seed);
            _owner = boss;
            _enemyKey = "pontiff-charger-" + spawn;
            if (host)
                multiplayer.NetworkManager.SendBossChoreography(Core.LevelManager.currentLevel.LevelName,
                    id, Protocol.BossOldmanSummonActor, spawn, false, seed);
            return true;
        }

        private static void Finalizer(UnityEngine.Random.State? __state)
        {
            if (!__state.HasValue)
                return;
            UnityEngine.Random.state = __state.Value;
            _owner = null;
            _enemyKey = null;
        }
    }

    [HarmonyPatch(typeof(BossEnemySpawn), nameof(BossEnemySpawn.Spawn))]
    private static class ChargerSpawned
    {
        private static void Postfix(BossEnemySpawn __instance, Enemy __result)
        {
            if (_owner != null && _owner.Behaviour != null && __instance == _owner.Behaviour.ashChargerSpawn &&
                __result != null)
                EnemySync.RegisterEncounterEnemy(__result, _enemyKey);
        }
    }
}
