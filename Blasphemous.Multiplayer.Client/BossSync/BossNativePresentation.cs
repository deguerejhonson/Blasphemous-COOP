using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Framework.Managers;
using Gameplay.GameControllers.Bosses.Amanecidas;
using Gameplay.GameControllers.Bosses.BejeweledSaint.IA;
using Gameplay.GameControllers.Bosses.BossFight;
using Gameplay.GameControllers.Bosses.Crisanta;
using Gameplay.GameControllers.Bosses.EcclesiaBros.Esdras;
using Gameplay.GameControllers.Bosses.Isidora;
using Gameplay.GameControllers.Bosses.PontiffGiant;
using Gameplay.GameControllers.Bosses.PontiffHusk;
using Gameplay.GameControllers.Bosses.PontiffOldman;
using Gameplay.GameControllers.Bosses.Snake;
using Gameplay.GameControllers.Camera;
using Gameplay.GameControllers.Enemies.Framework.IA;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using NodeCanvas.BehaviourTrees;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.BossSync;

internal static class BossNativePresentation
{
    private static readonly AccessTools.FieldRef<EnemyBehaviour, BehaviourTreeOwner> BehaviourTree =
        AccessTools.FieldRefAccess<EnemyBehaviour, BehaviourTreeOwner>("<BehaviourTree>k__BackingField");
    private static readonly Dictionary<Enemy, int> Playing = new();
    private static readonly HashSet<Enemy> FinishedIntro = new();
    private static readonly Dictionary<AmanecidasFightSpawner, List<Action>> ArenaSetup = new();
    private static readonly HashSet<AmanecidasFightSpawner> ReleasedArenas = new();
    private static Enemy _actionOwner;
    private static AmanecidasFightSpawner _spawningArena;

    internal static bool IsPlaying(Enemy boss) => boss != null && Playing.ContainsKey(boss);
    internal static bool HasFinished(Enemy boss) => boss != null && FinishedIntro.Contains(boss);

    internal static BehaviourTreeOwner GetBehaviourTree(EnemyBehaviour behaviour) =>
        behaviour != null ? BehaviourTree(behaviour) : null;

    internal static void ClearRoom()
    {
        Playing.Clear();
        FinishedIntro.Clear();
        var currentRoom = Framework.Managers.Core.LevelManager?.currentLevel?.LevelName;
        foreach (var spawner in new List<AmanecidasFightSpawner>(ArenaSetup.Keys))
            if (spawner == null || !spawner.gameObject.scene.isLoaded ||
                Main.Multiplayer?.NetworkManager.IsConnected != true || string.IsNullOrEmpty(currentRoom) ||
                !BreakableSyncManager.IsRoomLayer(currentRoom, spawner.gameObject.scene.name))
                ArenaSetup.Remove(spawner);
        ReleasedArenas.Clear();
    }

    internal static void ReleaseControlsAfterIntro(Enemy boss)
    {
        if (FinishedIntro.Remove(boss))
            Core.Input?.SetBlocker("BossBlock", false);
    }

    private static void Begin(Enemy boss)
    {
        FinishedIntro.Remove(boss);
        Playing.TryGetValue(boss, out int count);
        Playing[boss] = count + 1;
    }

    internal static void EndIntro(Enemy boss, bool completed = true)
    {
        if (!Playing.TryGetValue(boss, out int count))
            return;
        if (count <= 1)
        {
            Playing.Remove(boss);
            if (completed && boss != null && !boss.Dead)
                FinishedIntro.Add(boss);
        }
        else
            Playing[boss] = count - 1;
    }

    [HarmonyPatch]
    private static class IntroCoroutines
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(EsdrasBehaviour), "IntroSequenceCoroutine");
            yield return AccessTools.DeclaredMethod(typeof(BejeweledSaintBehaviour), "IntroCoroutine");
            yield return AccessTools.DeclaredMethod(typeof(CrisantaBehaviour), "IntroSequenceCoroutine");
            yield return AccessTools.DeclaredMethod(typeof(CrisantaBehaviour), "ReduxIntroSequenceCoroutine");
            yield return AccessTools.DeclaredMethod(typeof(CrisantaBehaviour), "UnsealCoroutine");
            yield return AccessTools.DeclaredMethod(typeof(PontiffOldmanBehaviour), "IntroSequenceCoroutine");
            yield return AccessTools.DeclaredMethod(typeof(PontiffGiantBehaviour), "IntroSequenceCoroutine");
            yield return AccessTools.DeclaredMethod(typeof(AmanecidasBehaviour), "StartCombatCoroutine");
        }

        private static void Postfix(Component __instance, MethodBase __originalMethod, ref IEnumerator __result)
        {
            if (__result != null && Main.Multiplayer?.NetworkManager.IsConnected == true &&
                EnemyNativeEffects.FindOwner(__instance) is Enemy boss && BossChoreographySync.Covers(boss) &&
                (__originalMethod.Name != "UnsealCoroutine" || IsPlaying(boss)))
                __result = Track(__result, boss);
        }

        private static IEnumerator Track(IEnumerator original, Enemy boss)
        {
            Begin(boss);
            try
            {
                while (original.MoveNext())
                    yield return original.Current;
            }
            finally
            {
                EndIntro(boss);
                (original as IDisposable)?.Dispose();
            }
        }
    }

    [HarmonyPatch(typeof(CrisantaBehaviour), "StartWaitingPeriod")]
    private static class CrisantaIntroHandoff
    {
        private static void Prefix(CrisantaBehaviour __instance)
        {
            var boss = __instance.Crisanta;
            // The normal intro replaces its own coroutine here, so its iterator may never advance again.
            if (boss != null && !boss.IsCrisantaRedux)
                EndIntro(boss);
        }
    }

    [HarmonyPatch]
    private static class IntroActionStarters
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var type in new[] { typeof(IsidoraBehaviour), typeof(SnakeBehaviour),
                typeof(PontiffHuskBossBehaviour), typeof(AmanecidasBehaviour) })
                yield return AccessTools.DeclaredMethod(type, "StartIntro", Type.EmptyTypes);
        }

        private static void Prefix(Component __instance, out Enemy __state)
        {
            __state = _actionOwner;
            if (Main.Multiplayer?.NetworkManager.IsConnected == true)
                _actionOwner = EnemyNativeEffects.FindOwner(__instance);
        }

        private static void Finalizer(Enemy __state) => _actionOwner = __state;
    }

    [HarmonyPatch(typeof(EnemyAction), nameof(EnemyAction.StartAction))]
    private static class IntroAction
    {
        private static void Postfix(EnemyAction __instance)
        {
            var boss = _actionOwner;
            if (boss == null || __instance.Finished)
                return;
            Begin(boss);
            __instance.OnActionEnds += Finish;
            __instance.OnActionIsStopped += Stop;

            void Finish(EnemyAction action)
            {
                Detach(action);
                EndIntro(boss);
            }

            void Stop(EnemyAction action)
            {
                Detach(action);
                EndIntro(boss, completed: boss is not Amanecidas);
            }

            void Detach(EnemyAction action)
            {
                action.OnActionEnds -= Finish;
                action.OnActionIsStopped -= Stop;
            }
        }
    }

    [HarmonyPatch(typeof(AmanecidasFightSpawner), nameof(AmanecidasFightSpawner.SpawnBoss))]
    private static class AmanecidaSpawn
    {
        private static void Prefix(AmanecidasFightSpawner __instance)
        {
            if (Main.Multiplayer?.NetworkManager.IsConnected != true)
                return;
            _spawningArena = __instance;
            ArenaSetup.Remove(__instance);
            ReleasedArenas.Remove(__instance);
        }

        private static void Finalizer(AmanecidasFightSpawner __instance)
        {
            if (_spawningArena == __instance)
                _spawningArena = null;
        }
    }

    [HarmonyPatch(typeof(CameraNumericBoundaries), nameof(CameraNumericBoundaries.SetBoundaries))]
    private static class AmanecidaSpawnCamera
    {
        private static bool Prefix(CameraNumericBoundaries __instance) =>
            !Capture(() => { if (__instance != null) __instance.SetBoundaries(); });
    }

    [HarmonyPatch(typeof(AmanecidaArena), nameof(AmanecidaArena.ActivateArena))]
    private static class AmanecidaSpawnBounds
    {
        private static void Prefix(AmanecidaArena __instance, Amanecidas __0, Vector2 __1,
            ref bool __2, AmanecidaArena.WEAPON_FIGHT_PHASE __3)
        {
            if (__2)
                return;
            if (Capture(() => { if (__instance != null && __0 != null) __instance.ActivateArena(__0, __1, false, __3); }))
                __2 = true;
        }
    }

    private static bool Capture(Action setup)
    {
        if (_spawningArena == null)
            return false;
        if (!ArenaSetup.TryGetValue(_spawningArena, out var setupActions))
            ArenaSetup.Add(_spawningArena, setupActions = new List<Action>());
        setupActions.Add(setup);
        return true;
    }

    internal static void ReleaseArena(BossFightManager fight)
    {
        var spawner = fight.GetComponent<AmanecidasFightSpawner>();
        if (spawner == null || !ReleasedArenas.Add(spawner) || !ArenaSetup.TryGetValue(spawner, out var setup))
            return;
        ArenaSetup.Remove(spawner);
        foreach (var activate in setup)
            activate();
    }
}
